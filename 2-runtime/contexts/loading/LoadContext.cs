using System;
using System.Collections.Generic;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Execution
{
    internal enum LoadContextState
    {
        Live,
        /// <summary>Stopped: reclaimed by the first collection that finds nothing outside it referencing its types or code.</summary>
        Unloading,
        Collected,
    }

    /// <summary>
    /// A set of assemblies loaded together (OS-Plan.md §3.7, §3.11): the shared context (id 0) holds CoreLib, the framework,
    /// the system assemblies and the shared libraries the host provides; each app gets a collectible context of its own for
    /// its private assemblies, whose types, statics and code go away when it is unloaded.
    /// </summary>
    /// <remarks>
    /// <para>Resolution from a collectible context: its own modules, then the shared context's (the ramdisk's <c>/system</c>,
    /// then what the host provided for all apps), then its own images (provided, or the ramdisk's <c>/apps</c>), then the
    /// host (<see cref="AssemblyRequests"/>). Shared names therefore always bind shared, and no app sees another's private
    /// assemblies.</para>
    /// <para>A private assembly name is loaded by one live app context at a time: reflection maps metadata to types by
    /// assembly name (<see cref="FindLoadedModule"/>). A context an app made (<see cref="Parent"/>, its
    /// <c>AssemblyLoadContext</c>) may load a name others hold; reflection then picks among the holders by the flow's
    /// contextual reflection context and the calling code (Desktop-Plan.md DT3).</para>
    /// <para>An isolated universe (<see cref="Isolation"/>) has one context, its root: collectible like an app's, it loads the
    /// framework from <c>/system</c> as the shared context does (never the host's own assemblies) and everything provided to
    /// it, whatever names other universes hold.</para>
    /// </remarks>
    internal sealed unsafe partial class LoadContext : IModuleResolver
    {
        private static readonly List<LoadContext> s_contexts = new List<LoadContext>();
        private static readonly System.Threading.Lock s_registryLock = new System.Threading.Lock();

        private readonly AppTypeSystemContext _typeSystem;
        private readonly Dictionary<string, EcmaModule> _modules = new Dictionary<string, EcmaModule>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (nint Image, int Length)> _provided = new Dictionary<string, (nint, int)>(StringComparer.OrdinalIgnoreCase);
        private readonly System.Threading.Lock _lock = new System.Threading.Lock();

        public readonly int Id;
        public readonly string Name;
        private volatile LoadContextState _state;

        /// <summary>The app context whose code made this one (an <c>AssemblyLoadContext</c> of its own), if any.</summary>
        public LoadContext Parent { get; private set; }

        /// <summary>Made by app code (<see cref="CreateNested"/>), not by the host for an app.</summary>
        public bool AppMade { get; private set; }

        /// <summary>An exception nothing handled ended one of the context's threads: its app exits with 255.</summary>
        public volatile bool Crashed;

        /// <summary>The code cache units attached to the context and the records of its compiled methods.</summary>
        public readonly Caching.ContextCache Cache = new Caching.ContextCache();

        private LoadContext(AppTypeSystemContext typeSystem, int id, string name)
        {
            _typeSystem = typeSystem;
            Id = id;
            Name = name;
        }

        public bool IsCollectible => Id != 0;
        public LoadContextState State => _state;

        /// <summary>The type universe the context's assemblies are loaded into.</summary>
        public AppTypeSystemContext Universe => _typeSystem;

        /// <summary>
        /// Whether this is its universe's root: the trusted shared context, or an isolated universe's one context, which
        /// loads the framework from <c>/system</c> itself.
        /// </summary>
        public bool IsUniverseRoot { get; private set; }

        /// <summary>An isolated universe's root: collectible, and the whole universe.</summary>
        public bool IsIsolated => IsUniverseRoot && IsCollectible;

        /// <summary>The shared context of <paramref name="typeSystem"/>; id 0 for the engine's own.</summary>
        public static LoadContext CreateShared(AppTypeSystemContext typeSystem) => new LoadContext(typeSystem, 0, "shared") { IsUniverseRoot = true };

        /// <summary>A new collectible context in the trusted universe.</summary>
        public static LoadContext Create(string name) => Register(ExecutionEngine.Context, name, root: false);

        /// <summary>
        /// A new collectible context made by app code in <paramref name="parent"/> (an <c>AssemblyLoadContext</c>): it resolves
        /// as an app's, then falls back to its parent's assemblies, and unloads with it.
        /// </summary>
        public static LoadContext CreateNested(string name, LoadContext parent)
        {
            LoadContext context = Register(ExecutionEngine.Context, name, root: false);
            context.Parent = parent;
            context.AppMade = true;
            return context;
        }

        /// <summary>The root context of the new isolated universe <paramref name="typeSystem"/>, collectible like an app's.</summary>
        public static LoadContext CreateIsolatedRoot(AppTypeSystemContext typeSystem, string name) => Register(typeSystem, name, root: true);

        private static LoadContext Register(AppTypeSystemContext typeSystem, string name, bool root)
        {
            AppTypeSystemContext trusted = root ? ExecutionEngine.Context : typeSystem;
            lock (s_registryLock)
            {
                if (s_contexts.Count == 0)
                    s_contexts.Add(trusted.Shared);
                var context = new LoadContext(typeSystem, s_contexts.Count, name) { IsUniverseRoot = root };
                s_contexts.Add(context);
                ContextCollector.Add(context);
                return context;
            }
        }

        /// <summary>The context with <paramref name="id"/>; null if there is none or it was collected.</summary>
        public static LoadContext Find(int id)
        {
            if (id == 0)
                return ExecutionEngine.Context.Shared;
            lock (s_registryLock)
                return id > 0 && id < s_contexts.Count && s_contexts[id] is { } context && context._state != LoadContextState.Collected ? context : null;
        }

        /// <summary>A reclaimed context leaves the registry; its id is not reused.</summary>
        private static void Forget(LoadContext context)
        {
            lock (s_registryLock)
                s_contexts[context.Id] = null;
        }

        /// <summary>Every collectible context not yet collected.</summary>
        public static List<LoadContext> Collectible()
        {
            var result = new List<LoadContext>();
            lock (s_registryLock)
            {
                for (int i = 1; i < s_contexts.Count; i++)
                {
                    if (s_contexts[i] is { } context && context._state != LoadContextState.Collected)
                        result.Add(context);
                }
            }
            return result;
        }

        // ---- ownership ----

        /// <summary>The context of the module <paramref name="module"/> was loaded into.</summary>
        public static LoadContext OfModule(ModuleDesc module)
            => module is EcmaModule ecma ? ((AppTypeSystemContext)ecma.Context).ContextOf(ecma) : ((AppTypeSystemContext)module.Context).Shared;

        /// <summary>
        /// The context that owns <paramref name="type"/>: the collectible context of its definition or of any type it is
        /// built from (<c>List&lt;AppType&gt;</c> is the app's), else the shared one.
        /// </summary>
        public static LoadContext Of(TypeDesc type)
        {
            switch (type)
            {
                case EcmaType ecma:
                    return OfModule(ecma.Module);
                case ParameterizedType parameterized:
                    return Of(parameterized.ParameterType);
                case InstantiatedType instantiated:
                {
                    LoadContext owner = Of(instantiated.GetTypeDefinition());
                    foreach (TypeDesc argument in instantiated.Instantiation)
                        owner = Combine(owner, Of(argument));
                    return owner;
                }
                case FunctionPointerType pointer:
                {
                    LoadContext owner = Of(pointer.Signature.ReturnType);
                    for (int i = 0; i < pointer.Signature.Length; i++)
                        owner = Combine(owner, Of(pointer.Signature[i]));
                    return owner;
                }
                default:
                    return Universes.Of(type).Shared;
            }
        }

        /// <summary>The context that owns <paramref name="method"/>: its owning type's, or that of a type it is instantiated over.</summary>
        public static LoadContext Of(MethodDesc method)
        {
            LoadContext owner = Of(method.OwningType);
            foreach (TypeDesc argument in method.Instantiation)
                owner = Combine(owner, Of(argument));
            return owner;
        }

        /// <summary>The context that owns a signature: that of a type in it, else the shared one.</summary>
        public static LoadContext Of(MethodSignature signature)
        {
            LoadContext owner = Of(signature.ReturnType);
            for (int i = 0; i < signature.Length; i++)
                owner = Combine(owner, Of(signature[i]));
            return owner;
        }

        /// <summary>The context that owns a method's locals: that of a local's type, else its universe's root (the trusted one's without locals).</summary>
        public static LoadContext Of(LocalVariableDefinition[] locals)
        {
            LoadContext owner = locals.Length == 0 ? ExecutionEngine.Context.Shared : Universes.Of(locals[0].Type).Shared;
            foreach (LocalVariableDefinition local in locals)
                owner = Combine(owner, Of(local.Type));
            return owner;
        }

        private static LoadContext Combine(LoadContext first, LoadContext second) => first.IsCollectible ? first : second;

        // ---- assemblies ----

        /// <summary>
        /// Makes <paramref name="simpleName"/> loadable here from a copy of <paramref name="image"/>, unless the context
        /// has it already or, for a collectible one, the shared context does.
        /// </summary>
        /// <returns>True if the image was taken.</returns>
        public bool Provide(string simpleName, byte* image, int length)
        {
            LimineFile* file = BootModules.Find(simpleName + ".dll");
            if (file != null && (!IsCollectible || BootModules.IsUnder(file, "/system/")))
                return false;
            if (IsCollectible && !IsUniverseRoot && _typeSystem.Shared.Has(simpleName))
                return false;
            lock (_lock)
            {
                if (_provided.ContainsKey(simpleName) || _modules.ContainsKey(simpleName))
                    return false;
                var copy = (byte*)Memory.NativeHeap.Allocate((ulong)length);
                if (copy == null)
                    throw new OutOfMemoryException();
                new ReadOnlySpan<byte>(image, length).CopyTo(new Span<byte>(copy, length));
                _provided.Add(simpleName, ((nint)copy, length));
                return true;
            }
        }

        /// <summary>Whether the context has <paramref name="simpleName"/> loaded or provided, or (shared) the ramdisk's <c>/system</c> has it.</summary>
        private bool Has(string simpleName)
        {
            lock (_lock)
            {
                if (_modules.ContainsKey(simpleName) || _provided.ContainsKey(simpleName))
                    return true;
            }
            if (IsCollectible && !IsUniverseRoot)
                return false;
            LimineFile* file = BootModules.Find(simpleName + ".dll");
            return file != null && BootModules.IsUnder(file, "/system/") && !IsHostOnly(simpleName);
        }

        /// <summary>Whether <paramref name="simpleName"/> binds here without asking anyone: loaded or provided here, or shared.</summary>
        public bool HasOwnOrShared(string simpleName) => Has(simpleName) || IsCollectible && !IsUniverseRoot && _typeSystem.Shared.Has(simpleName);

        /// <summary>The assembly <paramref name="simpleName"/> as this context sees it without asking the host; null if it cannot.</summary>
        public EcmaModule LoadWithoutHost(string simpleName) => TryLoad(simpleName, includeRamdiskApps: true);

        /// <summary>The assembly <paramref name="simpleName"/> as this context sees it, loaded on first use; null if nobody has it.</summary>
        public EcmaModule Load(string simpleName, bool throwIfNotFound)
        {
            EcmaModule module = TryLoad(simpleName, includeRamdiskApps: true);
            if (module == null && AssemblyRequests.Ask(Parent ?? this, simpleName))
                module = TryLoad(simpleName, includeRamdiskApps: true);
            if (module == null && throwIfNotFound)
                ThrowHelper.ThrowFileNotFoundException(ExceptionStringID.FileLoadErrorGeneric, simpleName);
            return module;
        }

        /// <param name="includeRamdiskApps">For the shared context: whether the ramdisk's <c>/apps</c> counts (its own loads, for diagnostics), not when an app's context looks there first.</param>
        private EcmaModule TryLoad(string simpleName, bool includeRamdiskApps)
        {
            lock (_lock)
            {
                if (_modules.TryGetValue(simpleName, out EcmaModule loaded))
                    return loaded;
            }
            if (IsCollectible && !IsUniverseRoot)
            {
                EcmaModule shared = _typeSystem.Shared.TryLoad(simpleName, includeRamdiskApps: false);
                if (shared != null)
                    return shared;
                // Other contexts' locks are taken under this one only: two apps loading at once would otherwise each hold
                // their own and wait for the other's.
                EcmaModule own;
                lock (s_privateLoadLock)
                    own = TryLoadLocked(simpleName, includeRamdiskApps);
                return own ?? Parent?.TryLoad(simpleName, includeRamdiskApps);
            }
            return TryLoadLocked(simpleName, includeRamdiskApps);
        }

        /// <summary>Serialises loading private assemblies, so the one-live-context-per-name check (<see cref="FindHolder"/>) holds.</summary>
        private static readonly System.Threading.Lock s_privateLoadLock = new System.Threading.Lock();

        private EcmaModule TryLoadLocked(string simpleName, bool includeRamdiskApps)
        {
            if (IsCollectible && !IsUniverseRoot)
            {
                lock (_lock)
                {
                    if (_modules.TryGetValue(simpleName, out EcmaModule loaded))
                        return loaded;
                }
                LoadContext holder = AppMade ? null : FindHolder(simpleName, this);
                if (holder != null && HasImage(simpleName, includeRamdiskApps))
                    throw new InvalidOperationException("assembly " + simpleName + " is in use by app " + holder.Name + " (" + holder.Id.ToString() + ")");
            }
            lock (_lock)
            {
                if (_modules.TryGetValue(simpleName, out EcmaModule loaded))
                    return loaded;
                PEReader image = OpenImage(simpleName, includeRamdiskApps, out bool fromSystem);
                if (image == null)
                    return null;
                EcmaModule module = EcmaModule.Create(_typeSystem, image, containingAssembly: null, customModuleResolver: this);
                _modules.Add(simpleName, module);
                _typeSystem.RegisterModule(module, this);
                if (fromSystem)
                    _typeSystem.MarkSystemModule(module);
                return module;
            }
        }

        /// <summary>Whether this context would find an image of <paramref name="simpleName"/> (<see cref="OpenImage"/>).</summary>
        private bool HasImage(string simpleName, bool includeRamdiskApps)
        {
            lock (_lock)
                return OpenImage(simpleName, includeRamdiskApps, out _) != null;
        }

        /// <summary>
        /// The PE image of <paramref name="simpleName"/><c>.dll</c> for this context: the shared context takes the ramdisk's
        /// <c>/system</c> (and, for diagnostics, <c>/apps</c>) and what was provided to it; a collectible one what was provided
        /// to it and the ramdisk's <c>/apps</c>. Images are read in place and never freed while the module lives.
        /// </summary>
        private PEReader OpenImage(string simpleName, bool includeRamdiskApps, out bool fromSystem)
        {
            fromSystem = false;
            LimineFile* file = BootModules.Find(simpleName + ".dll");
            bool inSystem = file != null && BootModules.IsUnder(file, "/system/");
            if (IsUniverseRoot && inSystem)
            {
                if (IsCollectible && IsHostOnly(simpleName))
                    return null;
                fromSystem = true;
                return new PEReader(file->Address, (int)file->Size);
            }
            if (_provided.TryGetValue(simpleName, out (nint Image, int Length) provided))
                return new PEReader((byte*)provided.Image, provided.Length);
            if (file != null && !inSystem && (IsCollectible || includeRamdiskApps))
                return new PEReader(file->Address, (int)file->Size);
            return null;
        }

        /// <summary>An assembly from memory, registered here under its own simple name.</summary>
        /// <exception cref="InvalidOperationException">An assembly of that name is already loaded.</exception>
        public EcmaModule LoadFromImage(byte* image, int length)
        {
            var reader = new PEReader(image, length);
            MetadataReader metadata = reader.GetMetadataReader();
            string name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
            lock (s_privateLoadLock)
            lock (_lock)
            {
                if (_modules.ContainsKey(name) || _typeSystem.Shared.Has(name) || !IsUniverseRoot && !AppMade && FindHolder(name, this) != null)
                    throw new InvalidOperationException("an assembly named " + name + " is already loaded");
                EcmaModule module = EcmaModule.Create(_typeSystem, reader, containingAssembly: null, customModuleResolver: this);
                _modules.Add(name, module);
                _typeSystem.RegisterModule(module, this);
                return module;
            }
        }

        /// <summary>Another live app context (not one an app made) that has <paramref name="simpleName"/> loaded, or null.</summary>
        private static LoadContext FindHolder(string simpleName, LoadContext except)
        {
            foreach (LoadContext context in Collectible())
            {
                if (context != except && !context.IsIsolated && !context.AppMade && context._state == LoadContextState.Live && context.HasLoaded(simpleName))
                    return context;
            }
            return null;
        }

        /// <summary>Whether this context loaded <paramref name="simpleName"/> itself, whatever its state.</summary>
        public bool HasLoadedModule(string simpleName) => HasLoaded(simpleName);

        private bool HasLoaded(string simpleName)
        {
            lock (_lock)
                return _modules.ContainsKey(simpleName);
        }

        /// <summary>
        /// The module named <paramref name="simpleName"/> reflection in <paramref name="universe"/> means. In the trusted
        /// universe: a live app's (of several, <see cref="Holder"/>'s choice), else the shared context's own (<c>/system</c>), else
        /// the calling app's (loaded now if it can be: reflection's metadata covers assemblies no code has loaded yet, as
        /// <c>Type.GetType("T, Assembly")</c> names them), else one stopped but not yet collected, else the shared
        /// context's (loaded now if it can be). In an isolated one, its own.
        /// </summary>
        /// <param name="preferred">The flow's contextual reflection context (<c>AssemblyLoadContext.CurrentContextualReflectionContext</c>), 0 for none.</param>
        public static EcmaModule FindLoadedModule(string simpleName, AppTypeSystemContext universe, int preferred = 0)
        {
            if (universe.IsIsolated)
                return universe.Shared.Load(simpleName, throwIfNotFound: false);
            EcmaModule unloading = null;
            LoadContext holder = Holder(simpleName, preferred, ref unloading);
            if (holder != null)
            {
                lock (holder._lock)
                {
                    if (holder._modules.TryGetValue(simpleName, out EcmaModule module))
                        return module;
                }
            }
            if (unloading == null && ExecutionEngine.Context.Shared.TryLoad(simpleName, includeRamdiskApps: false) is EcmaModule shared)
                return shared;
            LoadContext caller = (preferred != 0 ? Find(preferred) : null) ?? OfCallingCode();
            if (caller != null && !caller.IsIsolated && caller._state == LoadContextState.Live)
            {
                EcmaModule loaded = caller.Load(simpleName, throwIfNotFound: false);
                if (loaded != null)
                    return loaded;
            }
            return unloading ?? ExecutionEngine.Context.Shared.Load(simpleName, throwIfNotFound: false);
        }

        /// <summary>
        /// The id of the context whose <paramref name="simpleName"/> reflection means (<see cref="FindLoadedModule"/>) without
        /// loading anything: a live holder's, else 0 (the shared context, or nobody).
        /// </summary>
        public static int ContextOfAssembly(string simpleName, int preferred)
        {
            EcmaModule unloading = null;
            return Holder(simpleName, preferred, ref unloading)?.Id ?? 0;
        }

        /// <summary>
        /// The live trusted collectible context reflection means by <paramref name="simpleName"/>: the only one that has it
        /// loaded, or of several (an app's and the contexts it made) <paramref name="preferred"/>, else the calling code's,
        /// else the oldest (the app's own); null if none. The first stopped one's module in <paramref name="unloading"/>.
        /// Allocates nothing: reflection asks it inside measurements that must not allocate.
        /// </summary>
        private static LoadContext Holder(string simpleName, int preferred, ref EcmaModule unloading)
        {
            LoadContext first = null, chosen = null;
            bool several = false;
            for (int i = 1; i < RegistryCount; i++)
            {
                LoadContext context = RegistryAt(i);
                if (context == null || context._state == LoadContextState.Collected || context.IsIsolated)
                    continue;
                lock (context._lock)
                {
                    if (!context._modules.TryGetValue(simpleName, out EcmaModule module))
                        continue;
                    if (context._state != LoadContextState.Live)
                    {
                        unloading ??= module;
                        continue;
                    }
                }
                if (first == null)
                    first = context;
                else
                    several = true;
                if (context.Id == preferred)
                    chosen = context;
            }
            if (!several || chosen != null)
                return chosen ?? first;
            LoadContext caller = OfCallingCode();
            return caller != null && caller._state == LoadContextState.Live && caller.HasLoaded(simpleName) ? caller : first;
        }

        private static int RegistryCount
        {
            get
            {
                lock (s_registryLock)
                    return s_contexts.Count;
            }
        }

        private static LoadContext RegistryAt(int index)
        {
            lock (s_registryLock)
                return index < s_contexts.Count ? s_contexts[index] : null;
        }

        /// <summary>The modules loaded into this context.</summary>
        public List<EcmaModule> Modules()
        {
            lock (_lock)
                return new List<EcmaModule>(_modules.Values);
        }

        public ModuleDesc ResolveAssembly(AssemblyNameInfo name, bool throwIfNotFound = true) => Load(name.Name, throwIfNotFound);

        public ModuleDesc ResolveModule(IAssemblyDesc referencingModule, string fileName, bool throwIfNotFound = true)
        {
            if (throwIfNotFound)
                ThrowHelper.ThrowFileNotFoundException(ExceptionStringID.FileLoadErrorGeneric, fileName);
            return null;
        }

        /// <summary>Asks for the context to be unloaded once nothing outside it references its types or code.</summary>
        public void RequestUnload()
        {
            if (!IsCollectible || _state != LoadContextState.Live)
                return;
            _state = LoadContextState.Unloading;
            ContextCollector.Unloading(this);
            foreach (LoadContext child in Collectible())
            {
                if (child.Parent == this)
                    child.RequestUnload();
            }
        }

        /// <summary>
        /// The host's own assemblies, which an isolated universe never loads: they serve the trusted universe (the BCL ABI
        /// binds there) and some bind privileged entry points (OS-Plan.md D19).
        /// </summary>
        private static readonly string[] s_hostOnly = { "OsNet.Host", "OsNet.Platform", "OsNet.Drivers", "OsNet.Storage", "OsNet.Network" };

        private static bool IsHostOnly(string simpleName)
        {
            foreach (string name in s_hostOnly)
            {
                if (string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>Frames <see cref="OfCallingCode"/> looks through for an app's.</summary>
        private const int MaxCallingFrames = 256;

        /// <summary>The collectible context of the innermost JIT-compiled frame on the calling thread's stack, or null.</summary>
        /// <remarks>
        /// Frames are unwound, not stack words scanned: a pool worker's stale return address into an app's code, left by
        /// an earlier work item, named that app (Tech-Debt C35).
        /// </remarks>
        public static LoadContext OfCallingCode()
        {
            ulong* returnAddresses = stackalloc ulong[MaxCallingFrames];
            int count = Runtime.Unwinding.FrameIterator.CallerReturnAddresses(returnAddresses, MaxCallingFrames);
            for (int i = 0; i < count; i++)
            {
                if (OfCode(returnAddresses[i] - 1) is { } owner)
                    return owner;
            }
            return null;
        }

        /// <summary>The collectible context whose JIT-compiled code contains <paramref name="address"/>, or null.</summary>
        public static LoadContext OfCode(ulong address)
        {
            MethodDesc method = Runtime.Jit.CodeHeap.Contains((void*)address) ? JitFrames.MethodAt(address) : null;
            if (method == null)
                return null;
            LoadContext owner = Of(method);
            return owner.IsCollectible ? owner : null;
        }

        /// <summary>Whether the ramdisk's <c>/apps</c> image <paramref name="file"/> has an entry point: an app, not a library.</summary>
        public static bool HasEntryPoint(LimineFile* file)
        {
            var reader = new PEReader(file->Address, (int)file->Size);
            return reader.PEHeaders.CorHeader is { } header && header.EntryPointTokenOrRelativeVirtualAddress != 0;
        }
    }
}

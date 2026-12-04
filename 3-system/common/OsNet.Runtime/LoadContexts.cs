using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Runtime
{
    /// <summary>
    /// <see cref="AssemblyLoadContext"/> on os.net (Desktop-Plan.md DT3): a context app code makes is a collectible engine
    /// context inside the app's (OS-Plan.md §3.7), which loads by path, resolves through its <c>Load</c> override, and
    /// unloads. The engine compiles NativeAOT's stubs of <see cref="AssemblyLoadContext"/> (its constructor's native half,
    /// <c>LoadFromAssemblyPath</c>, <c>LoadFromAssemblyName</c>, <c>GetLoadContext</c>, the unload) as calls to these.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Shared names bind shared whatever the override says, as in an app's context. An assembly loaded by path brings what
    /// it references at once: each name that does not bind here already is asked of the context's <c>Load</c> override on
    /// the loading thread, as CoreCLR would ask it later, since the engine resolves on threads that may hold its locks.
    /// What the override leaves out is resolved as the parent app's context resolves it.
    /// </para>
    /// <para>
    /// Reflection knows an assembly by name, so an <see cref="Assembly"/> is one object per name, and a name a context
    /// shares with its app (its own copy of a library) is told apart by the flow: the contextual reflection context, then
    /// the calling code's context. Loading by path into a context therefore enters its contextual reflection for the rest
    /// of the calling flow when none is set, so that the loader's next steps (<c>GetType</c> on the assembly,
    /// <c>Activator</c>) and everything the loaded code starts from there reflect in it.
    /// </para>
    /// </remarks>
    public static unsafe class LoadContexts
    {
        [DllImport("osnet", EntryPoint = "OsNetApps_CreateContext")]
        private static extern int CreateContext(char* name, int length, int parent);

        [DllImport("osnet", EntryPoint = "OsNetApps_ProvideContextImage")]
        private static extern int ProvideImage(int context, char* name, int nameLength, byte* image, int length);

        [DllImport("osnet", EntryPoint = "OsNetApps_ContextHas")]
        private static extern int ContextHas(int context, char* name, int length);

        [DllImport("osnet", EntryPoint = "OsNetApps_LoadContextAssembly")]
        private static extern int LoadAssembly(int context, char* name, int length, int ask);

        [DllImport("osnet", EntryPoint = "OsNetApps_UnloadContext")]
        private static extern void UnloadContext(int context);

        [DllImport("osnet", EntryPoint = "OsNetApps_ContextState")]
        private static extern int ContextState(int context);

        [DllImport("osnet", EntryPoint = "OsNetApps_AssemblyContext")]
        private static extern int AssemblyContext(char* name, int length, int preferred);

        private const int Collected = 2;

        /// <summary>The contexts app code made, by engine id: the weak handle the context's constructor gave.</summary>
        private static readonly Dictionary<int, IntPtr> s_contexts = new Dictionary<int, IntPtr>();
        /// <summary>The contexts that loaded an assembly of Blazor's: their unload empties Blazor's shared caches of them.</summary>
        private static readonly HashSet<int> s_blazor = new HashSet<int>();

        private static readonly ConditionalWeakTable<AssemblyLoadContext, StrongBox<int>> s_ids = new ConditionalWeakTable<AssemblyLoadContext, StrongBox<int>>();

        /// <summary>
        /// <c>AssemblyLoadContext.InitializeAssemblyLoadContext</c>: the engine's context for a new one (its id), 0 for the
        /// default context, which is the calling app's own.
        /// </summary>
        public static IntPtr Initialize(IntPtr handle, bool representsTpa, bool collectible)
        {
            if (representsTpa)
                return IntPtr.Zero;
            var context = (AssemblyLoadContext)GCHandle.FromIntPtr(handle).Target;
            string name = context?.Name ?? "context";
            int id;
            fixed (char* chars = name)
                id = CreateContext(chars, name.Length, App.CurrentId);
            if (id <= 0)
                throw new InvalidOperationException($"os.net could not make the load context {name}");
            lock (s_contexts)
                s_contexts[id] = handle;
            s_ids.AddOrUpdate(context, new StrongBox<int>(id));
            return id;
        }

        /// <summary>
        /// <c>AssemblyLoadContext.PrepareForAssemblyLoadContextRelease</c>: the context is unloading. The engine reclaims
        /// it once nothing outside references its types or code; collections follow until it has, as the host's app
        /// manager does for an app, and the log says if it stays. As in CoreCLR, the context object is held until then, so
        /// a weak reference to it tells when the unload is done.
        /// </summary>
        public static void Release(IntPtr native, IntPtr strongHandle)
        {
            int id = (int)native;
            if (id <= 0)
            {
                if (strongHandle != IntPtr.Zero)
                    GCHandle.FromIntPtr(strongHandle).Free();
                return;
            }
            IntPtr weakHandle;
            lock (s_contexts)
            {
                s_contexts.Remove(id, out weakHandle);
            }
            UnloadContext(id);
            bool blazor;
            lock (s_blazor)
                blazor = s_blazor.Remove(id);
            _ = ContextReclaim.CollectUntilReclaimed(id, blazor, () => ContextState(id) == Collected, () =>
            {
                if (strongHandle != IntPtr.Zero)
                    GCHandle.FromIntPtr(strongHandle).Free();
                if (weakHandle != IntPtr.Zero)
                    GCHandle.FromIntPtr(weakHandle).Free();
            });
        }

        /// <summary><c>AssemblyLoadContext.GetLoadContext</c>: the context reflection's <paramref name="assembly"/> means for the calling flow.</summary>
        public static AssemblyLoadContext Of(Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            string name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name))
                return AssemblyLoadContext.Default;
            int id;
            fixed (char* chars = name)
                id = AssemblyContext(chars, name.Length, ContextualId);
            return Find(id) ?? AssemblyLoadContext.Default;
        }

        /// <summary><c>Assembly.IsCollectible</c>: whether reflection's <paramref name="assembly"/> is an app's or a context's an app made.</summary>
        public static bool IsCollectible(Assembly assembly)
        {
            string name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name))
                return false;
            fixed (char* chars = name)
                return AssemblyContext(chars, name.Length, ContextualId) != 0;
        }

        /// <summary>The flow's contextual reflection context's engine id; 0 for none, or the default context.</summary>
        public static int ContextualId
            => AssemblyLoadContext.CurrentContextualReflectionContext is { } context && s_ids.TryGetValue(context, out StrongBox<int> id) ? id.Value : 0;

        private static AssemblyLoadContext Find(int id)
        {
            if (id <= 0)
                return null;
            IntPtr handle;
            lock (s_contexts)
            {
                if (!s_contexts.TryGetValue(id, out handle))
                    return null;
            }
            return GCHandle.FromIntPtr(handle).Target as AssemblyLoadContext;
        }

        private static int IdOf(AssemblyLoadContext context)
            => s_ids.TryGetValue(context, out StrongBox<int> id) ? id.Value : 0;

        /// <summary>
        /// <c>AssemblyLoadContext.LoadFromAssemblyPath</c>: the assembly at <paramref name="path"/> into
        /// <paramref name="context"/>, with what it references that the context's <c>Load</c> override gives.
        /// </summary>
        public static Assembly LoadFromPath(AssemblyLoadContext context, string path)
        {
            ArgumentNullException.ThrowIfNull(path);
            if (!Path.IsPathFullyQualified(path))
                throw new ArgumentException($"{path} is not an absolute path", nameof(path));
            int id = IdOf(context);
            if (id == 0)
                throw new PlatformNotSupportedException("os.net loads an app's own assemblies by name: load by path into an AssemblyLoadContext of your own");
            byte[] image = File.ReadAllBytes(path);
            (string name, List<string> references) = Describe(image, path);
            if (references.Contains("Microsoft.AspNetCore.Components"))
            {
                lock (s_blazor)
                    s_blazor.Add(id);
            }
            fixed (char* chars = name)
            fixed (byte* bytes = image)
            {
                if (ContextHas(id, chars, name.Length) == 0 && ProvideImage(id, chars, name.Length, bytes, image.Length) == 0)
                    throw new FileLoadException($"{context.Name} cannot take {path}: the context is unloading, or {name} is loaded there already", path);
            }
            if (AssemblyLoadContext.CurrentContextualReflectionContext == null)
                context.EnterContextualReflection();
            foreach (string reference in references)
            {
                bool bound;
                fixed (char* chars = reference)
                    bound = ContextHas(id, chars, reference.Length) != 0;
                if (bound)
                    continue;
                try
                {
                    context.LoadFromAssemblyName(new AssemblyName(reference));
                }
                catch (FileNotFoundException)
                {
                    // resolved later as the parent app's context resolves it, or not at all
                }
            }
            return Loaded(id, name, ask: false) ?? throw new FileLoadException($"{context.Name} could not load {path}", path);
        }

        /// <summary>
        /// The first step of <c>AssemblyLoadContext.LoadFromAssemblyName</c>: the default context's assembly by name (the
        /// calling app's), or one that binds in <paramref name="context"/> already (its own, or shared); null when the
        /// context's <c>Load</c> override is to be asked.
        /// </summary>
        public static Assembly Bound(AssemblyLoadContext context, AssemblyName name)
        {
            ArgumentNullException.ThrowIfNull(name);
            int id = IdOf(context);
            if (id == 0)
                return Assembly.Load(name);
            string simpleName = name.Name ?? throw new ArgumentException("the assembly name has no simple name", nameof(name));
            bool bound;
            fixed (char* chars = simpleName)
                bound = ContextHas(id, chars, simpleName.Length) != 0;
            return bound ? Loaded(id, simpleName, ask: false) : null;
        }

        /// <summary>
        /// The last step of <c>AssemblyLoadContext.LoadFromAssemblyName</c>, after the <c>Load</c> override gave nothing: the
        /// name as the parent app's context resolves it (shared frameworks from the disk among them).
        /// </summary>
        public static Assembly Fallback(AssemblyLoadContext context, AssemblyName name)
        {
            string simpleName = name.Name ?? throw new ArgumentException("the assembly name has no simple name", nameof(name));
            return Loaded(IdOf(context), simpleName, ask: true)
                ?? throw new FileNotFoundException($"{simpleName} is not found for {context.Name}", simpleName);
        }

        private static Assembly Loaded(int id, string name, bool ask)
        {
            int found;
            fixed (char* chars = name)
                found = LoadAssembly(id, chars, name.Length, ask ? 1 : 0);
            return found < 0 ? null : Assembly.Load(new AssemblyName(name));
        }

        private static (string Name, List<string> References) Describe(byte[] image, string path)
        {
            using var reader = new PEReader(new MemoryStream(image, writable: false));
            if (!reader.HasMetadata)
                throw new BadImageFormatException($"{path} is not a .NET assembly", path);
            MetadataReader metadata = reader.GetMetadataReader();
            var references = new List<string>();
            foreach (AssemblyReferenceHandle handle in metadata.AssemblyReferences)
                references.Add(metadata.GetString(metadata.GetAssemblyReference(handle).Name));
            return (metadata.GetString(metadata.GetAssemblyDefinition().Name), references);
        }
    }

    /// <summary>Collections after an app-made context unloads (<see cref="LoadContexts.Release"/>); apart, since an async method cannot be in an unsafe class.</summary>
    internal static class ContextReclaim
    {
        public static async Task CollectUntilReclaimed(int id, bool blazor, Func<bool> reclaimed, Action released)
        {
            await Task.Yield();
            try
            {
                if (blazor)
                    SharedCaches.ForgetBlazor(id);
            }
            catch (Exception e)
            {
                Console.WriteLine($"os.net: load context {id}: Blazor's caches not cleared: {e.Message}");
            }
            for (int attempt = 0; attempt < 8 && !reclaimed(); attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (!reclaimed() && attempt >= 2)
                    await Task.Delay(100 << (attempt - 2));
            }
            if (reclaimed())
                released();
            else
                Console.WriteLine($"os.net: load context {id} is not unloaded: something outside it still references its types or code");
        }
    }
}

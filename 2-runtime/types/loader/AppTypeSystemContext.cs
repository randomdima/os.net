using System.Collections.Generic;
using ILCompiler;
using Internal.IL;
using Internal.IL.Stubs;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// One type universe of the app world (OS-Plan.md D4, §3.11): its own System.Private.CoreLib and assemblies, loaded
    /// as IL from the ramdisk and described by ILC's type system, with the engine state that goes with them.
    /// </summary>
    /// <remarks>
    /// <para>The trusted universe (<see cref="ExecutionEngine.Context"/>) holds the host and every trusted app, which share
    /// objects. An isolated universe holds one untrusted app with its own copies of the framework's types, statics and
    /// code: its <see cref="Shared"/> context is collectible and is everything the universe loads, so unloading it drops
    /// the whole universe, this object and its type-system caches included. No object crosses between universes:
    /// services cross through copying proxies (<see cref="CrossCalls"/>).</para>
    /// </remarks>
    internal sealed unsafe class AppTypeSystemContext : CompilerTypeSystemContext
    {
        public const string SystemModuleName = "System.Private.CoreLib";

        // Layout and resolution as ILC computes them for NativeAOT (CompilerTypeSystemContext), so JIT-compiled
        // code and the runtime agree with the AOT world on object layout.
        private readonly MetadataFieldLayoutAlgorithm _metadataFieldLayout = new CompilerMetadataFieldLayoutAlgorithm();
        private readonly RuntimeDeterminedFieldLayoutAlgorithm _runtimeDeterminedFieldLayout = new RuntimeDeterminedFieldLayoutAlgorithm();
        private readonly VectorOfTFieldLayoutAlgorithm _vectorOfTFieldLayout;
        private readonly VectorFieldLayoutAlgorithm _vectorFieldLayout;
        private readonly Int128FieldLayoutAlgorithm _int128FieldLayout;
        private readonly DecimalFieldLayoutAlgorithm _decimalFieldLayout;
        private readonly TypeWithRepeatedFieldsFieldLayoutAlgorithm _repeatedFieldsLayout;
        private readonly ContinuationLayout _continuationLayout = new ContinuationLayout();
        private readonly MetadataRuntimeInterfacesAlgorithm _runtimeInterfaces = new MetadataRuntimeInterfacesAlgorithm();
        private readonly VirtualMethodAlgorithm _virtualMethods;
        private ArrayOfTRuntimeInterfacesAlgorithm _arrayOfTRuntimeInterfaces;

        /// <summary>The trusted universe.</summary>
        public AppTypeSystemContext()
            : this(null)
        {
        }

        private AppTypeSystemContext(string isolatedName)
            : base(new TargetDetails(TargetArchitecture.X64, TargetOS.Linux, TargetAbi.NativeAot, SimdVectorLength.Vector128Bit))
        {
            _vectorOfTFieldLayout = new VectorOfTFieldLayoutAlgorithm(_metadataFieldLayout);
            _vectorFieldLayout = new VectorFieldLayoutAlgorithm(_metadataFieldLayout);
            _int128FieldLayout = new Int128FieldLayoutAlgorithm(_metadataFieldLayout);
            _decimalFieldLayout = new DecimalFieldLayoutAlgorithm(_metadataFieldLayout);
            _repeatedFieldsLayout = new TypeWithRepeatedFieldsFieldLayoutAlgorithm(_metadataFieldLayout);
            _virtualMethods = CreateVirtualMethodAlgorithm();
            if (isolatedName != null)
            {
                Pool = (Threading.PoolDomain*)Memory.NativeHeap.AllocateZeroed((ulong)sizeof(Threading.PoolDomain));
                Shared = LoadContext.CreateIsolatedRoot(this, isolatedName);
            }
            else
            {
                Shared = LoadContext.CreateShared(this);
            }
            SetSystemModule(LoadModule(SystemModuleName, throwIfNotFound: true));
        }

        /// <summary>A new isolated universe for the untrusted app <paramref name="name"/>; set up by <see cref="ExecutionEngine.InitializeUniverse"/>.</summary>
        public static AppTypeSystemContext CreateIsolated(string name) => new AppTypeSystemContext(name);

        /// <summary>
        /// The universe's root load context. In the trusted universe the shared context (id 0): CoreLib, the framework, the
        /// system assemblies and the libraries shared by all apps. In an isolated one, a collectible context holding all of it.
        /// </summary>
        public LoadContext Shared { get; }

        public bool IsIsolated => Shared.IsCollectible;

        /// <summary>0 for the trusted universe; an isolated one's is its root context's (<see cref="ThreadControlBlock.UniverseId"/>).</summary>
        public int Id => Shared.Id;

        /// <summary>What a code cache unit made here is keyed to (OS-Plan.md D43): code is linked only into a universe of the same key.</summary>
        public string CacheKey => IsIsolated ? "isolated:" + Shared.Name : "shared";

        // ---- the engine's state for this universe ----

        /// <summary>An isolated universe's own thread pool domain; null for the trusted universe (the scheduler's static one).</summary>
        public readonly Threading.PoolDomain* Pool;

        /// <summary>JIT helper targets by helper id: several are methods of this universe's CoreLib.</summary>
        public readonly void*[] Helpers = new void*[(int)Internal.JitInterface.CorInfoHelpFunc.CORINFO_HELP_COUNT];

        /// <summary>Interned string literals: each value maps to the slot holding this universe's string object.</summary>
        public readonly Dictionary<string, nint> StringLiterals = new Dictionary<string, nint>();

        /// <summary>This universe's CoreLib methods marked <c>[RuntimeExport]</c>, by name (<see cref="NativeBinding"/>).</summary>
        public Dictionary<string, MethodDesc> RuntimeExports;

        /// <summary>CoreLib's <c>ClassConstructorRunner.EnsureClassConstructorRun</c>, once its library is initialized.</summary>
        public delegate*<nint*, void> ClassConstructorRunner;

        /// <summary>CoreLib's thread-exit callback (<c>RhSetThreadExitCallback</c>).</summary>
        public delegate* unmanaged<void> ThreadExitCallback;

        /// <summary>An isolated universe's preallocated OutOfMemoryException (a handle its teardown frees): thrown when the heap is full.</summary>
        public void** OutOfMemory;

        /// <summary>Set once by <see cref="ExecutionEngine.InitializeUniverse"/>: the framework's initializers ran.</summary>
        public volatile bool Initialized;

        /// <summary>An isolated universe being torn down: its threads end, nothing more runs in it (<see cref="Isolation"/>).</summary>
        public volatile bool Doomed;

        /// <summary>Its finalizable objects ready to finalize, delivered by other universes' finalizer loops (<see cref="Runtime.Finalization"/>).</summary>
        public readonly Runtime.FinalizerQueue Finalizers = new Runtime.FinalizerQueue();

        /// <summary>The resource modules of its assemblies (<see cref="AppResources"/>).</summary>
        public readonly AppResources.UniverseModules ResourceModules = new AppResources.UniverseModules();

        /// <summary>A type of this universe's CoreLib; throws when missing.</summary>
        public MetadataType CoreLibType(string typeNamespace, string name)
            => (MetadataType)SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(typeNamespace), System.Text.Encoding.UTF8.GetBytes(name), throwIfNotFound: true);

        /// <summary>A method of this universe's CoreLib; throws when missing.</summary>
        public MethodDesc CoreLibMethod(string typeNamespace, string typeName, string methodName)
            => CoreLibType(typeNamespace, typeName).GetMethod(System.Text.Encoding.UTF8.GetBytes(methodName), null)
                ?? throw new System.MissingMethodException(typeNamespace + "." + typeName, methodName);

        /// <summary><c>OsNet.Runtime.<paramref name="name"/></c> of this universe; null without the assembly or type.</summary>
        public MetadataType OsNetRuntimeType(string name)
            => LoadModule("OsNet.Runtime", throwIfNotFound: false)?.GetType("OsNet.Runtime"u8, System.Text.Encoding.UTF8.GetBytes(name), throwIfNotFound: false) as MetadataType;


        /// <summary>Modules loaded from the ramdisk's <c>/system</c>: the framework and the system assemblies.</summary>
        private readonly HashSet<EcmaModule> _systemModules = new HashSet<EcmaModule>();
        /// <summary>Every module's load context; guarded by <see cref="_moduleLock"/>.</summary>
        private readonly Dictionary<EcmaModule, LoadContext> _moduleContexts = new Dictionary<EcmaModule, LoadContext>();
        private readonly System.Threading.Lock _moduleLock = new System.Threading.Lock();

        public void RegisterModule(EcmaModule module, LoadContext context)
        {
            lock (_moduleLock)
                _moduleContexts.Add(module, context);
            AppResources.Register(module, this);
        }

        public void MarkSystemModule(EcmaModule module)
        {
            lock (_moduleLock)
                _systemModules.Add(module);
        }

        /// <summary>Forgets an unloaded context's modules and delegate types.</summary>
        public void Forget(List<EcmaModule> modules, TypeDesc[] types)
        {
            lock (_moduleLock)
            {
                foreach (EcmaModule module in modules)
                {
                    _moduleContexts.Remove(module);
                    _systemModules.Remove(module);
                }
            }
            lock (_delegateInfo)
            {
                foreach (TypeDesc type in types)
                    _delegateInfo.Remove(type);
            }
        }

        /// <summary>The load context <paramref name="module"/> was loaded into.</summary>
        public LoadContext ContextOf(EcmaModule module)
        {
            lock (_moduleLock)
                return _moduleContexts.TryGetValue(module, out LoadContext context) ? context : Shared;
        }

        /// <summary>Whether <paramref name="module"/> came from the ramdisk's <c>/system</c>, not from an app, the disk or memory.</summary>
        public bool IsSystemModule(EcmaModule module)
        {
            lock (_moduleLock)
                return _systemModules.Contains(module);
        }

        /// <summary>The shared context's assembly <paramref name="simpleName"/><c>.dll</c>, loaded on first use.</summary>
        public EcmaModule LoadModule(string simpleName, bool throwIfNotFound) => Shared.Load(simpleName, throwIfNotFound);

        /// <summary>Shared generics over <c>__Canon</c>, as NativeAOT compiles them; no universal canonical form.</summary>
        public override bool SupportsCanon => true;
        public override bool SupportsUniversalCanon => false;

        public override FieldLayoutAlgorithm GetLayoutAlgorithmForType(DefType type)
        {
            if (type.IsRuntimeDeterminedType)
                return _runtimeDeterminedFieldLayout;
            if (VectorOfTFieldLayoutAlgorithm.IsVectorOfTType(type))
                return _vectorOfTFieldLayout;
            if (VectorFieldLayoutAlgorithm.IsVectorType(type))
                return _vectorFieldLayout;
            if (Int128FieldLayoutAlgorithm.IsIntegerType(type))
                return _int128FieldLayout;
            if (DecimalFieldLayoutAlgorithm.IsDecimalFloatingPointType(type))
                return _decimalFieldLayout;
            if (type is TypeWithRepeatedFields)
                return _repeatedFieldsLayout;
            if (type is AsyncContinuationType)
                return _continuationLayout;
            return _metadataFieldLayout;
        }

        protected override RuntimeInterfacesAlgorithm GetRuntimeInterfacesAlgorithmForDefType(DefType type) => _runtimeInterfaces;

        protected override RuntimeInterfacesAlgorithm GetRuntimeInterfacesAlgorithmForNonPointerArrayType(ArrayType type)
            => _arrayOfTRuntimeInterfaces ??= new ArrayOfTRuntimeInterfacesAlgorithm((MetadataType)SystemModule.GetType("System"u8, "Array`1"u8, throwIfNotFound: true));

        public override VirtualMethodAlgorithm GetVirtualMethodAlgorithmForType(TypeDesc type) => _virtualMethods;

        /// <remarks>As ILC: thread statics and statics holding references live in the GC static base.</remarks>
        protected internal override bool ComputeHasGCStaticBase(FieldDesc field)
        {
            if (field.IsThreadStatic)
                return true;
            TypeDesc fieldType = field.FieldType;
            return fieldType.IsValueType ? ((DefType)fieldType).ContainsGCPointers : fieldType.IsGCPointer;
        }

        protected internal override Instantiation ConvertInstantiationToCanonForm(Instantiation instantiation, CanonicalFormKind kind, out bool changed)
            => RuntimeDeterminedCanonicalizationAlgorithm.ConvertInstantiationToCanonForm(instantiation, kind, out changed);

        protected internal override TypeDesc ConvertToCanon(TypeDesc typeToConvert, CanonicalFormKind kind)
            => RuntimeDeterminedCanonicalizationAlgorithm.ConvertToCanon(typeToConvert, kind);

        protected internal override TypeDesc ConvertToCanon(TypeDesc typeToConvert, ref CanonicalFormKind kind)
            => RuntimeDeterminedCanonicalizationAlgorithm.ConvertToCanon(typeToConvert, ref kind);

        private readonly Dictionary<TypeDesc, DelegateInfo> _delegateInfo = new Dictionary<TypeDesc, DelegateInfo>();

        /// <summary>The synthetic methods and invoke thunks of a delegate type definition (ILC's DelegateInfo).</summary>
        public DelegateInfo GetDelegateInfo(TypeDesc delegateDefinition)
        {
            lock (_delegateInfo)
            {
                if (!_delegateInfo.TryGetValue(delegateDefinition, out DelegateInfo info))
                {
                    info = new DelegateInfo(delegateDefinition, DelegateFeature.All);
                    _delegateInfo.Add(delegateDefinition, info);
                }
                return info;
            }
        }

        /// <remarks>
        /// As ILC (CompilerTypeSystemContext.GetAllMethods): delegate types also have the synthetic methods
        /// NativeAOT's Delegate relies on, such as the <c>GetThunk</c> override that multicast and static delegates
        /// use; value types and attributes get a <c>__GetFieldHelper</c> override when their fields cannot be
        /// compared bitwise, which <c>ValueType.Equals</c>/<c>GetHashCode</c> and <c>Attribute.Equals</c> use.
        /// </remarks>
        protected internal override IEnumerable<MethodDesc> GetAllMethods(TypeDesc type) => GetAllMethods(type, virtualOnly: false);

        protected internal override IEnumerable<MethodDesc> GetAllVirtualMethods(TypeDesc type) => GetAllMethods(type, virtualOnly: true);

        private MetadataType _attributeType;

        private IEnumerable<MethodDesc> GetAllMethods(TypeDesc type, bool virtualOnly)
        {
            if (type.IsDelegate)
                return WithDelegateMethods(type, virtualOnly ? type.GetVirtualMethods() : type.GetMethods(), virtualOnly);
            if (type.IsValueType)
                return GetAllMethodsForValueType(type, virtualOnly);
            _attributeType ??= SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false) as MetadataType;
            if (_attributeType != null && type.CanCastTo(_attributeType) && type != _attributeType)
                return GetAllMethodsForAttribute(type, virtualOnly);
            return virtualOnly ? type.GetVirtualMethods() : type.GetMethods();
        }

        private IEnumerable<MethodDesc> WithDelegateMethods(TypeDesc type, IEnumerable<MethodDesc> metadataMethods, bool virtualOnly)
        {
            DelegateInfo info = GetDelegateInfo(type.GetTypeDefinition());
            foreach (MethodDesc synthetic in info.Methods)
            {
                if (virtualOnly && !synthetic.IsVirtual)
                    continue;
                yield return type is InstantiatedType instantiated ? GetMethodForInstantiatedType(synthetic, instantiated) : synthetic;
            }
            foreach (MethodDesc method in metadataMethods)
                yield return method;
        }

        public override ModuleDesc ResolveAssembly(AssemblyNameInfo name, bool throwIfNotFound = true)
            => Shared.Load(name.Name, throwIfNotFound);
    }
}

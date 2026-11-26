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
    /// One app domain's type universe (OS-Plan.md D4): its own System.Private.CoreLib and assemblies, loaded
    /// as IL from the ramdisk and described by ILC's type system.
    /// </summary>
    internal sealed unsafe class AppTypeSystemContext : CompilerTypeSystemContext
    {
        public const string SystemModuleName = "System.Private.CoreLib";

        /// <summary>Loaded assemblies by simple name; guarded by <see cref="_modulesLock"/> (JIT callbacks, reflection and app launches race).</summary>
        private readonly Dictionary<string, EcmaModule> _modules = new Dictionary<string, EcmaModule>();
        private readonly System.Threading.Lock _modulesLock = new System.Threading.Lock();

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

        public AppTypeSystemContext()
            : base(new TargetDetails(TargetArchitecture.X64, TargetOS.Linux, TargetAbi.NativeAot, SimdVectorLength.Vector128Bit))
        {
            _vectorOfTFieldLayout = new VectorOfTFieldLayoutAlgorithm(_metadataFieldLayout);
            _vectorFieldLayout = new VectorFieldLayoutAlgorithm(_metadataFieldLayout);
            _int128FieldLayout = new Int128FieldLayoutAlgorithm(_metadataFieldLayout);
            _decimalFieldLayout = new DecimalFieldLayoutAlgorithm(_metadataFieldLayout);
            _repeatedFieldsLayout = new TypeWithRepeatedFieldsFieldLayoutAlgorithm(_metadataFieldLayout);
            _virtualMethods = CreateVirtualMethodAlgorithm();
            SetSystemModule(LoadModule(SystemModuleName, throwIfNotFound: true));
        }


        /// <summary>Images handed to the engine by name (OsNetApps_ProvideImage): apps and libraries from the data disk.</summary>
        private readonly Dictionary<string, (nint Image, int Length)> _provided = new Dictionary<string, (nint, int)>();
        /// <summary>Modules loaded from the ramdisk's <c>/system</c>: the framework and the system assemblies.</summary>
        private readonly HashSet<EcmaModule> _systemModules = new HashSet<EcmaModule>();

        /// <summary>
        /// The PE image of <paramref name="simpleName"/><c>.dll</c>: from the ramdisk, else one provided by the host
        /// (<see cref="Provide"/>); null if neither has it. Images are read in place and never freed (the type system
        /// keeps pointers into them).
        /// </summary>
        private PEReader OpenImage(string simpleName, out bool fromSystem)
        {
            LimineFile* file = BootModules.Find(simpleName + ".dll");
            fromSystem = file != null && BootModules.IsUnder(file, "/system/");
            if (file != null)
                return new PEReader(file->Address, (int)file->Size);
            return _provided.TryGetValue(simpleName, out (nint Image, int Length) provided)
                ? new PEReader((byte*)provided.Image, provided.Length) : null;
        }

        /// <summary>
        /// Makes <paramref name="simpleName"/> loadable from a copy of <paramref name="image"/>, unless the ramdisk has it
        /// or it is provided already. The host's app manager provides an app from the data disk with what it references.
        /// </summary>
        /// <returns>True if the image was taken.</returns>
        public bool Provide(string simpleName, byte* image, int length)
        {
            if (BootModules.Find(simpleName + ".dll") != null)
                return false;
            lock (_modulesLock)
            {
                if (_provided.ContainsKey(simpleName) || _modules.ContainsKey(simpleName))
                    return false;
                var copy = (byte*)Memory.NativeHeap.Allocate((ulong)length);
                if (copy == null)
                    throw new System.OutOfMemoryException();
                new System.ReadOnlySpan<byte>(image, length).CopyTo(new System.Span<byte>(copy, length));
                _provided.Add(simpleName, ((nint)copy, length));
                return true;
            }
        }

        /// <summary>Whether <paramref name="module"/> came from the ramdisk's <c>/system</c>, not from an app, the disk or memory.</summary>
        public bool IsSystemModule(EcmaModule module)
        {
            lock (_modulesLock)
                return _systemModules.Contains(module);
        }

        /// <summary>The assembly <paramref name="simpleName"/><c>.dll</c>, loaded on first use.</summary>
        public EcmaModule LoadModule(string simpleName, bool throwIfNotFound)
        {
            lock (_modulesLock)
            {
                if (_modules.TryGetValue(simpleName, out EcmaModule module))
                    return module;
                PEReader image = OpenImage(simpleName, out bool fromSystem);
                if (image == null)
                {
                    if (throwIfNotFound)
                        ThrowHelper.ThrowFileNotFoundException(ExceptionStringID.FileLoadErrorGeneric, simpleName);
                    return null;
                }
                module = EcmaModule.Create(this, image, containingAssembly: null);
                _modules.Add(simpleName, module);
                if (fromSystem)
                    _systemModules.Add(module);
                return module;
            }
        }

        /// <summary>An assembly from memory (not the ramdisk or disk), registered under its own simple name.</summary>
        /// <exception cref="System.InvalidOperationException">An assembly of that name is already loaded.</exception>
        public EcmaModule LoadModuleFromImage(byte* image, int length)
        {
            var module = EcmaModule.Create(this, new PEReader(image, length), containingAssembly: null);
            string name = module.Assembly.GetName().Name;
            lock (_modulesLock)
            {
                if (!_modules.TryAdd(name, module))
                    throw new System.InvalidOperationException("an assembly named " + name + " is already loaded");
            }
            return module;
        }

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
            => LoadModule(name.Name, throwIfNotFound);
    }
}

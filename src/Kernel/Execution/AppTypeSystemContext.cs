using System.Collections.Generic;
using ILCompiler;
using Internal.IL;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// One app domain's type universe (OS-Plan.md §4.4 A): its own System.Private.CoreLib and assemblies, loaded
    /// as IL from the ramdisk and described by ILC's type system.
    /// </summary>
    internal sealed unsafe class AppTypeSystemContext : CompilerTypeSystemContext
    {
        public const string SystemModuleName = "System.Private.CoreLib";

        private readonly Dictionary<string, EcmaModule> _modules = new Dictionary<string, EcmaModule>();

        // Layout and resolution as ILC computes them for NativeAOT (CompilerTypeSystemContext), so JIT-compiled
        // code and the runtime agree with the AOT world on object layout.
        private readonly MetadataFieldLayoutAlgorithm _metadataFieldLayout = new CompilerMetadataFieldLayoutAlgorithm();
        private readonly RuntimeDeterminedFieldLayoutAlgorithm _runtimeDeterminedFieldLayout = new RuntimeDeterminedFieldLayoutAlgorithm();
        private readonly VectorOfTFieldLayoutAlgorithm _vectorOfTFieldLayout;
        private readonly VectorFieldLayoutAlgorithm _vectorFieldLayout;
        private readonly Int128FieldLayoutAlgorithm _int128FieldLayout;
        private readonly DecimalFieldLayoutAlgorithm _decimalFieldLayout;
        private readonly TypeWithRepeatedFieldsFieldLayoutAlgorithm _repeatedFieldsLayout;
        private readonly MetadataRuntimeInterfacesAlgorithm _runtimeInterfaces = new MetadataRuntimeInterfacesAlgorithm();
        private readonly MetadataVirtualMethodAlgorithm _virtualMethods = new MetadataVirtualMethodAlgorithm();
        private ArrayOfTRuntimeInterfacesAlgorithm _arrayOfTRuntimeInterfaces;

        public AppTypeSystemContext()
            : base(new TargetDetails(TargetArchitecture.X64, TargetOS.Linux, TargetAbi.NativeAot, SimdVectorLength.Vector128Bit))
        {
            _vectorOfTFieldLayout = new VectorOfTFieldLayoutAlgorithm(_metadataFieldLayout);
            _vectorFieldLayout = new VectorFieldLayoutAlgorithm(_metadataFieldLayout);
            _int128FieldLayout = new Int128FieldLayoutAlgorithm(_metadataFieldLayout);
            _decimalFieldLayout = new DecimalFieldLayoutAlgorithm(_metadataFieldLayout);
            _repeatedFieldsLayout = new TypeWithRepeatedFieldsFieldLayoutAlgorithm(_metadataFieldLayout);
            SetSystemModule(LoadModule(SystemModuleName, throwIfNotFound: true));
        }

        /// <summary>The ramdisk assembly <paramref name="simpleName"/><c>.dll</c>, loaded on first use.</summary>
        public EcmaModule LoadModule(string simpleName, bool throwIfNotFound)
        {
            if (_modules.TryGetValue(simpleName, out EcmaModule module))
                return module;
            LimineFile* file = BootModules.Find(simpleName + ".dll");
            if (file == null)
            {
                if (throwIfNotFound)
                    ThrowHelper.ThrowFileNotFoundException(ExceptionStringID.FileLoadErrorGeneric, simpleName);
                return null;
            }
            // The PEReader reads the module in place: boot-module memory is never freed.
            module = EcmaModule.Create(this, new PEReader(file->Address, (int)file->Size), containingAssembly: null);
            _modules.Add(simpleName, module);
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

        public override ModuleDesc ResolveAssembly(AssemblyNameInfo name, bool throwIfNotFound = true)
            => LoadModule(name.Name, throwIfNotFound);
    }
}

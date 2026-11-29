using Internal.TypeSystem;

namespace ILCompiler
{
    /// <summary>
    /// The part of ILC's <c>CompilerTypeSystemContext</c> that upstream type extensions (TypeExtensions.cs) call
    /// into. The kernel's app-domain context derives from it.
    /// </summary>
    public abstract partial class CompilerTypeSystemContext : MetadataTypeSystemContext
    {
        private MetadataType _arrayOfTType;

        protected CompilerTypeSystemContext(TargetDetails details)
            : base(details)
        {
            _continuationTypeHashtable = new ContinuationTypeHashtable(this);
        }

        /// <summary>Virtual method resolution that knows async variants (upstream's choice for every compiler context).</summary>
        protected VirtualMethodAlgorithm CreateVirtualMethodAlgorithm() => new AsyncAwareVirtualMethodResolutionAlgorithm(this);

        /// <summary>
        /// Types known to load (upstream's loadability cache in CompilerTypeSystemContext.cs, which the kernel does not
        /// compile): the async continuation types register here.
        /// </summary>
        private readonly ValidTypeSet _validTypes = new ValidTypeSet();

        private sealed class ValidTypeSet
        {
            private readonly System.Collections.Generic.HashSet<TypeDesc> _types = new System.Collections.Generic.HashSet<TypeDesc>();

            public bool TryAdd(TypeDesc type)
            {
                lock (_types)
                    return _types.Add(type);
            }
        }

        /// <summary>The type whose vtable an array uses: <c>Array&lt;T&gt;</c> when the array implements generic interfaces.</summary>
        internal DefType GetClosestDefType(TypeDesc type)
        {
            if (type.IsArray)
            {
                if (!type.IsArrayTypeWithoutGenericInterfaces())
                {
                    _arrayOfTType ??= SystemModule.GetType("System"u8, "Array`1"u8);
                    return _arrayOfTType.MakeInstantiatedType(((ArrayType)type).ElementType);
                }
                return GetWellKnownType(WellKnownType.Array);
            }
            return (DefType)type;
        }
    }
}

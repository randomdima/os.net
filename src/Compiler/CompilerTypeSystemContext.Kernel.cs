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
        }

        // Runtime-async method variants (upstream CompilerTypeSystemContext.Async.cs) are not supported by the
        // kernel's execution engine yet.
        public MethodDesc GetAsyncVariantMethod(MethodDesc method) => throw NotSupported(method);
        public MethodDesc GetTargetOfAsyncVariantMethod(MethodDesc method) => throw NotSupported(method);
        public MethodDesc GetTargetOfReturnDroppingThunk(MethodDesc method) => throw NotSupported(method);

        private static System.NotSupportedException NotSupported(MethodDesc method)
            => new System.NotSupportedException("runtime-async methods are not supported yet: " + method.ToString());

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

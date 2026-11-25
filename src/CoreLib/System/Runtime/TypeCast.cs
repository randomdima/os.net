using Internal.Runtime.CompilerHelpers;

namespace System.Runtime
{
    /// <summary>
    /// Cast and array-store helpers that ILC binds by name and roots unconditionally.
    /// </summary>
    /// <remarks>
    /// The kernel world has no MethodTable walker until M2, so every entry point fails fast rather than
    /// answer wrongly. Kernel code must not use reference-type casts, <c>is</c>/<c>as</c>, or covariant array stores.
    /// </remarks>
    internal static unsafe class TypeCast
    {
        public static object IsInstanceOfAny(void* targetType, object obj) => Unsupported<object>();
        public static object IsInstanceOfInterface(void* targetType, object obj) => Unsupported<object>();
        public static object IsInstanceOfClass(void* targetType, object obj) => Unsupported<object>();
        public static bool IsInstanceOfException(void* targetType, object obj) => Unsupported<bool>();
        public static object CheckCastAny(void* targetType, object obj) => Unsupported<object>();
        public static object CheckCastInterface(void* targetType, object obj) => Unsupported<object>();
        public static object CheckCastClass(void* targetType, object obj) => Unsupported<object>();
        private static object CheckCastClassSpecial(void* targetType, object obj) => Unsupported<object>();
        public static void StelemRef(object[] array, nint index, object obj) => Unsupported<bool>();

        private static T Unsupported<T>()
        {
            ThrowHelpers.ThrowTypeLoadException();
            return default;
        }
    }
}

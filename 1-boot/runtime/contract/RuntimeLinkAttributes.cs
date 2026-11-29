namespace System.Runtime
{
    /// <summary>Makes ILC emit the method as a global native symbol with the given name.</summary>
    /// <remarks>
    /// ILC recognises this attribute by name in any input assembly (CoreLib's copy is internal), so the kernel
    /// declares its own.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class RuntimeExportAttribute : Attribute
    {
        public RuntimeExportAttribute(string entry) { }
    }

    /// <summary>
    /// Binds an <c>extern</c> InternalCall method to a native symbol, called directly with the managed
    /// calling convention (SysV on x64) and no GC transition. Recognised by name, like
    /// <see cref="RuntimeExportAttribute"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class RuntimeImportAttribute : Attribute
    {
        public RuntimeImportAttribute(string entry) { }
        public RuntimeImportAttribute(string dllName, string entry) { }
    }
}

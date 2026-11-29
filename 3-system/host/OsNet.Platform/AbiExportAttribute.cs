using System;

namespace OsNet.Platform
{
    /// <summary>
    /// Marks a static method as the implementation of a BCL entry point: the engine binds every P/Invoke of that name to
    /// it (OS-Plan.md §3.3, option B). The method's signature is the P/Invoke's, which the os.net ABI keeps blittable.
    /// </summary>
    /// <remarks>The method must not throw: its callers are P/Invoke sites, which expect a return code and errno.</remarks>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class AbiExportAttribute(string entryPoint) : Attribute
    {
        public string EntryPoint { get; } = entryPoint;
    }
}

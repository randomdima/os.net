using System.Runtime.CompilerServices;

// The kernel implements this system module's native imports (it is the runtime's native half), so it
// shares the module's internal runtime surface: RuntimeImport/RuntimeExport, MethodTable, EH structures.
[assembly: InternalsVisibleTo("OsNet.Kernel")]

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
    public sealed class InternalsVisibleToAttribute : Attribute
    {
        public InternalsVisibleToAttribute(string assemblyName) { }
    }
}

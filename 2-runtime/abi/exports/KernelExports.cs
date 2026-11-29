using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The kernel's exported functions by name (the table 2-runtime/abi/exports/gen-export-table.sh generates at build time):
    /// what app code's RuntimeImport and P/Invoke declarations bind to when the app domain's own CoreLib does not
    /// provide the function.
    /// </summary>
    internal static unsafe class KernelExports
    {
        /// <summary>Layout of a table entry; filled by the linker, never written from C#.</summary>
#pragma warning disable CS0649
        private struct Entry
        {
            public byte* Name;
            public void* Address;
        }
#pragma warning restore CS0649

        [RuntimeImport("osnet_exports"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Table();

        private static Dictionary<string, nint> s_byName;

        public static int Count => Exports.Count;

        /// <summary>The address of the export named <paramref name="name"/>, or null.</summary>
        public static void* Find(string name) => Exports.TryGetValue(name, out nint address) ? (void*)address : null;

        private static Dictionary<string, nint> Exports
        {
            get
            {
                if (s_byName != null)
                    return s_byName;
                var table = (ulong*)(delegate*<void>)&Table;
                var entries = (Entry*)(table + 1);
                var byName = new Dictionary<string, nint>((int)*table);
                for (ulong i = 0; i < *table; i++)
                    byName[new string((sbyte*)entries[i].Name)] = (nint)entries[i].Address;
                return s_byName = byName;
            }
        }
    }
}

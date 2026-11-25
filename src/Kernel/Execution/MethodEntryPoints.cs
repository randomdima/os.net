using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using Internal.TypeSystem;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Lazy compilation. Every app method has an entry cell that callers call through. The cell starts at the
    /// method's precode, which enters the JIT on first call and patches the cell to the compiled code.
    /// </summary>
    /// <remarks>
    /// Precode (24 bytes in the code heap): <c>mov r10, index; jmp [rip+0]; .quad osnet_jit_prestub</c>.
    /// <c>osnet_jit_prestub</c> (boot/entry.S) preserves the argument registers around <see cref="Prepare"/>.
    /// </remarks>
    internal static unsafe class MethodEntryPoints
    {
        [RuntimeImport("osnet_jit_prestub"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Prestub();

        private const int PrecodeBytes = 24;

        private sealed class Entry
        {
            public MethodDesc Method;
            public void** Cell;
            public void* Code;
        }

        private static readonly Dictionary<MethodDesc, Entry> s_entries = new Dictionary<MethodDesc, Entry>();
        private static readonly List<Entry> s_byIndex = new List<Entry>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>The cell that calls to <paramref name="method"/> go through.</summary>
        public static void** Cell(MethodDesc method) => GetEntry(method).Cell;

        /// <summary>The compiled code of <paramref name="method"/>, compiling it now if needed.</summary>
        public static void* Code(MethodDesc method) => EnsureCompiled(GetEntry(method));

        private static Entry GetEntry(MethodDesc method)
        {
            lock (s_lock)
            {
                if (s_entries.TryGetValue(method, out Entry entry))
                    return entry;
                entry = new Entry { Method = method, Cell = (void**)NativeHeap.Allocate((nuint)sizeof(void*)) };
                *entry.Cell = CreatePrecode(s_byIndex.Count);
                s_entries.Add(method, entry);
                s_byIndex.Add(entry);
                return entry;
            }
        }

        private static void* CreatePrecode(int index)
        {
            byte* writable = CodeHeap.Allocate(PrecodeBytes, 8, out byte* executable);
            writable[0] = 0x49; writable[1] = 0xBA;                     // mov r10, imm64
            *(ulong*)(writable + 2) = (ulong)index;
            writable[10] = 0xFF; writable[11] = 0x25;                   // jmp [rip+0]
            *(uint*)(writable + 12) = 0;
            *(ulong*)(writable + 16) = (ulong)(delegate*<void>)&Prestub;
            return executable;
        }

        private static void* EnsureCompiled(Entry entry)
        {
            if (entry.Code == null)
            {
                void* code = JitHost.Compile(entry.Method);
                lock (s_lock)
                {
                    if (entry.Code == null)
                    {
                        entry.Code = code;
                        *entry.Cell = code;
                    }
                }
            }
            return entry.Code;
        }

        /// <summary>Called by <c>osnet_jit_prestub</c> with the precode's index; returns the code to continue in.</summary>
        [RuntimeExport("osnet_jit_prepare")]
        private static void* Prepare(nint index)
        {
            Entry entry;
            lock (s_lock)
                entry = s_byIndex[(int)index];
            return EnsureCompiled(entry);
        }
    }
}

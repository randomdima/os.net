using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using Internal.TypeSystem;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Lazy compilation. Every app method has a precode: a stable entry point (for vtables and function
    /// pointers) that jumps through the method's cell. The cell starts at the precode's tail, which enters the
    /// JIT; once the method is compiled the cell holds its code. JIT-compiled callers call through the cell.
    /// </summary>
    /// <remarks>
    /// Precode (code heap, 48 bytes; the cell is data in the RX mapping, written through the RW alias):
    /// <code>
    ///   +0   jmp [rip+2]            ; through the cell
    ///   +8   cell                   ; initially +16, later the compiled code
    ///   +16  mov r10, index
    ///   +26  jmp [rip+0]
    ///   +32  .quad osnet_jit_prestub
    /// </code>
    /// <c>osnet_jit_prestub</c> (boot/entry.S) preserves the argument registers around <see cref="Prepare"/>.
    /// </remarks>
    internal static unsafe class MethodEntryPoints
    {
        [RuntimeImport("osnet_jit_prestub"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Prestub();

        private const int PrecodeBytes = 48;
        private const int CellOffset = 8;
        private const int TailOffset = 16;
        private const int UnboxingStubBytes = 16;

        private sealed class Entry
        {
            public MethodDesc Method;
            public byte* Precode;
            public void* Code;
            public void* UnboxingStub;
        }

        private static readonly Dictionary<MethodDesc, Entry> s_entries = new Dictionary<MethodDesc, Entry>();
        private static readonly List<Entry> s_byIndex = new List<Entry>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>The stable entry point of <paramref name="method"/>: its precode, or the native code it is bound to.</summary>
        public static void* EntryPoint(MethodDesc method)
            => NativeBinding.IsNative(method) ? NativeBinding.Target(method) : GetEntry(method).Precode;

        /// <summary>The cell that calls to <paramref name="method"/> go through.</summary>
        public static void** Cell(MethodDesc method) => (void**)(GetEntry(method).Precode + CellOffset);

        /// <summary>
        /// Entry point for calls through a boxed value type's vtable: moves <c>this</c> past the MethodTable
        /// pointer to the value, then continues in <paramref name="method"/>.
        /// </summary>
        public static void* UnboxingStub(MethodDesc method)
        {
            Entry entry = GetEntry(method);
            lock (s_lock)
            {
                if (entry.UnboxingStub == null)
                {
                    byte* writable = CodeHeap.Allocate(UnboxingStubBytes, 16, out byte* stub);
                    writable[0] = 0x48; writable[1] = 0x83; writable[2] = 0xC7; writable[3] = 0x08;    // add rdi, 8
                    writable[4] = 0xFF; writable[5] = 0x25;                                             // jmp [rip+disp32] -> cell
                    *(int*)(writable + 6) = (int)(entry.Precode + CellOffset - (stub + 10));
                    entry.UnboxingStub = stub;
                }
                return entry.UnboxingStub;
            }
        }

        /// <summary>The compiled code of <paramref name="method"/>, compiling it now if needed.</summary>
        public static void* Code(MethodDesc method)
            => NativeBinding.IsNative(method) ? NativeBinding.Target(method) : EnsureCompiled(GetEntry(method));

        private static Entry GetEntry(MethodDesc method)
        {
            lock (s_lock)
            {
                if (s_entries.TryGetValue(method, out Entry entry))
                    return entry;
                entry = new Entry { Method = method, Precode = CreatePrecode(s_byIndex.Count) };
                s_entries.Add(method, entry);
                s_byIndex.Add(entry);
                return entry;
            }
        }

        private static byte* CreatePrecode(int index)
        {
            byte* writable = CodeHeap.Allocate(PrecodeBytes, 16, out byte* precode);
            writable[0] = 0xFF; writable[1] = 0x25;                         // jmp [rip+2]
            *(uint*)(writable + 2) = CellOffset - 6;
            writable[6] = 0xCC; writable[7] = 0xCC;
            *(ulong*)(writable + CellOffset) = (ulong)(precode + TailOffset);
            writable[16] = 0x49; writable[17] = 0xBA;                       // mov r10, imm64
            *(ulong*)(writable + 18) = (ulong)index;
            writable[26] = 0xFF; writable[27] = 0x25;                       // jmp [rip+0]
            *(uint*)(writable + 28) = 0;
            *(ulong*)(writable + 32) = (ulong)(delegate*<void>)&Prestub;
            return precode;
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
                        *(void**)CodeHeap.WritableAlias(entry.Precode + CellOffset) = code;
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
            JitFailure failure;
            try
            {
                return EnsureCompiled(entry);
            }
            catch (JitFailure e)
            {
                failure = e;
            }
            // Thrown from here, outside the kernel's own dispatch, it unwinds through the prestub into the caller:
            // the app sees the failure as its own exception type, which it can catch.
            void* exception = AppObjects.NewException(failure.AppExceptionNamespace, failure.AppExceptionName, failure.Message);
            AppClassLibrary.ThrowingFromKernel(exception);
            ThrowInApp(exception);
            return null;
        }

        [RuntimeImport("RhpThrowEx"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ThrowInApp(void* exception);
    }
}

using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime.Jit
{
    /// <summary>
    /// Memory for JIT-generated code and its read-only data. Every frame is mapped twice: read+execute where
    /// code runs, and read+write where the JIT writes it (its <c>blockRW</c>), so no page is ever both writable
    /// and executable. The executable range lies within rel32 reach of the kernel image.
    /// </summary>
    internal static unsafe class CodeHeap
    {
        private const ulong ReservedBytes = 64UL * 1024 * 1024;

        private static ulong s_executableBase;
        private static ulong s_writableBase;
        private static ulong s_used;
        private static ulong s_mapped;

        public static ulong UsedBytes => s_used;


        /// <param name="executable">Address the code runs at.</param>
        /// <returns>Address to write the same bytes through.</returns>
        public static byte* Allocate(ulong size, ulong alignment, out byte* executable)
        {
            if (alignment == 0)
                alignment = 1;
            InterruptGuard guard = InterruptGuard.Enter();
            if (s_executableBase == 0)
            {
                s_executableBase = KernelAddressSpace.ReserveNearKernel(ReservedBytes);
                s_writableBase = KernelAddressSpace.ReserveRange(ReservedBytes);
            }
            ulong offset = (s_used + alignment - 1) & ~(alignment - 1);
            ulong end = offset + size;
            if (end > ReservedBytes)
                Panic.Halt("JIT code heap exhausted");
            PageTables* tables = KernelAddressSpace.Tables;
            while (s_mapped < end)
            {
                ulong frame = PhysicalMemory.AllocateZeroedFrame();
                tables->Map4K(s_executableBase + s_mapped, frame, PageFlags.Executable);
                tables->Map4K(s_writableBase + s_mapped, frame, PageFlags.Writable);
                s_mapped += PageTables.Size4K;
            }
            s_used = end;
            guard.Exit();
            executable = (byte*)(s_executableBase + offset);
            return (byte*)(s_writableBase + offset);
        }

        /// <summary>
        /// Returns the most recent allocation, ending at <paramref name="executable"/> + <paramref name="size"/>, to the
        /// heap (a failed compilation's code). Anything allocated after it since keeps it: then it stays allocated.
        /// </summary>
        public static void ReleaseIfLast(byte* executable, ulong size)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            ulong offset = (ulong)executable - s_executableBase;
            if (offset + size == s_used)
            {
                s_used = offset;
                MemoryOps.Zero((byte*)(s_writableBase + offset), (nuint)size);
            }
            guard.Exit();
        }

        /// <summary>The writable alias of an address inside the executable range.</summary>
        public static byte* WritableAlias(void* executable) => (byte*)(s_writableBase + ((ulong)executable - s_executableBase));

        public static bool Contains(void* address) => (ulong)address >= s_executableBase && (ulong)address < s_executableBase + s_used;
    }
}

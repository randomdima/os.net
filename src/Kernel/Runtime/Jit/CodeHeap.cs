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
        private const ulong Granule = 16;

        private static ulong s_executableBase;
        private static ulong s_writableBase;
        private static ulong s_used;
        private static ulong s_mapped;
        private static ulong s_inUse;

        /// <summary>Freed ranges, address-ordered and coalesced: (offset, size) in native memory, 0-terminated by count.</summary>
        private static ulong* s_free;
        private static int s_freeCount;
        private static int s_freeCapacity;

        /// <summary>The highest offset ever allocated.</summary>
        public static ulong UsedBytes => s_used;

        /// <summary>Bytes allocated and not freed.</summary>
        public static ulong InUseBytes => s_inUse;


        /// <param name="executable">Address the code runs at.</param>
        /// <returns>Address to write the same bytes through.</returns>
        public static byte* Allocate(ulong size, ulong alignment, out byte* executable)
        {
            // Granules of 16 bytes, so freed ranges stay aligned for the next code.
            size = (size + Granule - 1) & ~(Granule - 1);
            if (alignment < Granule)
                alignment = Granule;
            InterruptGuard guard = InterruptGuard.Enter();
            if (s_executableBase == 0)
            {
                s_executableBase = KernelAddressSpace.ReserveNearKernel(ReservedBytes);
                s_writableBase = KernelAddressSpace.ReserveRange(ReservedBytes);
            }
            ulong reused = TakeFree(size, alignment);
            if (reused != ulong.MaxValue)
            {
                s_inUse += size;
                guard.Exit();
                executable = (byte*)(s_executableBase + reused);
                return (byte*)(s_writableBase + reused);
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
            s_inUse += size;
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
            size = (size + Granule - 1) & ~(Granule - 1);
            InterruptGuard guard = InterruptGuard.Enter();
            ulong offset = (ulong)executable - s_executableBase;
            if (offset + size == s_used)
            {
                s_used = offset;
                s_inUse -= size;
                MemoryOps.Zero((byte*)(s_writableBase + offset), (nuint)size);
            }
            guard.Exit();
        }

        /// <summary>
        /// Returns code no stack, cell or table refers to any more (an unloaded app's) for reuse; it is filled with
        /// <c>int3</c>, so a stale call traps instead of running whatever comes next.
        /// </summary>
        public static void Free(byte* executable, ulong size)
        {
            size = (size + Granule - 1) & ~(Granule - 1);
            if (size == 0)
                return;
            InterruptGuard guard = InterruptGuard.Enter();
            ulong offset = (ulong)executable - s_executableBase;
            MemoryOps.Fill((byte*)(s_writableBase + offset), 0xCC, (nuint)size);
            s_inUse -= size;
            if (s_freeCount == s_freeCapacity)
            {
                int capacity = s_freeCapacity == 0 ? 256 : s_freeCapacity * 2;
                var grown = (ulong*)NativeHeap.Allocate((ulong)capacity * 2 * sizeof(ulong));
                for (int i = 0; i < 2 * s_freeCount; i++)
                    grown[i] = s_free[i];
                NativeHeap.Free(s_free);
                s_free = grown;
                s_freeCapacity = capacity;
            }
            int at = 0;
            while (at < s_freeCount && s_free[2 * at] < offset)
                at++;
            for (int i = s_freeCount; i > at; i--)
            {
                s_free[2 * i] = s_free[2 * (i - 1)];
                s_free[2 * i + 1] = s_free[2 * (i - 1) + 1];
            }
            s_free[2 * at] = offset;
            s_free[2 * at + 1] = size;
            s_freeCount++;
            if (at + 1 < s_freeCount && offset + size == s_free[2 * (at + 1)])
                Merge(at);
            if (at > 0 && s_free[2 * (at - 1)] + s_free[2 * (at - 1) + 1] == offset)
                Merge(at - 1);
            guard.Exit();
        }

        /// <summary>Joins free range <paramref name="at"/> with the next one.</summary>
        private static void Merge(int at)
        {
            s_free[2 * at + 1] += s_free[2 * (at + 1) + 1];
            for (int i = at + 1; i < s_freeCount - 1; i++)
            {
                s_free[2 * i] = s_free[2 * (i + 1)];
                s_free[2 * i + 1] = s_free[2 * (i + 1) + 1];
            }
            s_freeCount--;
        }

        /// <summary>The first freed range that starts aligned and fits; its offset, or <see cref="ulong.MaxValue"/>.</summary>
        private static ulong TakeFree(ulong size, ulong alignment)
        {
            for (int i = 0; i < s_freeCount; i++)
            {
                ulong start = s_free[2 * i];
                ulong available = s_free[2 * i + 1];
                if ((start & (alignment - 1)) != 0 || available < size)
                    continue;
                if (available > size)
                {
                    s_free[2 * i] = start + size;
                    s_free[2 * i + 1] = available - size;
                }
                else
                {
                    Remove(i);
                }
                MemoryOps.Zero((byte*)(s_writableBase + start), (nuint)size);
                return start;
            }
            return ulong.MaxValue;
        }

        private static void Remove(int index)
        {
            for (int i = index; i < s_freeCount - 1; i++)
            {
                s_free[2 * i] = s_free[2 * (i + 1)];
                s_free[2 * i + 1] = s_free[2 * (i + 1) + 1];
            }
            s_freeCount--;
        }

        /// <summary>The writable alias of an address inside the executable range.</summary>
        public static byte* WritableAlias(void* executable) => (byte*)(s_writableBase + ((ulong)executable - s_executableBase));

        public static bool Contains(void* address) => (ulong)address >= s_executableBase && (ulong)address < s_executableBase + s_used;
    }
}

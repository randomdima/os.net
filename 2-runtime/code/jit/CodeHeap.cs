using System;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime.Jit
{
    /// <summary>
    /// Memory for JIT-generated code and its read-only data. Every frame is mapped twice: read+execute where
    /// code runs, and read+write where the JIT writes it (its <c>blockRW</c>), so no page is ever both writable
    /// and executable. The executable ranges lie within rel32 reach of the kernel image.
    /// </summary>
    /// <remarks>
    /// The heap grows by segments of <see cref="SegmentBytes"/>, reserved in the near-kernel range as earlier ones fill
    /// (Tech-Debt E14); when that range is used up, or no frame is free, allocation throws <see cref="OutOfMemoryException"/>. Freed code (an
    /// unloaded app's, replaced tier-0 code) is reused through an address-ordered free list.
    /// </remarks>
    internal static unsafe class CodeHeap
    {
        private const ulong SegmentBytes = 64UL * 1024 * 1024;
        private const int MaxSegments = 8;
        private const ulong Granule = 16;

        private struct Segment
        {
            public ulong Executable;
            public ulong Writable;
            public ulong Used;
            public ulong Mapped;
        }

        /// <summary>Inline, so the heap needs no class constructor: it is used under the kernel lock.</summary>
        private struct SegmentTable
        {
            private fixed ulong _fields[MaxSegments * 4];

            public Segment* this[int index]
            {
                get
                {
                    fixed (ulong* fields = _fields)
                        return (Segment*)fields + index;
                }
            }
        }

        private static SegmentTable s_segments;
        private static int s_segmentCount;
        private static ulong s_used;
        private static ulong s_inUse;

        /// <summary>Freed ranges, address-ordered and coalesced within a segment: (executable address, size) pairs.</summary>
        private static ulong* s_free;
        private static int s_freeCount;
        private static int s_freeCapacity;

        /// <summary>Bytes ever handed out from segments, freed or not.</summary>
        public static ulong UsedBytes => s_used;

        /// <summary>Bytes allocated and not freed.</summary>
        public static ulong InUseBytes => s_inUse;

        /// <summary>Bytes backed by frames, in every segment.</summary>
        public static ulong MappedBytes
        {
            get
            {
                ulong mapped = 0;
                int count = System.Threading.Volatile.Read(ref s_segmentCount);
                for (int i = 0; i < count; i++)
                    mapped += s_segments[i]->Mapped;
                return mapped;
            }
        }

        /// <param name="executable">Address the code runs at.</param>
        /// <returns>Address to write the same bytes through.</returns>
        /// <exception cref="OutOfMemoryException">The near-kernel range has no room for another segment, or no frame is free.</exception>
        public static byte* Allocate(ulong size, ulong alignment, out byte* executable)
        {
            // Granules of 16 bytes, so freed ranges stay aligned for the next code.
            size = (size + Granule - 1) & ~(Granule - 1);
            if (alignment < Granule)
                alignment = Granule;
            if (size > SegmentBytes)
                throw new OutOfMemoryException();
            InterruptGuard guard = InterruptGuard.Enter();
            ulong address = TakeFree(size, alignment);
            if (address == 0)
            {
                Segment* segment = s_segmentCount == 0 ? null : s_segments[s_segmentCount - 1];
                ulong offset = segment == null ? 0 : (segment->Used + alignment - 1) & ~(alignment - 1);
                if (segment == null || offset + size > SegmentBytes)
                {
                    segment = AddSegment();
                    if (segment == null)
                    {
                        guard.Exit();
                        throw new OutOfMemoryException();
                    }
                    offset = 0;
                }
                ulong end = offset + size;
                PageTables* tables = KernelAddressSpace.Tables;
                while (segment->Mapped < end)
                {
                    // A compilation fails with the exception; a panic here took the machine down for one app's method.
                    ulong frame = PhysicalMemory.TryAllocateFrame();
                    if (frame == 0)
                    {
                        guard.Exit();
                        throw new OutOfMemoryException();
                    }
                    PhysicalMemory.Zero(PhysicalMemory.ToVirtual(frame), PageTables.Size4K);
                    tables->Map4K(segment->Executable + segment->Mapped, frame, PageFlags.Executable);
                    tables->Map4K(segment->Writable + segment->Mapped, frame, PageFlags.Writable);
                    segment->Mapped += PageTables.Size4K;
                }
                s_used += end - segment->Used;
                segment->Used = end;
                address = segment->Executable + offset;
            }
            s_inUse += size;
            byte* writable = WritableAliasLocked(address);
            guard.Exit();
            executable = (byte*)address;
            return writable;
        }

        /// <summary>A new segment near the kernel; null when there is no room. Under the kernel lock.</summary>
        private static Segment* AddSegment()
        {
            if (s_segmentCount == MaxSegments)
                return null;
            ulong executable = KernelAddressSpace.TryReserveNearKernel(SegmentBytes);
            if (executable == 0)
                return null;
            Segment* segment = s_segments[s_segmentCount];
            segment->Executable = executable;
            segment->Writable = KernelAddressSpace.ReserveRange(SegmentBytes);
            segment->Used = 0;
            segment->Mapped = 0;
            System.Threading.Volatile.Write(ref s_segmentCount, s_segmentCount + 1);
            return segment;
        }

        /// <summary>
        /// Returns the most recent allocation, ending at <paramref name="executable"/> + <paramref name="size"/>, to the
        /// heap (a failed compilation's code). Anything allocated after it since keeps it: then it stays allocated.
        /// </summary>
        public static void ReleaseIfLast(byte* executable, ulong size)
        {
            size = (size + Granule - 1) & ~(Granule - 1);
            InterruptGuard guard = InterruptGuard.Enter();
            Segment* segment = s_segmentCount == 0 ? null : s_segments[s_segmentCount - 1];
            if (segment != null && (ulong)executable + size == segment->Executable + segment->Used && (ulong)executable >= segment->Executable)
            {
                segment->Used -= size;
                s_used -= size;
                s_inUse -= size;
                MemoryOps.Zero(WritableAliasLocked((ulong)executable), (nuint)size);
            }
            guard.Exit();
        }

        /// <summary>
        /// Returns code no stack, cell or table refers to any more (an unloaded app's, replaced tier-0 code) for reuse; it
        /// is filled with <c>int3</c>, so a stale call traps instead of running whatever comes next.
        /// </summary>
        public static void Free(byte* executable, ulong size)
        {
            size = (size + Granule - 1) & ~(Granule - 1);
            if (size == 0)
                return;
            InterruptGuard guard = InterruptGuard.Enter();
            ulong address = (ulong)executable;
            MemoryOps.Fill(WritableAliasLocked(address), 0xCC, (nuint)size);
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
            int at = FirstFreeAtOrAfter(address);
            Shift(at, 1);
            s_free[2 * at] = address;
            s_free[2 * at + 1] = size;
            // Segments are not contiguous with each other, but adjacent ranges in one segment are; ranges in different
            // segments never touch, since a segment is followed by other reservations.
            if (at + 1 < s_freeCount && address + size == s_free[2 * (at + 1)])
                Merge(at);
            if (at > 0 && s_free[2 * (at - 1)] + s_free[2 * (at - 1) + 1] == address)
                Merge(at - 1);
            guard.Exit();
        }

        /// <summary>Joins free range <paramref name="at"/> with the next one.</summary>
        private static void Merge(int at)
        {
            s_free[2 * at + 1] += s_free[2 * (at + 1) + 1];
            Remove(at + 1);
        }

        /// <summary>The index of the first free range starting at or after <paramref name="address"/>.</summary>
        private static int FirstFreeAtOrAfter(ulong address)
        {
            int low = 0, high = s_freeCount;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (s_free[2 * mid] < address)
                    low = mid + 1;
                else
                    high = mid;
            }
            return low;
        }

        /// <summary>Moves the ranges from <paramref name="from"/> on by <paramref name="by"/> places (±1), adjusting the count.</summary>
        /// <remarks>An unloaded app frees each method's code on its own: tens of thousands of ranges for Roslyn.</remarks>
        private static void Shift(int from, int by)
        {
            int moved = s_freeCount - from;
            if (moved > 0)
                MemoryOps.Move((byte*)(s_free + 2 * (from + by)), (byte*)(s_free + 2 * from), (nuint)moved * 2 * sizeof(ulong));
            s_freeCount += by;
        }

        /// <summary>The first freed range that starts aligned and fits; its address, or 0.</summary>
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
                MemoryOps.Zero(WritableAliasLocked(start), (nuint)size);
                return start;
            }
            return 0;
        }

        private static void Remove(int index) => Shift(index + 1, -1);

        private static byte* WritableAliasLocked(ulong executable)
        {
            for (int i = 0; i < s_segmentCount; i++)
            {
                Segment* segment = s_segments[i];
                if (executable >= segment->Executable && executable < segment->Executable + SegmentBytes)
                    return (byte*)(segment->Writable + (executable - segment->Executable));
            }
            Panic.Halt("not an address in the code heap");
            return null;
        }

        /// <summary>The writable alias of an address inside the executable range.</summary>
        /// <remarks>Segments are only ever added, and published after they are filled in: no lock is needed to read them.</remarks>
        public static byte* WritableAlias(void* executable) => WritableAliasLocked((ulong)executable);

        public static bool Contains(void* address)
        {
            int count = System.Threading.Volatile.Read(ref s_segmentCount);
            for (int i = 0; i < count; i++)
            {
                Segment* segment = s_segments[i];
                if ((ulong)address >= segment->Executable && (ulong)address < segment->Executable + segment->Used)
                    return true;
            }
            return false;
        }
    }
}

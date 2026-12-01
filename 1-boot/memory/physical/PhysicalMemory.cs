using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Memory
{
    /// <summary>Physical frame allocator over the Limine memory map, plus physical↔virtual translation through the HHDM.</summary>
    /// <remarks>
    /// Only <see cref="MemmapType.Usable"/> memory is handed out. Bootloader-reclaimable memory still holds
    /// the Limine responses and the boot stack, and stays reserved until nothing references it.
    /// </remarks>
    /// <remarks>
    /// The bitmap has its own spinlock, not the kernel lock: stack growth takes frames in the page-fault handler, where the
    /// kernel lock could park the CPU for a collection on the wrong stack.
    /// </remarks>
    internal static unsafe class PhysicalMemory
    {
        public const ulong FrameSize = 4096;

        private static FrameBitmap s_frames;
#pragma warning disable CS0649 // accessed through `fixed`
        private static SpinLock s_lock;
#pragma warning restore CS0649
        private static ulong s_hhdmOffset;
        private static ulong s_lowestFreeFrames = ulong.MaxValue;

        public static ulong HhdmOffset => s_hhdmOffset;
        public static ulong FreeBytes => s_frames.FreeCount * FrameSize;
        /// <summary>The fewest frames free since <see cref="ResetLowestFree"/>: how much of the reserve beside the GC heap was used at most.</summary>
        public static ulong LowestFreeBytes => (s_lowestFreeFrames == ulong.MaxValue ? s_frames.FreeCount : s_lowestFreeFrames) * FrameSize;
        /// <summary>Usable RAM in the memory map, which the allocator manages; not the bitmap's span, which includes the holes between entries.</summary>
        public static ulong ManagedBytes => s_usableFrames * FrameSize;
        private static ulong s_usableFrames;

        /// <param name="keptBase">Usable memory never handed out, page-aligned (the boot record's window); <paramref name="keptBytes"/> 0 for none.</param>
        public static void Initialize(MemmapResponse* memmap, ulong hhdmOffset, ulong keptBase = 0, ulong keptBytes = 0)
        {
            s_hhdmOffset = hhdmOffset;

            ulong frameCount = UsableFrames.Span(memmap, FrameSize);
            ulong storageBytes = FrameBitmap.StorageBytes(frameCount);
            ulong storagePhysical = FindStorage(memmap, storageBytes, keptBase, keptBytes);

            s_frames.Initialize((ulong*)ToVirtual(storagePhysical), frameCount);
            s_usableFrames = UsableFrames.MarkFree(ref s_frames, memmap, FrameSize);

            s_frames.MarkUsed(storagePhysical / FrameSize, AlignUp(storageBytes, FrameSize) / FrameSize);
            if (keptBytes != 0)
                s_frames.MarkUsed(keptBase / FrameSize, AlignUp(keptBytes, FrameSize) / FrameSize);
            // Physical address 0 doubles as "no frame"; never hand it out.
            s_frames.MarkUsed(0, 1);
        }

        public static ulong AllocateFrame()
        {
            ulong frame = TryAllocateFrame();
            if (frame == 0)
            {
                if (ReportExhausted != null)
                    ReportExhausted("out of physical memory");
                Panic.Halt("out of physical memory");
            }
            return frame;
        }

        /// <summary>Logs what holds the memory before the panic for want of a frame (2-runtime's <c>ReserveReport</c>).</summary>
        public static delegate*<string, void> ReportExhausted;

        /// <summary>A frame's physical address, or 0 when none is free. Safe with interrupts off and in exception handlers.</summary>
        public static ulong TryAllocateFrame()
        {
            fixed (SpinLock* guard = &s_lock)
            {
                ulong flags = guard->Acquire();
                bool allocated = s_frames.TryAllocate(out ulong frame);
                NoteFree();
                guard->Release(flags);
                return allocated ? frame * FrameSize : 0;
            }
        }

        public static ulong AllocateZeroedFrame()
        {
            ulong physical = AllocateFrame();
            Zero(ToVirtual(physical), FrameSize);
            return physical;
        }

        /// <summary>Physically contiguous, zeroed frames (DMA buffers, page-table pools).</summary>
        public static ulong AllocateContiguous(ulong frameCount, ulong alignmentBytes)
        {
            ulong physical = TryAllocateContiguous(frameCount, alignmentBytes);
            if (physical == 0)
                Panic.Halt("out of contiguous physical memory");
            return physical;
        }

        /// <summary>As <see cref="AllocateContiguous"/>, but 0 when no such run is free.</summary>
        public static ulong TryAllocateContiguous(ulong frameCount, ulong alignmentBytes)
        {
            ulong alignmentFrames = alignmentBytes < FrameSize ? 1 : alignmentBytes / FrameSize;
            bool allocated;
            ulong first;
            fixed (SpinLock* guard = &s_lock)
            {
                ulong flags = guard->Acquire();
                allocated = s_frames.TryAllocateContiguous(frameCount, alignmentFrames, out first);
                NoteFree();
                guard->Release(flags);
            }
            if (!allocated)
                return 0;
            ulong physical = first * FrameSize;
            Zero(ToVirtual(physical), frameCount * FrameSize);
            return physical;
        }

        public static void FreeFrame(ulong physical)
        {
            bool freed;
            fixed (SpinLock* guard = &s_lock)
            {
                ulong flags = guard->Acquire();
                freed = physical % FrameSize == 0 && s_frames.Free(physical / FrameSize);
                guard->Release(flags);
            }
            if (!freed)
                Panic.Halt("invalid or double free of a physical frame");
        }

        /// <summary>Starts the low-water mark once the GC heap is carved out.</summary>
        public static void ResetLowestFree() => s_lowestFreeFrames = s_frames.FreeCount;

        private static void NoteFree()
        {
            if (s_frames.FreeCount < s_lowestFreeFrames)
                s_lowestFreeFrames = s_frames.FreeCount;
        }

        public static bool IsAllocated(ulong physical) => !s_frames.IsFree(physical / FrameSize);

        public static ulong ToVirtual(ulong physical) => physical + s_hhdmOffset;

        /// <summary>Physical address of a direct-map (HHDM) virtual address.</summary>
        public static ulong FromVirtual(ulong virtualAddress) => virtualAddress - s_hhdmOffset;

        public static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) & ~(alignment - 1);
        public static ulong AlignDown(ulong value, ulong alignment) => value & ~(alignment - 1);

        private static ulong FindStorage(MemmapResponse* memmap, ulong bytes, ulong keptBase, ulong keptBytes)
        {
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type != MemmapType.Usable || entry->Base == 0)
                    continue;
                ulong start = AlignUp(entry->Base, FrameSize);
                if (keptBytes != 0 && start < keptBase + keptBytes && keptBase < start + bytes)
                    start = AlignUp(keptBase + keptBytes, FrameSize);
                if (start + bytes <= entry->Base + entry->Length)
                    return start;
            }
            Panic.Halt("no usable region can hold the frame bitmap");
            return 0;
        }

        public static void Zero(ulong virtualAddress, ulong bytes) => Runtime.MemoryOps.Zero((byte*)virtualAddress, (nuint)bytes);
    }
}

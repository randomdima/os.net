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
    internal static unsafe class PhysicalMemory
    {
        public const ulong FrameSize = 4096;

        private static FrameBitmap s_frames;
        private static ulong s_hhdmOffset;

        public static ulong HhdmOffset => s_hhdmOffset;
        public static ulong FreeBytes => s_frames.FreeCount * FrameSize;
        public static ulong ManagedBytes => s_frames.FrameCount * FrameSize;

        public static void Initialize(MemmapResponse* memmap, ulong hhdmOffset)
        {
            s_hhdmOffset = hhdmOffset;

            ulong highestUsableEnd = 0;
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type == MemmapType.Usable && entry->Base + entry->Length > highestUsableEnd)
                    highestUsableEnd = entry->Base + entry->Length;
            }

            ulong frameCount = highestUsableEnd / FrameSize;
            ulong storageBytes = FrameBitmap.StorageBytes(frameCount);
            ulong storagePhysical = FindStorage(memmap, storageBytes);

            s_frames.Initialize((ulong*)ToVirtual(storagePhysical), frameCount);
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type != MemmapType.Usable)
                    continue;
                ulong first = AlignUp(entry->Base, FrameSize) / FrameSize;
                ulong end = AlignDown(entry->Base + entry->Length, FrameSize) / FrameSize;
                if (end > first)
                    s_frames.MarkFree(first, end - first);
            }

            s_frames.MarkUsed(storagePhysical / FrameSize, AlignUp(storageBytes, FrameSize) / FrameSize);
            // Physical address 0 doubles as "no frame"; never hand it out.
            s_frames.MarkUsed(0, 1);
        }

        public static ulong AllocateFrame()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            bool allocated = s_frames.TryAllocate(out ulong frame);
            guard.Exit();
            if (!allocated)
                Panic.Halt("out of physical memory");
            return frame * FrameSize;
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
            InterruptGuard guard = InterruptGuard.Enter();
            bool allocated = s_frames.TryAllocateContiguous(frameCount, alignmentFrames, out ulong first);
            guard.Exit();
            if (!allocated)
                return 0;
            ulong physical = first * FrameSize;
            Zero(ToVirtual(physical), frameCount * FrameSize);
            return physical;
        }

        public static void FreeFrame(ulong physical)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            bool freed = physical % FrameSize == 0 && s_frames.Free(physical / FrameSize);
            guard.Exit();
            if (!freed)
                Panic.Halt("invalid or double free of a physical frame");
        }

        public static bool IsAllocated(ulong physical) => !s_frames.IsFree(physical / FrameSize);

        public static ulong ToVirtual(ulong physical) => physical + s_hhdmOffset;

        /// <summary>Physical address of a direct-map (HHDM) virtual address.</summary>
        public static ulong FromVirtual(ulong virtualAddress) => virtualAddress - s_hhdmOffset;

        public static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) & ~(alignment - 1);
        public static ulong AlignDown(ulong value, ulong alignment) => value & ~(alignment - 1);

        private static ulong FindStorage(MemmapResponse* memmap, ulong bytes)
        {
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type != MemmapType.Usable || entry->Base == 0)
                    continue;
                ulong start = AlignUp(entry->Base, FrameSize);
                if (start + bytes <= entry->Base + entry->Length)
                    return start;
            }
            Panic.Halt("no usable region can hold the frame bitmap");
            return 0;
        }

        private static void Zero(ulong virtualAddress, ulong bytes) => Runtime.MemoryOps.Zero((byte*)virtualAddress, (nuint)bytes);
    }
}

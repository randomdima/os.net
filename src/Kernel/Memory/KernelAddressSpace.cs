using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Memory
{
    /// <summary>
    /// The kernel's own page tables, replacing the bootloader's, and the kernel virtual range allocator.
    /// </summary>
    /// <remarks>
    /// Layout (4-level paging):
    /// <list type="bullet">
    /// <item>HHDM at the Limine offset: every non-reserved physical range, RW, NX.</item>
    /// <item><see cref="DynamicBase"/> (PML4 slot 510): stacks, MMIO, and later heaps; reserved by bump allocation.</item>
    /// <item><see cref="NearKernelBase"/> (PML4 slot 511): what must reach the kernel image with rel32 or 32-bit relative pointers: JIT-compiled code and the native heap.</item>
    /// <item>0xFFFFFFFF80000000 (PML4 slot 511): kernel image with W^X per section.</item>
    /// </list>
    /// </remarks>
    internal static unsafe class KernelAddressSpace
    {
        public const ulong DynamicBase = 0xFFFF_FF00_0000_0000;
        public const ulong DynamicSize = 512UL * 1024 * 1024 * 1024;

        /// <summary>1 GiB below the kernel image: every address here is within ±2 GiB of all of the image.</summary>
        public const ulong NearKernelBase = 0xFFFF_FFFF_4000_0000;
        public const ulong NearKernelSize = 1UL * 1024 * 1024 * 1024;

        private static PageTables s_tables;
        private static ulong s_nextDynamic;
        private static ulong s_nextNearKernel = NearKernelBase;

        public static PageTables* Tables
        {
            get { fixed (PageTables* tables = &s_tables) return tables; }
        }

        public static void Initialize(BootRequests* boot)
        {
            var exe = (ExecutableAddressResponse*)boot->ExecutableAddress.Response;
            var memmap = (MemmapResponse*)boot->Memmap.Response;

            PageTables.ConfigureNoExecute(CpuFeatures.NoExecute);
            s_tables = PageTables.Create();

            MapKernelImage(exe);
            MapHigherHalfDirectMap(memmap);

            ulong stackProbe = Cpu.ReadFramePointer();
            if (s_tables.Translate(stackProbe) == ulong.MaxValue)
                Panic.Halt("the boot stack is not covered by the new page tables");

            s_tables.Activate();
            s_nextDynamic = DynamicBase;
        }

        /// <summary>Reserves a page-aligned virtual range in the dynamic region. Ranges are never reused (until a real VA allocator exists).</summary>
        public static ulong ReserveRange(ulong bytes)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            ulong start = s_nextDynamic;
            s_nextDynamic += PhysicalMemory.AlignUp(bytes, PageTables.Size4K);
            bool exhausted = s_nextDynamic > DynamicBase + DynamicSize;
            guard.Exit();
            if (exhausted)
                Panic.Halt("kernel dynamic virtual range exhausted");
            return start;
        }

        /// <summary>
        /// Reserves a range within rel32 reach of the kernel image, for code that calls kernel functions and is
        /// called from them directly (RyuJIT emits <c>call rel32</c> to runtime helpers).
        /// </summary>
        public static ulong ReserveNearKernel(ulong bytes)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            ulong start = s_nextNearKernel;
            s_nextNearKernel += PhysicalMemory.AlignUp(bytes, PageTables.Size4K);
            bool exhausted = s_nextNearKernel > NearKernelBase + NearKernelSize;
            guard.Exit();
            if (exhausted)
                Panic.Halt("near-kernel virtual range exhausted");
            return start;
        }

        /// <summary>Maps device registers; returns the virtual address corresponding to <paramref name="physical"/>.</summary>
        public static ulong MapMmio(ulong physical, ulong bytes, CacheMode cache = CacheMode.Uncached)
        {
            ulong first = PhysicalMemory.AlignDown(physical, PageTables.Size4K);
            ulong length = PhysicalMemory.AlignUp(physical + bytes, PageTables.Size4K) - first;
            ulong virtualBase = ReserveRange(length);
            InterruptGuard guard = InterruptGuard.Enter();
            for (ulong offset = 0; offset < length; offset += PageTables.Size4K)
                s_tables.Map4K(virtualBase + offset, first + offset, PageFlags.Writable, cache);
            guard.Exit();
            return virtualBase + (physical - first);
        }

        /// <summary>Backs the page-aligned range [<paramref name="start"/>, <paramref name="end"/>) with fresh zeroed frames.</summary>
        public static void Commit(ulong start, ulong end, PageFlags flags = PageFlags.Writable)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            for (ulong page = start; page < end; page += PageTables.Size4K)
                s_tables.Map4K(page, PhysicalMemory.AllocateZeroedFrame(), flags);
            guard.Exit();
        }

        /// <summary>Unmaps the page-aligned range [<paramref name="start"/>, <paramref name="end"/>) and frees its frames. The range is not reused.</summary>
        public static void Decommit(ulong start, ulong end)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            for (ulong page = start; page < end; page += PageTables.Size4K)
            {
                ulong frame = s_tables.Unmap4K(page);
                if (frame != 0)
                    PhysicalMemory.FreeFrame(frame);
            }
            guard.Exit();
        }

        /// <summary>Allocates a zeroed kernel stack with an unmapped guard page below it; returns the 16-byte aligned top.</summary>
        public static ulong AllocateStack(ulong bytes, out ulong bottom)
        {
            ulong size = PhysicalMemory.AlignUp(bytes, PageTables.Size4K);
            bottom = ReserveRange(PageTables.Size4K + size) + PageTables.Size4K;
            Commit(bottom, bottom + size);
            return bottom + size;
        }

        /// <summary>Maps zeroed, writable, non-executable kernel memory (not necessarily physically contiguous).</summary>
        public static ulong AllocateZeroed(ulong bytes)
        {
            ulong size = PhysicalMemory.AlignUp(bytes, PageTables.Size4K);
            ulong start = ReserveRange(size);
            Commit(start, start + size);
            return start;
        }

        /// <summary>Unmaps a range from <see cref="AllocateZeroed"/> and frees its frames. The range is not reused.</summary>
        public static void FreeZeroed(ulong start, ulong bytes) => Decommit(start, start + PhysicalMemory.AlignUp(bytes, PageTables.Size4K));

        /// <summary>Unmaps a stack from <see cref="AllocateStack"/> and frees its frames. The range is not reused.</summary>
        public static void FreeStack(ulong bottom, ulong top) => Decommit(bottom, top);

        private static void MapKernelImage(ExecutableAddressResponse* exe)
        {
            KernelImage layout = KernelImage.Current;
            MapImageRange(exe, layout.Start, layout.TextEnd, PageFlags.Executable);
            MapImageRange(exe, layout.RodataStart, layout.RodataEnd, PageFlags.None);
            MapImageRange(exe, layout.DataStart, layout.End, PageFlags.Writable);
        }

        private static void MapImageRange(ExecutableAddressResponse* exe, ulong start, ulong end, PageFlags flags)
        {
            start = PhysicalMemory.AlignDown(start, PageTables.Size4K);
            end = PhysicalMemory.AlignUp(end, PageTables.Size4K);
            for (ulong va = start; va < end; va += PageTables.Size4K)
                s_tables.Map4K(va, va - exe->VirtualBase + exe->PhysicalBase, flags | PageFlags.Global);
        }

        private static void MapHigherHalfDirectMap(MemmapResponse* memmap)
        {
            ulong offset = PhysicalMemory.HhdmOffset;
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type == MemmapType.Reserved || entry->Type == MemmapType.BadMemory)
                    continue;

                ulong start = PhysicalMemory.AlignDown(entry->Base, PageTables.Size4K);
                ulong end = PhysicalMemory.AlignUp(entry->Base + entry->Length, PageTables.Size4K);
                ulong physical = start;
                while (physical < end)
                {
                    bool canUseLarge = (physical & (PageTables.Size2M - 1)) == 0 && end - physical >= PageTables.Size2M;
                    if (canUseLarge && s_tables.Translate(offset + physical) == ulong.MaxValue)
                    {
                        s_tables.Map2M(offset + physical, physical, PageFlags.Writable | PageFlags.Global);
                        physical += PageTables.Size2M;
                    }
                    else
                    {
                        if (s_tables.Translate(offset + physical) == ulong.MaxValue)
                            s_tables.Map4K(offset + physical, physical, PageFlags.Writable | PageFlags.Global);
                        physical += PageTables.Size4K;
                    }
                }
            }
        }
    }
}

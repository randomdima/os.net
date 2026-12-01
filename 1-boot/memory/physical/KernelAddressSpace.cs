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
    /// <item><see cref="DynamicBase"/> (PML4 slot 510): MMIO and heaps, reserved by bump allocation; the upper half is
    /// thread stacks, one 8 MiB slot each (<see cref="AllocateStack"/>).</item>
    /// <item><see cref="NearKernelBase"/> (PML4 slot 511): what must reach the kernel image with rel32 or 32-bit relative pointers: JIT-compiled code and the native heap.</item>
    /// <item>0xFFFFFFFF80000000 (PML4 slot 511): kernel image with W^X per section.</item>
    /// </list>
    /// </remarks>
    internal static unsafe class KernelAddressSpace
    {
        public const ulong DynamicBase = 0xFFFF_FF00_0000_0000;
        public const ulong DynamicSize = 256UL * 1024 * 1024 * 1024;

        /// <summary>Thread stacks: slot n spans [base + n·8 MiB, base + (n+1)·8 MiB), the stack at its top, a guard below.</summary>
        public const ulong StackRegionBase = DynamicBase + DynamicSize;
        private const ulong StackSlotBytes = 8 * 1024 * 1024;
        /// <summary>The largest stack a slot holds, leaving at least a guard page.</summary>
        public const ulong MaxStackBytes = StackSlotBytes - PageTables.Size4K;
        private const int StackSlots = 8192;
        /// <summary>What a new stack starts with: its top page, for the first frames.</summary>
        private const ulong InitialStackCommitBytes = 4096;
        /// <summary>What a freed stack keeps for its next thread, while few are pooled.</summary>
        private const ulong PooledStackCommitBytes = 8 * 1024;
        private const int PooledStacksKeepingPages = 256;
        /// <summary>Frames each CPU keeps for stack growth that faults while the CPU holds a spinlock.</summary>
        public const int FrameReserveSize = 16;

        /// <summary>Per slot: the lowest address of its stack, 0 while the slot is free.</summary>
        private static ulong* s_stackBottoms;
        private static int* s_freeStackSlots;
        private static int s_freeStackSlotCount;
        private static int s_nextStackSlot;
        private static ulong s_stackPagesCommitted;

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
            s_stackBottoms = (ulong*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(StackSlots * sizeof(ulong) / PhysicalMemory.FrameSize, PhysicalMemory.FrameSize));
            s_freeStackSlots = (int*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(StackSlots * sizeof(int) / PhysicalMemory.FrameSize, PhysicalMemory.FrameSize));
        }

        /// <summary>Stack pages committed now, in every slot (demand-committed growth included).</summary>
        public static ulong StackBytesCommitted => System.Threading.Volatile.Read(ref s_stackPagesCommitted) * PageTables.Size4K;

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
        /// <summary>As <see cref="ReserveNearKernel"/>, but 0 when the range has no room.</summary>
        public static ulong TryReserveNearKernel(ulong bytes)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            ulong start = s_nextNearKernel;
            ulong end = start + PhysicalMemory.AlignUp(bytes, PageTables.Size4K);
            bool fits = end <= NearKernelBase + NearKernelSize;
            if (fits)
                s_nextNearKernel = end;
            guard.Exit();
            return fits ? start : 0;
        }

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

        /// <summary>
        /// Maps device memory (registers, a BAR's memory); returns the virtual address corresponding to
        /// <paramref name="physical"/>. A range of 2 MiB or more is mapped with 2 MiB pages wherever the physical
        /// address allows, its virtual address congruent to the physical one modulo 2 MiB.
        /// </summary>
        public static ulong MapMmio(ulong physical, ulong bytes, CacheMode cache = CacheMode.Uncached)
        {
            ulong first = PhysicalMemory.AlignDown(physical, PageTables.Size4K);
            ulong length = PhysicalMemory.AlignUp(physical + bytes, PageTables.Size4K) - first;
            bool large = length >= PageTables.Size2M;
            ulong virtualBase = ReserveRange(large ? length + PageTables.Size2M : length);
            if (large)
                virtualBase = PhysicalMemory.AlignUp(virtualBase, PageTables.Size2M) + (first & (PageTables.Size2M - 1));
            ulong offset = 0;
            while (offset < length)
            {
                // A page at a time with interrupts off: a BAR of a few GiB is thousands of entries (OS-Plan.md §5.1).
                InterruptGuard guard = InterruptGuard.Enter();
                if (large && ((first + offset) & (PageTables.Size2M - 1)) == 0 && length - offset >= PageTables.Size2M)
                {
                    s_tables.Map2M(virtualBase + offset, first + offset, PageFlags.Writable, cache);
                    offset += PageTables.Size2M;
                }
                else
                {
                    s_tables.Map4K(virtualBase + offset, first + offset, PageFlags.Writable, cache);
                    offset += PageTables.Size4K;
                }
                guard.Exit();
            }
            return virtualBase + (physical - first);
        }

        /// <summary>
        /// Maps the frames behind the mapped range [<paramref name="address"/>, +<paramref name="bytes"/>) a second time,
        /// read-only, at a fresh address near the kernel (<see cref="NearKernelBase"/>); returns the alias of
        /// <paramref name="address"/>. For data that 32-bit offsets from that region must reach (a ramdisk file's
        /// manifest resources). Never unmapped: the frames must outlive the kernel's use of the alias.
        /// </summary>
        public static ulong AliasNearKernel(ulong address, ulong bytes)
        {
            ulong first = PhysicalMemory.AlignDown(address, PageTables.Size4K);
            ulong length = PhysicalMemory.AlignUp(address + bytes, PageTables.Size4K) - first;
            ulong alias = ReserveNearKernel(length);
            for (ulong offset = 0; offset < length; offset += PageTables.Size4K)
            {
                InterruptGuard guard = InterruptGuard.Enter();
                ulong frame = s_tables.Translate(first + offset);
                if (frame == ulong.MaxValue)
                    Panic.Halt("alias of an unmapped page");
                s_tables.Map4K(alias + offset, frame, PageFlags.None);
                guard.Exit();
            }
            return alias + (address - first);
        }

        /// <summary>
        /// Maps the frame at <paramref name="physical"/> read-only and executable at a fresh address of the dynamic region: a
        /// reload's trampoline, which the handover's page tables map at the same address.
        /// </summary>
        public static ulong MapExecutablePage(ulong physical)
        {
            ulong page = ReserveRange(PageTables.Size4K);
            InterruptGuard guard = InterruptGuard.Enter();
            s_tables.Map4K(page, physical, PageFlags.Executable);
            guard.Exit();
            return page;
        }

        /// <summary>Backs the page-aligned range [<paramref name="start"/>, <paramref name="end"/>) with fresh zeroed frames.</summary>
        public static void Commit(ulong start, ulong end, PageFlags flags = PageFlags.Writable)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            for (ulong page = start; page < end; page += PageTables.Size4K)
                s_tables.Map4K(page, PhysicalMemory.AllocateZeroedFrame(), flags);
            guard.Exit();
        }

        /// <summary>
        /// Unmaps the page-aligned range [<paramref name="start"/>, <paramref name="end"/>), drops it from every CPU's TLB
        /// (Tech-Debt R7), then frees its frames; returns how many pages were mapped. The range is not reused.
        /// </summary>
        public static int Decommit(ulong start, ulong end)
        {
            const int Batch = 64;
            ulong* frames = stackalloc ulong[Batch];
            int total = 0;
            InterruptGuard guard = InterruptGuard.Enter();
            for (ulong batchStart = start; batchStart < end; batchStart += Batch * PageTables.Size4K)
            {
                ulong batchEnd = end - batchStart > Batch * PageTables.Size4K ? batchStart + Batch * PageTables.Size4K : end;
                int count = 0;
                for (ulong page = batchStart; page < batchEnd; page += PageTables.Size4K)
                {
                    ulong frame = s_tables.UnmapWithoutFlush(page);
                    if (frame != 0)
                        frames[count++] = frame;
                }
                if (count == 0)
                    continue;
                TlbShootdown.Flush(batchStart, batchEnd);       // before a frame can be handed out again
                for (int i = 0; i < count; i++)
                    PhysicalMemory.FreeFrame(frames[i]);
                total += count;
            }
            guard.Exit();
            return total;
        }

        /// <summary>
        /// A kernel stack of <paramref name="bytes"/> at the top of an 8 MiB slot, with the rest of the slot unmapped below as
        /// its guard; returns the 16-byte aligned top. Pages are committed as the stack grows into them, by the page-fault
        /// handler (<see cref="TryCommitStackPage"/>); <paramref name="commitAll"/> commits the whole stack now, for code
        /// that runs where it must not fault (idle loops, early boot).
        /// </summary>
        public static ulong AllocateStack(ulong bytes, out ulong bottom, bool commitAll = false)
        {
            ulong size = PhysicalMemory.AlignUp(bytes, PageTables.Size4K);
            if (size > MaxStackBytes)
                Panic.Halt("stack larger than a stack slot");
            InterruptGuard guard = InterruptGuard.Enter();
            int slot = s_freeStackSlotCount > 0 ? s_freeStackSlots[--s_freeStackSlotCount] : s_nextStackSlot++;
            if (slot >= StackSlots)
                Panic.Halt("stack slots exhausted");
            ulong top = StackRegionBase + (ulong)(slot + 1) * StackSlotBytes;
            bottom = top - size;
            for (ulong table = PhysicalMemory.AlignDown(bottom, PageTables.Size2M); table < top; table += PageTables.Size2M)
                s_tables.PrepareTable(table);
            for (ulong page = commitAll ? bottom : top - InitialStackCommitBytes; page < top; page += PageTables.Size4K)
            {
                if (s_tables.Translate(page) == ulong.MaxValue)
                {
                    s_tables.Map4K(page, PhysicalMemory.AllocateZeroedFrame(), PageFlags.Writable);
                    s_stackPagesCommitted++;
                }
            }
            System.Threading.Volatile.Write(ref s_stackBottoms[slot], bottom);
            guard.Exit();
            return top;
        }

        /// <summary>
        /// The page-fault handler's fast path: <paramref name="address"/> is in a live stack, below what it has committed, so
        /// the stack grows by a zeroed page and the faulting instruction runs again. Interrupts are off, on the #PF IST stack.
        /// </summary>
        /// <remarks>
        /// No kernel lock: the leaf page table exists (<see cref="AllocateStack"/>), frames come from the frame allocator's
        /// spinlock, or from this CPU's reserve when the fault hit code holding a spinlock (possibly that one).
        /// </remarks>
        public static bool TryCommitStackPage(ulong address)
        {
            if (address < StackRegionBase || address >= StackRegionBase + (ulong)StackSlots * StackSlotBytes)
                return false;
            ulong bottom = System.Threading.Volatile.Read(ref s_stackBottoms[(address - StackRegionBase) / StackSlotBytes]);
            if (bottom == 0 || address < bottom)
                return false;
            Arch.X64.PerCpu* cpu = Arch.X64.PerCpu.This;
            bool mayAllocate = cpu->SpinLockDepth == 0;
            ulong frame = mayAllocate ? PhysicalMemory.TryAllocateFrame() : 0;
            if (frame != 0)
                PhysicalMemory.Zero(PhysicalMemory.ToVirtual(frame), PageTables.Size4K);
            else if (cpu->FrameReserveCount > 0)
                frame = cpu->FrameReserve[--cpu->FrameReserveCount];
            else
                return false;
            if (s_tables.TryMap4KInPreparedTable(PhysicalMemory.AlignDown(address, PageTables.Size4K), frame, PageFlags.Writable))
                System.Threading.Interlocked.Increment(ref s_stackPagesCommitted);
            else
                PhysicalMemory.FreeFrame(frame);        // mapped meanwhile (another reader of this stack)
            if (mayAllocate)
                RefillFrameReserve(cpu);
            return true;
        }

        /// <summary>Tops up <paramref name="cpu"/>'s (the calling CPU's) frames for faults under a spinlock. Interrupts off.</summary>
        public static void RefillFrameReserve(Arch.X64.PerCpu* cpu)
        {
            while (cpu->FrameReserveCount < FrameReserveSize)
            {
                ulong frame = PhysicalMemory.TryAllocateFrame();
                if (frame == 0)
                    return;
                PhysicalMemory.Zero(PhysicalMemory.ToVirtual(frame), PageTables.Size4K);
                cpu->FrameReserve[cpu->FrameReserveCount++] = frame;
            }
        }

        /// <summary>Decommits the pages free stack slots keep for their next thread (memory pressure, measurements).</summary>
        public static void TrimStackPool()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            for (int i = 0; i < s_freeStackSlotCount; i++)
            {
                ulong top = StackRegionBase + (ulong)(s_freeStackSlots[i] + 1) * StackSlotBytes;
                int pages = Decommit(top - PooledStackCommitBytes, top);
                s_stackPagesCommitted -= (ulong)pages;
            }
            guard.Exit();
        }

        /// <summary>Whether <paramref name="address"/> is below a live stack in its slot: the stack overflowed.</summary>
        public static bool IsStackGuard(ulong address)
        {
            if (address < StackRegionBase || address >= StackRegionBase + (ulong)StackSlots * StackSlotBytes)
                return false;
            ulong bottom = System.Threading.Volatile.Read(ref s_stackBottoms[(address - StackRegionBase) / StackSlotBytes]);
            return bottom != 0 && address < bottom;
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

        /// <summary>
        /// Gives a stack from <see cref="AllocateStack"/> back: its slot is reused, keeping its top pages for the next thread
        /// while few slots are pooled, and the rest is decommitted.
        /// </summary>
        public static void FreeStack(ulong bottom, ulong top)
        {
            int slot = (int)((top - 1 - StackRegionBase) / StackSlotBytes);
            System.Threading.Volatile.Write(ref s_stackBottoms[slot], 0);
            bool keep = System.Threading.Volatile.Read(ref s_freeStackSlotCount) < PooledStacksKeepingPages;
            ulong end = keep ? top - PooledStackCommitBytes : top;
            int pages = Decommit(bottom, end);
            System.Threading.Interlocked.Add(ref s_stackPagesCommitted, (ulong)(long)-pages);
            InterruptGuard guard = InterruptGuard.Enter();
            s_freeStackSlots[s_freeStackSlotCount++] = slot;
            guard.Exit();
        }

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

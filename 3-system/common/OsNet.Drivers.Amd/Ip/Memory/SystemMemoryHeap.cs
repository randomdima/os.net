using System;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>Where the pinned block's physical pages come from, and where a block goes that a device may still reach.</summary>
    public interface ISystemMemorySource
    {
        /// <summary>The physical runs behind [<paramref name="address"/>, + <paramref name="bytes"/>) of pinned memory (<see cref="Hardware.PhysicalRuns.Of"/>); null if refused.</summary>
        unsafe PhysicalRun[] PhysicalRuns(byte* address, ulong bytes);

        /// <summary>Holds <paramref name="block"/> for the rest of the boot: a device may still reach it, so the GC must never reuse it.</summary>
        void KeepForever(byte[] block);
    }

    /// <summary>
    /// The GPU's system memory (GPU-Device-Plan.md §3.5's host-visible heap, OS-Plan.md D72): one pinned GC array the driver
    /// owns, its pages written into VMID 0's <see cref="Gart"/> once, then sub-allocated as managed memory. An allocation
    /// asks neither the nucleus nor the GART for anything; its <see cref="GpuMemory.Memory"/> is a slice of the array.
    /// Entries are system and snooped, uncached in the GPU (amdgpu's <c>gart_pte_flags</c> with
    /// <c>amdgpu_ttm_tt_pte_flags()</c> for cached pages); the CPU's side is ordinary write-back memory.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this is safe:</b> the GC heap is every frame left after boot, mapped once and never unmapped
    /// (OS-Plan.md D37; <c>KernelAddressSpace.Decommit</c> refuses it), and a pinned object never moves, so the array's
    /// frames are fixed for as long as it lives. It lives as long as this heap holds it.</para>
    /// <para><b>Lifetime, in this order only</b> (<see cref="AmdGpu"/> is the one owner and follows it):</para>
    /// <list type="number">
    /// <item><see cref="Create"/>: the array is taken and its frames found; its last page becomes the dummy page faulting
    /// accesses land in (<see cref="DummyPhysical"/>), which the hubs' registers name.</item>
    /// <item><see cref="Map"/>, once, after the GART is on: every page written into the GART (twice, with the 32-bit window), one TLB flush.</item>
    /// <item>Allocations come and go; a freed range is zeroed before it is handed out again.</item>
    /// <item>The GPU stops using the block: the IH off, the engines halted, their allocations freed.</item>
    /// <item><see cref="Unmap"/>, while the hub is still on, so its flush lands: the entries point at the dummy page again.</item>
    /// <item>The registers that name the dummy page are put back.</item>
    /// <item><see cref="Release"/>: the array goes back to the GC, unless a step before did not finish, an allocation is
    /// still live (an engine did not halt), or the registers were not put back; then the block is
    /// <see cref="ISystemMemorySource.KeepForever"/>'s, since memory a device may still reach is never reused.</item>
    /// </list>
    /// </remarks>
    public sealed unsafe class SystemMemoryHeap
    {
        public const PteFlags Flags = PteFlags.Valid | PteFlags.System | PteFlags.Snooped | PteFlags.Readable | PteFlags.Writeable | PteFlags.Executable;

        /// <summary>
        /// 512 MiB, the GART's size (amdgpu's on this part): the block fills VMID 0's translated range, which nothing else
        /// uses, and is 2% of the device's 23 GiB (3.6% of its GC heap). Smaller blocks are a setting, for the dry run and the tests.
        /// </summary>
        public const ulong DefaultBytes = 512UL << 20;

        private const ulong Page = PageTableEntry.PageSize;

        private readonly Lock _lock = new Lock();
        private readonly ISystemMemorySource _source;
        private readonly RangeAllocator _ranges;
        private readonly PhysicalRun[] _runs;
        private readonly ulong[] _runOffsets;
        private readonly int _start;
        private readonly byte* _cpu;
        private byte[] _block;
        private Gart _gart;
        private ulong _gpuBase, _window;
        private bool _mapped;
        private int _live;

        private SystemMemoryHeap(ISystemMemorySource source, byte[] block, int start, ulong size, PhysicalRun[] runs, GpuMemoryAccounts accounts)
        {
            _source = source;
            Accounts = accounts ?? new GpuMemoryAccounts();
            _block = block;
            _start = start;
            _cpu = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref block[start]);
            Size = size;
            _runs = runs;
            _runOffsets = new ulong[runs.Length];
            for (int i = 1; i < runs.Length; i++)
                _runOffsets[i] = _runOffsets[i - 1] + runs[i - 1].Length;
            _ranges = new RangeAllocator(size, Page);
            _ranges.Reserve(size - Page, Page);
            DummyPhysical = PhysicalAt(size - Page);
        }

        /// <summary>
        /// Takes a pinned, zeroed array of <paramref name="bytes"/> (whole pages, at most 2 GiB) and finds its frames: the
        /// one call to the nucleus the heap makes.
        /// </summary>
        /// <param name="accounts">Whom allocations are charged to, shared with the carve-out; a set of its own when null.</param>
        /// <exception cref="OutOfMemoryException">The GC heap has no room for it.</exception>
        /// <exception cref="InvalidOperationException">The nucleus refused to name its frames.</exception>
        public static SystemMemoryHeap Create(ulong bytes, ISystemMemorySource source, GpuMemoryAccounts accounts = null)
        {
            if (bytes < 2 * Page || bytes % Page != 0 || bytes > int.MaxValue - Page)
                throw new ArgumentOutOfRangeException(nameof(bytes), "whole pages, at least two, under 2 GiB");
            long started = Stopwatch.GetTimestamp();
            byte[] block = GC.AllocateArray<byte>((int)(bytes + Page - 1), pinned: true);
            byte* first = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref block[0]);
            int start = (int)((Page - (ulong)first % Page) % Page);
            PhysicalRun[] runs = source.PhysicalRuns(first + start, bytes);
            if (runs == null)
                throw new InvalidOperationException($"the nucleus named no frames for the {bytes >> 20} MiB pinned block");
            return new SystemMemoryHeap(source, block, start, bytes, runs, accounts) { CreateMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds };
        }

        public ulong Size { get; }

        public GpuMemoryAccounts Accounts { get; }

        /// <summary>The block's physically contiguous runs: 2 MiB or more each where the GC heap is mapped in large pages.</summary>
        public int Runs => _runs.Length;

        /// <summary>The dummy page's frame: the block's last page, never handed out (amdgpu's <c>dummy_page_addr</c>).</summary>
        public ulong DummyPhysical { get; }

        /// <summary>The block's first byte in VMID 0, once mapped.</summary>
        public ulong GpuBase => _gpuBase;

        public Gart Gart => _gart;

        public bool IsMapped => _mapped;

        /// <summary>The block was handed to <see cref="ISystemMemorySource.KeepForever"/>: a device may still reach it.</summary>
        public bool Kept { get; private set; }

        public double CreateMilliseconds { get; private init; }
        public double MapMilliseconds { get; private set; }

        /// <summary>Allocations not yet disposed.</summary>
        public int Live => Volatile.Read(ref _live);

        public ulong FreeBytes
        {
            get
            {
                lock (_lock)
                    return _ranges.FreeBytes;
            }
        }

        /// <summary>
        /// The high half of a 32-bit pointer (RADV's <c>address32_hi</c>, GPU-Pipeline-Format.md §6): a shader forms
        /// <c>0xFFFF8000_xxxxxxxx</c> from a 32-bit user SGPR, the first 4 GiB of the 48-bit address space's high half.
        /// </summary>
        public const uint Address32High = 0xFFFF8000;

        /// <summary>
        /// Writes every page into <paramref name="gart"/>, with one flush; once, after the hub's GART is on. With
        /// <paramref name="window"/> (a GPU address in the GART's range: the 32-bit window's start), the block is mapped
        /// twice, at the GART's start for the engines and again at <paramref name="window"/>, so every allocation also has
        /// a <see cref="GpuMemory.WindowAddress"/> that a 32-bit pointer reaches (Tech-Debt S113). Without it, once, where
        /// the GART chooses.
        /// </summary>
        /// <exception cref="OutOfMemoryException">The GART has no room for the block.</exception>
        public void Map(Gart gart, ulong window = 0)
        {
            lock (_lock)
            {
                if (_gart != null || _block == null)
                    throw new InvalidOperationException("the block is mapped once");
                long started = Stopwatch.GetTimestamp();
                if (window == 0)
                    _gpuBase = gart.Map(_runs, Flags, MemoryType.Uncached, alignment: 2UL << 20);
                else
                {
                    gart.MapAt(gart.Start, _runs, Flags, MemoryType.Uncached);
                    gart.MapAt(window, _runs, Flags, MemoryType.Uncached);
                    gart.FlushTlb();
                    _gpuBase = gart.Start;
                    _window = window;
                }
                _gart = gart;
                _mapped = true;
                MapMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }

        /// <summary>The block's first byte in the 32-bit window as a shader addresses it (sign-extended), or 0 without the window.</summary>
        public ulong WindowBase => _window == 0 ? 0 : Canonical(_window);

        /// <summary>A 48-bit GPU address as shaders and descriptors write it: bits 63-48 copy bit 47.</summary>
        public static ulong Canonical(ulong address) => (address & (1UL << 47)) != 0 ? address | 0xFFFF_0000_0000_0000 : address;

        /// <summary><paramref name="bytes"/> at a GPU address aligned to <paramref name="alignment"/> (a power of two, at most 2 MiB), zeroed.</summary>
        /// <param name="alignment">The GPU address's (amdgpu's <c>amdgpu_bo_create_kernel()</c> alignment).</param>
        /// <param name="account">Whom the block is charged to; the driver when null.</param>
        /// <exception cref="OutOfMemoryException">No free range of the block holds them.</exception>
        public GpuMemory Allocate(ulong bytes, string owner, ulong alignment = Page, GpuMemoryAccount account = null)
        {
            if (bytes == 0 || bytes > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            if (alignment > 2UL << 20)
                throw new ArgumentOutOfRangeException(nameof(alignment), "the block's GPU address is 2 MiB-aligned");
            ulong offset, length = (bytes + Page - 1) & ~(Page - 1);
            lock (_lock)
            {
                if (!_mapped || _block == null)
                    throw new InvalidOperationException("system memory is not mapped into the GART");
                offset = _ranges.Allocate(length, Math.Max(alignment, Page), fromTop: false);
                if (offset == RangeAllocator.None)
                    throw new OutOfMemoryException($"no {bytes >> 10} KiB free in the {Size >> 20} MiB system-memory block for {owner}");
                _live++;
            }
            return new GpuMemory(GpuMemoryKind.System, _gpuBase + offset, PhysicalAt(offset), length, _cpu + offset, MemoryCaching.WriteBack,
                owner, Free, new Memory<byte>(_block, _start + (int)offset, (int)length), _window == 0 ? 0 : Canonical(_window + offset), account ?? Accounts.Driver);
        }

        /// <summary>
        /// Takes the block away from the GPU: every entry back to the dummy page, one flush. Only once nothing on the GPU
        /// uses it, and while the hub is on. Skipped while an allocation is live: an engine that did not halt keeps its
        /// translation, and <see cref="Release"/> then keeps the block.
        /// </summary>
        /// <returns>Whether the block is unmapped.</returns>
        public bool Unmap()
        {
            lock (_lock)
            {
                if (_mapped && _live == 0)
                {
                    _gart.Unmap(_gpuBase, Size, flush: _window == 0);
                    if (_window != 0)
                    {
                        _gart.Unmap(_window, Size, flush: false);
                        _gart.FlushTlb();
                    }
                    _mapped = false;
                }
                return !_mapped;
            }
        }

        /// <summary>
        /// Drops the array, the last step (see the remarks): back to the GC if <paramref name="registersPutBack"/>, the block
        /// unmapped and nothing live; otherwise to <see cref="ISystemMemorySource.KeepForever"/>.
        /// </summary>
        /// <returns>Whether the array went back to the GC.</returns>
        public bool Release(bool registersPutBack)
        {
            byte[] block;
            lock (_lock)
            {
                block = _block;
                _block = null;
                if (block == null)
                    return !Kept;
                Kept = !registersPutBack || _mapped || _live != 0;
            }
            if (Kept)
                _source.KeepForever(block);
            return !Kept;
        }

        /// <summary>The frame behind <paramref name="offset"/>.</summary>
        public ulong PhysicalAt(ulong offset)
        {
            int run = Array.BinarySearch(_runOffsets, offset);
            if (run < 0)
                run = ~run - 1;
            return _runs[run].Physical + (offset - _runOffsets[run]);
        }

        /// <remarks>
        /// The allocation's <see cref="GpuMemory.Memory"/> references the array, so it is alive here even after
        /// <see cref="Release"/>; a block already released is not zeroed for reuse, since there is none.
        /// </remarks>
        private void Free(GpuMemory memory)
        {
            ulong offset = memory.GpuAddress - _gpuBase;
            lock (_lock)
            {
                _live--;
                if (_block == null)
                    return;
                new Span<byte>(_cpu + offset, (int)memory.Length).Clear();
                _ranges.Free(offset, memory.Length);
            }
        }
    }
}

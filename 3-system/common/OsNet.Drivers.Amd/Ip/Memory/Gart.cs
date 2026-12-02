using System;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>
    /// VMID 0's page table: one flat level (<c>PAGE_TABLE_DEPTH</c> 0) of 8-byte entries in the carve-out, covering
    /// [<see cref="Start"/>, <see cref="End"/>] in 4 KiB pages, as amdgpu's GART (<c>gmc_v11_0_gart_init()</c>,
    /// <c>amdgpu_gart.c</c>). The carve-out itself needs no entries: the system aperture covers it untranslated.
    /// </summary>
    /// <remarks>
    /// An entry not in use points at <see cref="InvalidPage"/> with no flags, as <c>amdgpu_gart_unbind()</c> leaves it, so
    /// a stray access faults into the dummy page instead of reaching memory that was reused. Every change ends with the
    /// entries' writes drained from the CPU's write-combining buffers and VMID 0's TLBs flushed, before the caller hands
    /// the address to anything on the GPU or frees the memory behind it (GPU-Device-Plan.md §4.4).
    /// </remarks>
    public sealed unsafe class Gart
    {
        private readonly Lock _lock = new Lock();
        private readonly GpuMemory _table;
        private readonly RangeAllocator _ranges;
        private readonly Action _flushTlb;

        /// <param name="table">Carve-out memory for <paramref name="size"/> / 4 KiB entries.</param>
        /// <param name="start">The first GPU address it translates, 4 GiB-aligned as amdgpu places it.</param>
        /// <param name="invalidPage">The physical page unused entries point at (amdgpu's <c>dummy_page_addr</c>).</param>
        /// <param name="flushTlb">Invalidates VMID 0's translations in the hub (<c>gmc_v11_0_flush_gpu_tlb()</c>).</param>
        public Gart(GpuMemory table, ulong start, ulong size, ulong invalidPage, Action flushTlb)
        {
            if (size == 0 || size % PageTableEntry.PageSize != 0 || start % PageTableEntry.PageSize != 0)
                throw new ArgumentException("the GART covers whole pages", nameof(size));
            if (table.Length < size / PageTableEntry.PageSize * 8)
                throw new ArgumentException("the table is too small for the range", nameof(table));
            _table = table;
            Start = start;
            Size = size;
            InvalidPage = invalidPage;
            _flushTlb = flushTlb;
            _ranges = new RangeAllocator(size, PageTableEntry.PageSize);
        }

        public ulong Start { get; }
        public ulong Size { get; }
        public ulong End => Start + Size - 1;
        public ulong InvalidPage { get; }

        /// <summary>The table's physical address: what <c>PAGE_TABLE_BASE_ADDR</c> takes, with <see cref="PteFlags.Valid"/> (<c>amdgpu_gmc_pd_addr()</c>).</summary>
        public ulong TablePhysical => _table.Physical;

        public ulong MappedBytes
        {
            get
            {
                lock (_lock)
                    return Size - _ranges.FreeBytes;
            }
        }

        /// <summary>Points every entry at the invalid page; before the hub uses the table, so no flush.</summary>
        public void Clear()
        {
            lock (_lock)
            {
                ulong invalid = PageTableEntry.Encode(InvalidPage, PteFlags.None, MemoryType.NonCoherent);
                ulong* entries = (ulong*)_table.At(0, Size / PageTableEntry.PageSize * 8);
                for (ulong i = 0; i < Size / PageTableEntry.PageSize; i++)
                    Volatile.Write(ref entries[i], invalid);
                Interlocked.MemoryBarrier();
            }
        }

        /// <summary>Maps <paramref name="bytes"/> of contiguous memory at <paramref name="physical"/> and returns their GPU address, aligned to <paramref name="alignment"/>.</summary>
        /// <exception cref="OutOfMemoryException">No free range of the GART holds them.</exception>
        public ulong Map(ulong physical, ulong bytes, PteFlags flags, MemoryType type, ulong alignment = PageTableEntry.PageSize)
        {
            if (physical % PageTableEntry.PageSize != 0)
                throw new ArgumentException("only whole pages are mapped", nameof(physical));
            ulong pages = (bytes + PageTableEntry.PageSize - 1) / PageTableEntry.PageSize;
            lock (_lock)
            {
                ulong offset = _ranges.Allocate(pages * PageTableEntry.PageSize, Math.Max(alignment, PageTableEntry.PageSize), fromTop: false);
                if (offset == RangeAllocator.None)
                    throw new OutOfMemoryException($"no {bytes >> 10} KiB free in the {Size >> 20} MiB GART");
                ulong* entries = (ulong*)_table.At(offset / PageTableEntry.PageSize * 8, pages * 8);
                for (ulong i = 0; i < pages; i++)
                    Volatile.Write(ref entries[i], PageTableEntry.Encode(physical + i * PageTableEntry.PageSize, flags, type));
                Interlocked.MemoryBarrier();
                _flushTlb();
                return Start + offset;
            }
        }

        /// <summary>Takes a range <see cref="Map"/> gave out away from the GPU; when it returns, nothing on the GPU reaches the memory through it.</summary>
        public void Unmap(ulong gpuAddress, ulong bytes)
        {
            ulong pages = (bytes + PageTableEntry.PageSize - 1) / PageTableEntry.PageSize;
            ulong offset = gpuAddress - Start;
            lock (_lock)
            {
                ulong invalid = PageTableEntry.Encode(InvalidPage, PteFlags.None, MemoryType.NonCoherent);
                ulong* entries = (ulong*)_table.At(offset / PageTableEntry.PageSize * 8, pages * 8);
                for (ulong i = 0; i < pages; i++)
                    Volatile.Write(ref entries[i], invalid);
                Interlocked.MemoryBarrier();
                _flushTlb();
                _ranges.Free(offset, pages * PageTableEntry.PageSize);
            }
        }

        /// <summary>The entry translating <paramref name="gpuAddress"/>.</summary>
        public ulong Entry(ulong gpuAddress)
        {
            if (gpuAddress < Start || gpuAddress > End)
                throw new ArgumentOutOfRangeException(nameof(gpuAddress));
            return Volatile.Read(ref *(ulong*)_table.At((gpuAddress - Start) / PageTableEntry.PageSize * 8, 8));
        }
    }

    /// <summary>
    /// System memory for the GPU (GPU-Device-Plan.md §3.5's host-visible heap): contiguous DMA memory the CPU maps
    /// write-back, mapped into the <see cref="Gart"/> system and snooped, uncached in the GPU (amdgpu's GART entries:
    /// <c>gmc_v11_0_gart_init()</c>'s <c>gart_pte_flags</c> with <c>amdgpu_ttm_tt_pte_flags()</c> for cached pages).
    /// </summary>
    public sealed class SystemMemoryHeap(Gart gart, IDmaAllocator dma)
    {
        public const PteFlags Flags = PteFlags.Valid | PteFlags.System | PteFlags.Snooped | PteFlags.Readable | PteFlags.Writeable | PteFlags.Executable;

        public Gart Gart => gart;

        /// <exception cref="OutOfMemoryException">No DMA memory, or no room in the GART.</exception>
        /// <param name="alignment">The GPU address's, a power of two (amdgpu's <c>amdgpu_bo_create_kernel()</c> alignment).</param>
        public unsafe GpuMemory Allocate(ulong bytes, string owner, ulong alignment = PageTableEntry.PageSize)
        {
            if (bytes == 0 || bytes > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            DmaPages pages = dma.Allocate((int)((bytes + PageTableEntry.PageSize - 1) & ~(PageTableEntry.PageSize - 1)));
            ulong gpu;
            try
            {
                gpu = gart.Map(pages.Physical, (ulong)pages.Length, Flags, MemoryType.Uncached, alignment);
            }
            catch
            {
                pages.Dispose();
                throw;
            }
            return new GpuMemory(GpuMemoryKind.System, gpu, pages.Physical, (ulong)pages.Length, pages.Pointer, MemoryCaching.WriteBack, owner,
                memory =>
                {
                    gart.Unmap(memory.GpuAddress, memory.Length);
                    pages.Dispose();
                });
        }
    }
}

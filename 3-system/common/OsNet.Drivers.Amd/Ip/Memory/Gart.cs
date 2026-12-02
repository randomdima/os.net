using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>
    /// VMID 0's page table: one flat level (<c>PAGE_TABLE_DEPTH</c> 0) of 8-byte entries in the carve-out, covering
    /// [<see cref="Start"/>, <see cref="End"/>] in 4 KiB pages, as amdgpu's GART (<c>gmc_v11_0_gart_init()</c>,
    /// <c>amdgpu_gart.c</c>). The carve-out itself needs no entries: the system aperture covers it untranslated. Since
    /// GPU-Device-Plan.md R9 the range also covers the first part of RADV's 32-bit window, right above it (Tech-Debt S113,
    /// <see cref="AmdGpu.Address32Window"/>).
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
            => Map([new PhysicalRun(physical, (bytes + PageTableEntry.PageSize - 1) & ~(PageTableEntry.PageSize - 1))], flags, type, alignment);

        /// <summary>
        /// Maps <paramref name="runs"/>, whole pages each, one after another at one GPU address, aligned to
        /// <paramref name="alignment"/>, and returns it: memory contiguous for the GPU that is not physically. One flush.
        /// </summary>
        /// <exception cref="OutOfMemoryException">No free range of the GART holds them.</exception>
        public ulong Map(IReadOnlyList<PhysicalRun> runs, PteFlags flags, MemoryType type, ulong alignment = PageTableEntry.PageSize)
        {
            ulong bytes = 0;
            foreach (PhysicalRun run in runs)
            {
                if (run.Physical % PageTableEntry.PageSize != 0 || run.Length % PageTableEntry.PageSize != 0 || run.Length == 0)
                    throw new ArgumentException("only whole pages are mapped", nameof(runs));
                bytes += run.Length;
            }
            lock (_lock)
            {
                ulong offset = _ranges.Allocate(bytes, Math.Max(alignment, PageTableEntry.PageSize), fromTop: false);
                if (offset == RangeAllocator.None)
                    throw new OutOfMemoryException($"no {bytes >> 10} KiB free in the {Size >> 20} MiB GART");
                ulong* entries = (ulong*)_table.At(offset / PageTableEntry.PageSize * 8, bytes / PageTableEntry.PageSize * 8);
                foreach (PhysicalRun run in runs)
                {
                    for (ulong page = 0; page < run.Length; page += PageTableEntry.PageSize)
                        Volatile.Write(ref *entries++, PageTableEntry.Encode(run.Physical + page, flags, type));
                }
                Interlocked.MemoryBarrier();
                _flushTlb();
                return Start + offset;
            }
        }

        /// <summary>
        /// Maps <paramref name="runs"/> at exactly <paramref name="gpuAddress"/>, which must be free, without a flush:
        /// several ranges written, then one <see cref="FlushTlb"/> before the GPU is given any of them.
        /// </summary>
        /// <exception cref="InvalidOperationException">The range is outside the GART.</exception>
        /// <exception cref="ArgumentException">The range is not free.</exception>
        public void MapAt(ulong gpuAddress, IReadOnlyList<PhysicalRun> runs, PteFlags flags, MemoryType type)
        {
            ulong bytes = 0;
            foreach (PhysicalRun run in runs)
            {
                if (run.Physical % PageTableEntry.PageSize != 0 || run.Length % PageTableEntry.PageSize != 0 || run.Length == 0)
                    throw new ArgumentException("only whole pages are mapped", nameof(runs));
                bytes += run.Length;
            }
            if (gpuAddress < Start || gpuAddress % PageTableEntry.PageSize != 0 || bytes > Size - (gpuAddress - Start))
                throw new InvalidOperationException($"0x{gpuAddress:x}+{bytes >> 10} KiB is not inside the GART (0x{Start:x}-0x{End:x})");
            ulong offset = gpuAddress - Start;
            lock (_lock)
            {
                _ranges.Reserve(offset, bytes);
                ulong* entries = (ulong*)_table.At(offset / PageTableEntry.PageSize * 8, bytes / PageTableEntry.PageSize * 8);
                foreach (PhysicalRun run in runs)
                {
                    for (ulong page = 0; page < run.Length; page += PageTableEntry.PageSize)
                        Volatile.Write(ref *entries++, PageTableEntry.Encode(run.Physical + page, flags, type));
                }
                Interlocked.MemoryBarrier();
            }
        }

        /// <summary>Invalidates VMID 0's translations, after entries were written without a flush.</summary>
        public void FlushTlb()
        {
            lock (_lock)
                _flushTlb();
        }

        /// <summary>Takes a range <see cref="Map"/> gave out away from the GPU; when it returns, nothing on the GPU reaches the memory through it.</summary>
        public void Unmap(ulong gpuAddress, ulong bytes) => Unmap(gpuAddress, bytes, flush: true);

        /// <summary>
        /// <see cref="Unmap(ulong, ulong)"/>, or without its flush (<paramref name="flush"/> false) when several ranges go:
        /// the caller then calls <see cref="FlushTlb"/> before the memory is reused.
        /// </summary>
        public void Unmap(ulong gpuAddress, ulong bytes, bool flush)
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
                if (flush)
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
}

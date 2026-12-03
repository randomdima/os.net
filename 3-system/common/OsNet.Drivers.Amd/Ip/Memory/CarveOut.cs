using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>
    /// The carve-out (on an APU the GPU's "VRAM": DRAM the firmware set aside), as an allocator: the GPU reaches offset
    /// <c>o</c> at <see cref="GpuBase"/> + <c>o</c> through MMHUB's system aperture, the CPU at <see cref="PhysicalBase"/>
    /// + <c>o</c>, mapped write-combining (GPU-Device-Bringup.md steps 10-11).
    /// </summary>
    /// <remarks>
    /// What the firmware uses is reserved before anything is handed out (<see cref="Reserve"/>): its framebuffer at offset 0,
    /// which the display scans out, and the region at the top that holds the discovery table. Allocations are taken from
    /// the top down, which keeps them clear of whatever a display spike places just above the framebuffer.
    /// </remarks>
    public sealed unsafe class CarveOut
    {
        private readonly Lock _lock = new Lock();
        private readonly DeviceMemory _cpu;
        private readonly RangeAllocator _ranges;
        private readonly List<(ulong Offset, ulong Length, string Why)> _reserved = [];

        /// <param name="cpu">The whole carve-out, mapped by the CPU from its first byte.</param>
        /// <param name="accounts">Whom allocations are charged to, shared with the system-memory heap; a set of its own when null.</param>
        public CarveOut(DeviceMemory cpu, ulong gpuBase, ulong physicalBase, GpuMemoryAccounts accounts = null)
        {
            _cpu = cpu;
            GpuBase = gpuBase;
            PhysicalBase = physicalBase;
            Accounts = accounts ?? new GpuMemoryAccounts();
            _ranges = new RangeAllocator(cpu.Length, PageTableEntry.PageSize);
        }

        public GpuMemoryAccounts Accounts { get; }

        /// <summary>Offset 0's address in the GPU's address space (<c>MMMC_VM_FB_LOCATION_BASE</c>).</summary>
        public ulong GpuBase { get; }

        /// <summary>Offset 0's physical address (<c>MMMC_VM_FB_OFFSET</c>).</summary>
        public ulong PhysicalBase { get; }

        public ulong Size => _cpu.Length;

        public ulong FreeBytes
        {
            get
            {
                lock (_lock)
                    return _ranges.FreeBytes;
            }
        }

        public IReadOnlyList<(ulong Offset, ulong Length, string Why)> Reserved
        {
            get
            {
                lock (_lock)
                    return _reserved.ToArray();
            }
        }

        /// <summary>Takes a range the firmware (or anything outside this allocator) uses out of the free space.</summary>
        public void Reserve(ulong offset, ulong length, string why)
        {
            lock (_lock)
            {
                _ranges.Reserve(offset, length);
                _reserved.Add((offset, length, why));
            }
        }

        /// <summary><paramref name="bytes"/> at an offset aligned to <paramref name="alignment"/> (a power of two, at least a page).</summary>
        /// <param name="account">Whom the block is charged to; the driver when null.</param>
        /// <exception cref="OutOfMemoryException">No free range holds them.</exception>
        public GpuMemory Allocate(ulong bytes, ulong alignment, string owner, GpuMemoryAccount account = null)
        {
            ulong offset;
            lock (_lock)
                offset = _ranges.Allocate(bytes, Math.Max(alignment, PageTableEntry.PageSize), fromTop: true);
            if (offset == RangeAllocator.None)
                throw new OutOfMemoryException($"no {bytes >> 10} KiB free in the carve-out for {owner}");
            ulong length = (bytes + PageTableEntry.PageSize - 1) & ~(PageTableEntry.PageSize - 1);
            return new GpuMemory(GpuMemoryKind.CarveOut, GpuBase + offset, PhysicalBase + offset, length, _cpu.At(offset, length),
                MemoryCaching.WriteCombining, owner, Release, account: account ?? Accounts.Driver);
        }

        /// <summary>The CPU's view of a carve-out offset that this allocator does not hand out (a reserved range).</summary>
        public byte* At(ulong offset, ulong bytes) => _cpu.At(offset, bytes);

        private void Release(GpuMemory memory)
        {
            lock (_lock)
                _ranges.Free(memory.GpuAddress - GpuBase, memory.Length);
        }
    }
}

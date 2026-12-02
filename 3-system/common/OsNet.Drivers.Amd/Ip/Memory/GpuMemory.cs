using System;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>Where a <see cref="GpuMemory"/> lives (GPU-Device-Plan.md §3.5).</summary>
    public enum GpuMemoryKind
    {
        /// <summary>The carve-out: reached by the GPU through MMHUB's system aperture, untranslated and unsnooped; mapped write-combining by the CPU.</summary>
        CarveOut,
        /// <summary>System memory the CPU maps write-back, reached by the GPU through VMID 0's GART, snooped.</summary>
        System,
    }

    /// <summary>
    /// A block of GPU-visible memory, owned until disposed: its address in VMID 0 and the CPU's view of it, never on the GC
    /// heap (GPU-Plan.md §4.5a). Disposing unmaps it from the GPU before the memory is reused (§4.4).
    /// </summary>
    public sealed unsafe class GpuMemory : IDisposable
    {
        private readonly Action<GpuMemory> _release;
        private readonly byte* _cpu;
        private int _released;

        internal GpuMemory(GpuMemoryKind kind, ulong gpuAddress, ulong physical, ulong length, byte* cpu, MemoryCaching cpuCaching,
            string owner, Action<GpuMemory> release)
        {
            Kind = kind;
            GpuAddress = gpuAddress;
            Physical = physical;
            Length = length;
            _cpu = cpu;
            CpuCaching = cpuCaching;
            Owner = owner;
            _release = release;
        }

        public GpuMemoryKind Kind { get; }

        /// <summary>The first byte's address in VMID 0.</summary>
        public ulong GpuAddress { get; }

        /// <summary>The first byte's physical address; the block is contiguous in both address spaces.</summary>
        public ulong Physical { get; }

        public ulong Length { get; }
        public MemoryCaching CpuCaching { get; }

        /// <summary>Who asked for it, for a debugger or a leak's report.</summary>
        public string Owner { get; }

        public bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>The CPU's view of [<paramref name="offset"/>, + <paramref name="bytes"/>).</summary>
        /// <exception cref="ArgumentOutOfRangeException">The range is not inside the block.</exception>
        public byte* At(ulong offset, ulong bytes)
        {
            ObjectDisposedException.ThrowIf(IsReleased, this);
            if (offset > Length || bytes > Length - offset)
                throw new ArgumentOutOfRangeException(nameof(offset), "GPU memory access outside the block");
            return _cpu + offset;
        }

        public Span<byte> Span(ulong offset, int bytes) => new Span<byte>(At(offset, (ulong)bytes), bytes);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                _release(this);
        }
    }

    /// <summary>
    /// Physically contiguous system memory for the GPU, zeroed and mapped write-back: the nucleus's DMA memory
    /// (<see cref="DmaBuffer"/>) on the machine, native memory in the unit tests.
    /// </summary>
    public interface IDmaAllocator
    {
        /// <exception cref="OutOfMemoryException">No contiguous run of that size is free.</exception>
        DmaPages Allocate(int bytes);
    }

    /// <summary>A run of DMA memory from an <see cref="IDmaAllocator"/>: page-aligned in both address spaces.</summary>
    public sealed unsafe class DmaPages(byte* pointer, ulong physical, int length, Action free) : IDisposable
    {
        private Action _free = free;

        public byte* Pointer { get; } = pointer;
        public ulong Physical { get; } = physical;
        public int Length { get; } = length;

        /// <summary>Gives the memory back: only once no device can touch it.</summary>
        public void Dispose() => Interlocked.Exchange(ref _free, null)?.Invoke();
    }

    /// <summary>The nucleus's DMA memory (<c>OsNetCap_DmaAllocate</c>): zeroed, contiguous, write-back, frame-aligned.</summary>
    public sealed unsafe class NucleusDma : IDmaAllocator
    {
        public static readonly NucleusDma Instance = new();

        public DmaPages Allocate(int bytes)
        {
            DmaBuffer buffer = DmaBuffer.Allocate(bytes);
            return new DmaPages(buffer.Pointer, buffer.Physical, buffer.Length, buffer.Dispose);
        }
    }
}

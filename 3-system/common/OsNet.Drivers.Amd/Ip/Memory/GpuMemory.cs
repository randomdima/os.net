using System;
using System.Buffers;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>Where a <see cref="GpuMemory"/> lives (GPU-Device-Plan.md §3.5).</summary>
    public enum GpuMemoryKind
    {
        /// <summary>The carve-out: reached by the GPU through MMHUB's system aperture, untranslated and unsnooped; mapped write-combining by the CPU.</summary>
        CarveOut,
        /// <summary>The driver's pinned block of system memory (<see cref="SystemMemoryHeap"/>), reached by the GPU through VMID 0's GART, snooped; write-back for the CPU.</summary>
        System,
    }

    /// <summary>
    /// A block of GPU-visible memory, owned until disposed: its address in VMID 0 and the CPU's view of it, as managed
    /// memory (<see cref="Memory"/>) and as a pointer (<see cref="At"/>, for an ABI such as <c>vkMapMemory</c>). Both heaps
    /// hand these out alike; disposing gives the range back to its heap, once nothing on the GPU uses it (§4.4).
    /// </summary>
    /// <remarks>
    /// <para>Device memory is pinned and owned by its driver: it never moves and outlives the device's use of it
    /// (GPU-Plan.md §4.5a, OS-Plan.md D72). The carve-out is the firmware's; system memory is a slice of the driver's pinned
    /// GC array, so <see cref="Memory"/> is that array's own memory.</para>
    /// <para>CPU reads of the carve-out are slow: it is mapped write-combining, uncached, so plain loads ran at 126 MiB/s
    /// on the 780M and streaming loads at 7.2 GiB/s, against 12 GiB/s for writes (GPU-Device-Plan.md R5). Write it, or
    /// read it with streaming loads; what the CPU reads back belongs in system memory.</para>
    /// </remarks>
    public sealed unsafe class GpuMemory : IDisposable
    {
        private readonly Action<GpuMemory> _release;
        private readonly byte* _cpu;
        private readonly Memory<byte> _memory;
        private int _released;

        internal GpuMemory(GpuMemoryKind kind, ulong gpuAddress, ulong physical, ulong length, byte* cpu, MemoryCaching cpuCaching,
            string owner, Action<GpuMemory> release, Memory<byte> memory = default, ulong windowAddress = 0, GpuMemoryAccount account = null)
        {
            Kind = kind;
            GpuAddress = gpuAddress;
            WindowAddress = windowAddress;
            Physical = physical;
            Length = length;
            _cpu = cpu;
            CpuCaching = cpuCaching;
            Owner = owner;
            _release = release;
            _memory = memory.IsEmpty && length <= int.MaxValue ? new PointerMemory(cpu, (int)length).Memory : memory;
            Account = account;
            account?.Charge(kind, length);
        }

        public GpuMemoryKind Kind { get; }

        /// <summary>The first byte's address in VMID 0; the block is contiguous there.</summary>
        public ulong GpuAddress { get; }

        /// <summary>
        /// The first byte's second address in VMID 0, inside RADV's 32-bit window, as a shader forms it (sign-extended:
        /// <c>0xFFFF8000_xxxxxxxx</c>), so <see cref="Address32"/> with <see cref="Memory.SystemMemoryHeap.Address32High"/>
        /// reaches it; 0 when the memory is not in the window (the carve-out). Tech-Debt S113, GPU-Pipeline-Format.md §6.
        /// </summary>
        public ulong WindowAddress { get; }

        /// <summary>The low half of <see cref="WindowAddress"/>: what a user SGPR or a descriptor holds for a 32-bit pointer.</summary>
        public uint Address32 => WindowAddress != 0 ? (uint)WindowAddress : throw new InvalidOperationException($"{Owner} is not in the 32-bit window");

        /// <summary>
        /// The first byte's physical address. Carve-out memory is physically contiguous; system memory only page by page
        /// (the GART makes it contiguous for the GPU), so this is its first page's.
        /// </summary>
        public ulong Physical { get; }

        public ulong Length { get; }
        public MemoryCaching CpuCaching { get; }

        /// <summary>Who asked for it, for a debugger or a leak's report.</summary>
        public string Owner { get; }

        /// <summary>Whom it is charged to until disposed (GPU-Device-Plan.md R13b); null for none.</summary>
        public GpuMemoryAccount Account { get; }

        public bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>The CPU's view, as managed memory: valid until disposed.</summary>
        public Memory<byte> Memory
        {
            get
            {
                ObjectDisposedException.ThrowIf(IsReleased, this);
                return _memory;
            }
        }

        /// <summary>The CPU's view of [<paramref name="offset"/>, + <paramref name="bytes"/>), as a pointer: stable, since the memory never moves.</summary>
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
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            Account?.Credit(Kind, Length);
            _release(this);
        }

        /// <summary>Memory that never moves, by its pointer: the carve-out's mapping.</summary>
        private sealed class PointerMemory(byte* pointer, int length) : MemoryManager<byte>
        {
            public override Span<byte> GetSpan() => new Span<byte>(pointer, length);

            public override MemoryHandle Pin(int elementIndex = 0) => new MemoryHandle(pointer + elementIndex);

            public override void Unpin()
            {
            }

            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}

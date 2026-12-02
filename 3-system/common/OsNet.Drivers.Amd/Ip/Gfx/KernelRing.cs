using System;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Memory;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// A kernel queue's ring as amdgpu writes one (<c>amdgpu_ring.c</c>): packets written at a 64-bit write pointer in
    /// dwords, masked into a power-of-two ring; the engine's read pointer written back to memory; a commit pads to the
    /// engine's fetch size with its NOP and hands the engine the new write pointer. One writer at a time
    /// (<see cref="Take"/> to <see cref="Release"/>).
    /// </summary>
    /// <remarks>
    /// Ring, pointers and fence live in the driver's pinned system memory, as amdgpu allocates rings and their writeback
    /// slots in GTT (<c>amdgpu_ring_init()</c>, <c>amdgpu_wb_get()</c>). Nothing is allocated per submission
    /// (GPU-Plan.md §4.5a): packets go straight into the ring.
    /// </remarks>
    public abstract unsafe class KernelRing : IDisposable
    {
        /// <summary>How long a writer waits for the engine to free room before it gives up.</summary>
        public static readonly TimeSpan RoomTimeout = TimeSpan.FromSeconds(2);

        private readonly Lock _writer = new Lock();
        private readonly uint _alignMask;
        private readonly uint _ringMask;
        private uint* _dwords;
        private ulong _wptr;

        /// <param name="ring">The ring, a power of two bytes.</param>
        /// <param name="pointers">A page for the read pointer, the polled write pointer and the fence.</param>
        /// <param name="alignMask">The ring's <c>align_mask</c>: a commit leaves the write pointer a multiple of it plus one.</param>
        protected KernelRing(GpuMemory ring, GpuMemory pointers, uint alignMask)
        {
            if (!System.Numerics.BitOperations.IsPow2(ring.Length))
                throw new ArgumentException("a ring is a power of two bytes", nameof(ring));
            Ring = ring;
            Pointers = pointers;
            _alignMask = alignMask;
            _ringMask = (uint)(ring.Length / 4) - 1;
            _dwords = (uint*)ring.At(0, ring.Length);
            Timeline = new FenceTimeline((uint*)pointers.At(FenceOffset, 4), pointers.GpuAddress + FenceOffset);
        }

        /// <summary>Byte offsets in <see cref="Pointers"/>: the read pointer (64-bit), the polled write pointer (64-bit), the fence, a scratch dword for the ring test.</summary>
        protected const ulong ReadPointerOffset = 0, WritePointerOffset = 8, FenceOffset = 16, ScratchOffset = 20;

        public GpuMemory Ring { get; }
        public GpuMemory Pointers { get; }
        public FenceTimeline Timeline { get; }
        public ulong ReadPointerGpu => Pointers.GpuAddress + ReadPointerOffset;
        public ulong WritePointerGpu => Pointers.GpuAddress + WritePointerOffset;
        public ulong ScratchGpu => Pointers.GpuAddress + ScratchOffset;

        /// <summary>The CPU's view of the ring test's scratch dword.</summary>
        public ref uint Scratch => ref *(uint*)Pointers.At(ScratchOffset, 4);

        /// <summary>The write pointer in dwords, as the engine was last given it.</summary>
        public ulong WritePointer => Volatile.Read(ref _wptr);

        /// <summary>Submissions committed.</summary>
        public long Submissions { get; private set; }

        public uint RingDwords => _ringMask + 1;

        /// <summary>The engine's read pointer in dwords, from its writeback.</summary>
        protected abstract ulong ReadPointerDwords();

        /// <summary>The engine's NOP for <paramref name="count"/> dwords of padding, written by <see cref="EmitRaw"/>.</summary>
        protected abstract void Pad(uint count);

        /// <summary>Hands the engine <see cref="WritePointer"/>: its polled copy, then its doorbell.</summary>
        protected abstract void Kick();

        /// <summary>Takes the ring for one submission.</summary>
        internal void Take() => _writer.Enter();

        internal void Release() => _writer.Exit();

        internal bool IsWriting => _writer.IsHeldByCurrentThread;

        /// <summary>Makes room for <paramref name="dwords"/>, waiting for the engine's read pointer if the ring is full.</summary>
        /// <exception cref="TimeoutException">The engine freed no room within <see cref="RoomTimeout"/>: it is hung.</exception>
        internal void Reserve(uint dwords)
        {
            if (dwords + _alignMask + 1 >= RingDwords)
                throw new ArgumentOutOfRangeException(nameof(dwords), $"{dwords} dwords do not fit a {RingDwords}-dword ring");
            long started = Stopwatch.GetTimestamp();
            // The difference is taken in the ring: the CP's read pointer is the ring's offset, SDMA's runs on.
            while (((_wptr - ReadPointerDwords()) & _ringMask) + dwords + _alignMask + 1 >= RingDwords)
            {
                if (Stopwatch.GetElapsedTime(started) > RoomTimeout)
                    throw new TimeoutException($"the ring stayed full for {RoomTimeout.TotalSeconds} s: read pointer {ReadPointerDwords()}, write pointer {_wptr}");
                Thread.Yield();
            }
        }

        internal void EmitRaw(uint dword)
        {
            Volatile.Write(ref _dwords[_wptr & _ringMask], dword);
            _wptr++;
        }

        /// <summary><c>amdgpu_ring_commit()</c>: pads to the fetch size, then hands the engine the write pointer.</summary>
        internal void CommitRaw()
        {
            uint count = (_alignMask + 1 - (uint)(_wptr & _alignMask)) & _alignMask;
            if (count != 0)
                Pad(count);
            Interlocked.MemoryBarrier();
            Kick();
            Submissions++;
        }

        /// <summary>Back to an empty ring at 0, for an engine that was reset: the ring zeroed, both pointers' memory too.</summary>
        protected void Rewind()
        {
            Ring.Span(0, (int)Ring.Length).Clear();
            *(ulong*)Pointers.At(ReadPointerOffset, 8) = 0;
            *(ulong*)Pointers.At(WritePointerOffset, 8) = 0;
            Volatile.Write(ref _wptr, 0);
        }

        protected ref ulong WritePointerShadow => ref *(ulong*)Pointers.At(WritePointerOffset, 8);
        protected ref ulong ReadPointerShadow => ref *(ulong*)Pointers.At(ReadPointerOffset, 8);

        public virtual void Dispose()
        {
            _dwords = null;
            Ring.Dispose();
            Pointers.Dispose();
        }
    }
}

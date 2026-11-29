using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using OsNet.Devices;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// virtio-blk (virtio spec 5.2) over the modern PCI transport: one request queue with several requests in flight.
    /// Each request slot has its own DMA buffer, so a transfer is one copy between it and the caller's memory. A
    /// completion thread blocks on the queue's interrupt line, drains the used ring and completes each request's waiter
    /// (OS-Plan.md §3.5's default driver shape).
    /// </summary>
    public sealed class VirtioBlock : IBlockDevice, IDisposable
    {
        public const ushort DeviceType = 2;
        private const uint RequestIn = 0;
        private const uint RequestOut = 1;
        private const byte StatusOk = 0;
        private const int SectorBytes = 512;
        /// <summary>Largest transfer per request: one slot's DMA buffer.</summary>
        public const int MaxTransferBytes = 64 * 1024;
        private const int HeaderBytes = 16;
        private const int SlotHeaderStride = 32;           // header, then the status byte
        /// <summary>Without an interrupt line, the completion thread polls this often.</summary>
        private const int PollMilliseconds = 1;

        private readonly PciFunction _pci;
        private readonly VirtioPciTransport _transport;
        private readonly Virtqueue _queue;
        private readonly DmaBuffer _headers;
        private readonly Slot[] _slots;
        private readonly Stack<int> _freeSlots = new Stack<int>();
        private readonly SemaphoreSlim _slotsAvailable;
        private readonly Lock _lock = new Lock();
        private readonly Thread _completion;
        private volatile bool _disposed;
        private int _inFlight;
        private int _maxInFlight;

        /// <summary>Takes over <paramref name="pci"/> (it is disposed with the driver) and starts the device.</summary>
        public VirtioBlock(PciFunction pci)
        {
            _pci = pci;
            _transport = new VirtioPciTransport(pci);
            _transport.Negotiate(0);
            _queue = _transport.CreateQueue(0, 64);
            SectorCount = (ulong)_transport.DeviceConfig.Read32(0) | (ulong)_transport.DeviceConfig.Read32(4) << 32;
            int slots = Math.Min(_queue.Size / 3, 16);
            _headers = DmaBuffer.Allocate(slots * SlotHeaderStride);
            _slots = new Slot[slots];
            for (int i = 0; i < slots; i++)
            {
                _slots[i] = new Slot(i, DmaBuffer.Allocate(MaxTransferBytes));
                _freeSlots.Push(i);
            }
            _slotsAvailable = new SemaphoreSlim(slots, slots);
            _transport.Start();
            _completion = new Thread(Complete) { IsBackground = true, Name = "virtio-blk " + pci.Address };
            _completion.Start();
        }

        public PciAddress Address => _pci.Address;
        public int SectorSize => SectorBytes;
        public ulong SectorCount { get; }

        /// <summary>Whether completions arrive by interrupt (else the completion thread polls).</summary>
        public bool UsesInterrupts => _queue.Interrupt != null;

        /// <summary>Interrupts the request queue has delivered.</summary>
        public long Interrupts => _queue.Interrupt?.Delivered ?? 0;

        /// <summary>The most requests that were in flight at once.</summary>
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public int RequestSlots => _slots.Length;

        public void Read(ulong sector, Span<byte> destination)
        {
            CheckRange(sector, destination.Length);
            Span<int> started = stackalloc int[_slots.Length];
            int done = 0;
            while (done < destination.Length)
            {
                // As many requests in flight as there are free slots (at least one), then their completions in order.
                int count = 0;
                for (int offset = done; offset < destination.Length && count < started.Length; offset += MaxTransferBytes)
                {
                    int slot = Acquire(wait: count == 0);
                    if (slot < 0)
                        break;
                    Submit(_slots[slot], RequestIn, sector + (ulong)(offset / SectorBytes), Math.Min(MaxTransferBytes, destination.Length - offset));
                    started[count++] = slot;
                }
                for (int i = 0; i < count; i++)
                {
                    Slot slot = _slots[started[i]];
                    int chunk = Math.Min(MaxTransferBytes, destination.Length - done);
                    try
                    {
                        WaitAndCheck(slot);
                        slot.Data.Span.Slice(0, chunk).CopyTo(destination.Slice(done));
                    }
                    finally
                    {
                        Release(slot);
                    }
                    done += chunk;
                }
            }
        }

        public void Write(ulong sector, ReadOnlySpan<byte> source)
        {
            CheckRange(sector, source.Length);
            Span<int> started = stackalloc int[_slots.Length];
            int done = 0;
            while (done < source.Length)
            {
                int count = 0;
                for (int offset = done; offset < source.Length && count < started.Length; offset += MaxTransferBytes)
                {
                    int slot = Acquire(wait: count == 0);
                    if (slot < 0)
                        break;
                    int chunk = Math.Min(MaxTransferBytes, source.Length - offset);
                    source.Slice(offset, chunk).CopyTo(_slots[slot].Data.Span);
                    Submit(_slots[slot], RequestOut, sector + (ulong)(offset / SectorBytes), chunk);
                    started[count++] = slot;
                }
                for (int i = 0; i < count; i++)
                {
                    Slot slot = _slots[started[i]];
                    try
                    {
                        WaitAndCheck(slot);
                    }
                    finally
                    {
                        Release(slot);
                    }
                    done += Math.Min(MaxTransferBytes, source.Length - done);
                }
            }
        }

        public async ValueTask ReadAsync(ulong sector, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            CheckRange(sector, destination.Length);
            for (int done = 0; done < destination.Length; done += MaxTransferBytes)
            {
                int chunk = Math.Min(MaxTransferBytes, destination.Length - done);
                Slot slot = _slots[await AcquireAsync(cancellationToken).ConfigureAwait(false)];
                try
                {
                    Submit(slot, RequestIn, sector + (ulong)(done / SectorBytes), chunk, awaited: true);
                    await slot.AsValueTask().ConfigureAwait(false);
                    Check(slot);
                    slot.Data.Span.Slice(0, chunk).CopyTo(destination.Span.Slice(done));
                }
                finally
                {
                    Release(slot);
                }
            }
        }

        public async ValueTask WriteAsync(ulong sector, ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            CheckRange(sector, source.Length);
            for (int done = 0; done < source.Length; done += MaxTransferBytes)
            {
                int chunk = Math.Min(MaxTransferBytes, source.Length - done);
                Slot slot = _slots[await AcquireAsync(cancellationToken).ConfigureAwait(false)];
                try
                {
                    source.Span.Slice(done, chunk).CopyTo(slot.Data.Span);
                    Submit(slot, RequestOut, sector + (ulong)(done / SectorBytes), chunk, awaited: true);
                    await slot.AsValueTask().ConfigureAwait(false);
                    Check(slot);
                }
                finally
                {
                    Release(slot);
                }
            }
        }

        /// <returns>A free slot; -1 if none is free and <paramref name="wait"/> is false.</returns>
        private int Acquire(bool wait)
        {
            if (wait)
                _slotsAvailable.Wait();
            else if (!_slotsAvailable.Wait(0))
                return -1;
            lock (_lock)
                return _freeSlots.Pop();
        }

        private async ValueTask<int> AcquireAsync(CancellationToken cancellationToken)
        {
            await _slotsAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
                return _freeSlots.Pop();
        }

        private void Release(Slot slot)
        {
            lock (_lock)
                _freeSlots.Push(slot.Index);
            _slotsAvailable.Release();
        }

        /// <summary>One request: header (type, sector), the slot's first <paramref name="bytes"/>, status.</summary>
        private unsafe void Submit(Slot slot, uint type, ulong sector, int bytes, bool awaited = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            byte* header = _headers.Pointer + slot.Index * SlotHeaderStride;
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(header, 4), type);
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(header + 4, 4), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(header + 8, 8), sector);
            header[HeaderBytes] = 0xFF;
            ulong headerPhysical = _headers.Physical + (ulong)(slot.Index * SlotHeaderStride);
            Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[3];
            chain[0] = new Virtqueue.Buffer { Physical = headerPhysical, Length = HeaderBytes };
            chain[1] = new Virtqueue.Buffer { Physical = slot.Data.Physical, Length = (uint)bytes, DeviceWrites = type == RequestIn };
            chain[2] = new Virtqueue.Buffer { Physical = headerPhysical + HeaderBytes, Length = 1, DeviceWrites = true };
            slot.Prepare(awaited);
            if (!_queue.Add(chain, slot))
                throw new InvalidOperationException("virtio-blk: the queue is full");       // slots never outnumber chains
            int inFlight = Interlocked.Increment(ref _inFlight);
            int max;
            while (inFlight > (max = Volatile.Read(ref _maxInFlight)) && Interlocked.CompareExchange(ref _maxInFlight, inFlight, max) != max)
            {
            }
            _queue.Notify();
        }

        private void WaitAndCheck(Slot slot)
        {
            slot.WaitDone();
            Check(slot);
        }

        private unsafe void Check(Slot slot)
        {
            byte status = _headers.Pointer[slot.Index * SlotHeaderStride + HeaderBytes];
            if (slot.Failed)
                throw new IOException("virtio-blk: the device stopped before the request completed");
            if (status != StatusOk)
                throw new IOException("virtio-blk: request failed with status " + status);
        }

        /// <summary>The completion thread: waits for the queue's line, then drains the used ring until it is empty.</summary>
        private void Complete()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            InterruptLine line = _queue.Interrupt;
            while (!_disposed)
            {
                while (_queue.TryTakeUsed(out object token, out _))
                {
                    Interlocked.Decrement(ref _inFlight);
                    ((Slot)token).Finish(failed: false);
                }
                if (line == null)
                    Thread.Sleep(PollMilliseconds);
                else if (line.Wait() < 0)
                    break;
            }
            foreach (Slot slot in _slots)
                slot.Abandon();
        }

        private void CheckRange(ulong sector, int bytes)
        {
            if (bytes % SectorBytes != 0)
                throw new ArgumentException("virtio-blk: transfers are whole sectors");
            if (sector + (ulong)(bytes / SectorBytes) > SectorCount)
                throw new ArgumentOutOfRangeException(nameof(sector), "virtio-blk: beyond the end of the disk");
        }

        /// <summary>Resets the device, ends the completion thread (requests in flight fail), frees the DMA memory and the function.</summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _transport.Reset();
            _queue.Interrupt?.Dispose();            // the completion thread's wait ends with -1
            _completion.Join();
            _queue.Dispose();
            foreach (Slot slot in _slots)
                slot.Data.Dispose();
            _headers.Dispose();
            _pci.Dispose();
        }

        /// <summary>A request in the making or in flight, and its waiter: a blocked thread or an awaiting task.</summary>
        private sealed class Slot(int index, DmaBuffer data) : IValueTaskSource
        {
            private ManualResetValueTaskSourceCore<bool> _core = new ManualResetValueTaskSourceCore<bool> { RunContinuationsAsynchronously = true };
            private readonly ManualResetEventSlim _done = new ManualResetEventSlim();

            private int _pending;
            private bool _awaited;

            public int Index => index;
            public DmaBuffer Data => data;
            public bool Failed;

            /// <param name="awaited">Whether the waiter awaits (<see cref="AsValueTask"/>) or blocks (<see cref="WaitDone"/>).</param>
            public void Prepare(bool awaited)
            {
                Failed = false;
                _awaited = awaited;
                if (awaited)
                    _core.Reset();
                else
                    _done.Reset();
                Volatile.Write(ref _pending, 1);
            }

            /// <summary>The completion thread's part.</summary>
            /// <remarks>Signalling is the last access: the waiter may release the slot, and another request reuse it, at once.</remarks>
            public void Finish(bool failed)
            {
                if (Interlocked.Exchange(ref _pending, 0) == 0)
                    return;
                Failed = failed;
                if (_awaited)
                    _core.SetResult(true);
                else
                    _done.Set();
            }

            /// <summary>The device stopped: a request still in flight fails.</summary>
            public void Abandon() => Finish(failed: true);

            public void WaitDone()
            {
                Nucleus.ExpectWait(Nucleus.IoWait);
                _done.Wait();
            }

            public ValueTask AsValueTask() => new ValueTask(this, _core.Version);

            public void GetResult(short token) => _core.GetResult(token);
            public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
            public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
                => _core.OnCompleted(continuation, state, token, flags);
        }
    }
}

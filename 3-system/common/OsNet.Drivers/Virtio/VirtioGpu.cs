using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// virtio-gpu (virtio spec 5.7) over the modern PCI transport. In 2D: display information and EDID, 2D resources
    /// backed by guest memory, transfers to the host and flushes, scanouts, and the cursor. With the 3D features
    /// (<c>virtio-gpu-gl</c>, GPU-Plan.md V2): capability sets, contexts of a chosen capset, command submission per
    /// context ring, and blob resources mapped into the host-visible shared memory region (VirtioGpu.Contexts.cs).
    /// Control commands go on queue 0, each in a pooled slot with its response; every one is fenced. A completion thread
    /// (on the queue's interrupt line) finishes them: a waiting submitter is woken, a context submission completes its
    /// ring's fence timeline. Cursor commands go on queue 1, reclaimed lazily without interrupts. A second thread watches
    /// configuration changes: a display event (the host's window was resized) rereads the display information and
    /// tells the open scanout.
    /// </summary>
    /// <remarks>
    /// Error responses throw <see cref="VirtioGpuException"/> to the command's caller (for a context submission, to the
    /// waiters of its ring); a command the device does not finish within <see cref="CommandTimeoutMilliseconds"/> throws
    /// too, and its slot is retired until the device returns it. Backing memory is DMA memory, never the GC heap
    /// (GPU-Plan.md §4.5a).
    /// </remarks>
    public sealed unsafe partial class VirtioGpu : IDisposable
    {
        public const ushort DeviceType = 16;
        public const int CommandTimeoutMilliseconds = 5000;
        /// <summary>The cursor image's fixed size (virtio spec 5.7.6.10).</summary>
        public const int CursorSize = 64;
        private const ulong FeatureVirgl = 1UL << 0;
        private const ulong FeatureEdid = 1UL << 1;
        private const ulong FeatureResourceBlob = 1UL << 3;
        private const ulong FeatureContextInit = 1UL << 4;

        private const uint ConfigEventsRead = 0;
        private const uint ConfigEventsClear = 4;
        private const uint ConfigScanouts = 8;
        private const uint ConfigCapsets = 12;
        private const uint EventDisplay = 1;

        private const uint CommandGetDisplayInfo = 0x0100;
        private const uint CommandResourceCreate2D = 0x0101;
        private const uint CommandResourceUnref = 0x0102;
        private const uint CommandSetScanout = 0x0103;
        private const uint CommandResourceFlush = 0x0104;
        private const uint CommandTransferToHost2D = 0x0105;
        private const uint CommandAttachBacking = 0x0106;
        private const uint CommandGetEdid = 0x010A;
        private const uint CommandSetScanoutBlob = 0x010D;
        private const uint CommandUpdateCursor = 0x0300;
        private const uint CommandMoveCursor = 0x0301;
        private const uint ResponseOk = 0x1100;
        private const uint ResponseDisplayInfo = 0x1101;
        private const uint ResponseEdid = 0x1104;
        private const uint FlagFence = 1;
        private const uint FlagInfoRingIndex = 2;

        private const int HeaderBytes = 24;
        private const int MaxScanouts = 16;
        private const int SlotBytes = 4096;
        private const int ResponseOffset = 2048;
        private const int SlotResponseBytes = SlotBytes - ResponseOffset;
        private const int MaxBackingEntries = (ResponseOffset - HeaderBytes - 8) / 16;
        /// <summary>Backing is allocated in runs of whole rows of about this size, so no large contiguous run is needed.</summary>
        private const int BackingChunkBytes = 2 << 20;
        private const int CursorCommandBytes = 56;
        private const int CursorSlots = 16;
        private const int EventPollMilliseconds = 250;

        private readonly PciFunction _pci;
        private readonly VirtioPciTransport _transport;
        private readonly Virtqueue _control;
        private readonly Virtqueue _cursor;
        private readonly InterruptLine _configLine;
        private readonly DmaBuffer _slotMemory;
        private readonly Slot[] _slots;
        /// <summary>
        /// Bit i set: slot i is free. Taken and given back without a lock: every command's submitter and the completion
        /// thread meet here, and a lock's first contended wait would make its wait event inside whichever allocation-free
        /// measurement was running (Tech-Debt T21's pattern).
        /// </summary>
        private long _freeSlots;
        /// <summary>Submitters waiting for a slot; a freed slot wakes them through <see cref="_slotFreed"/>.</summary>
        private int _slotWaiters;
        private readonly SemaphoreSlim _slotFreed = new SemaphoreSlim(0);
        private readonly DmaBuffer _cursorMemory;
        private readonly object[] _cursorTokens = new object[CursorSlots];
        private readonly Stack<int> _freeCursorSlots = new Stack<int>();
        private readonly Lock _cursorLock = new Lock();
        private readonly Thread _completion;
        private readonly Thread _events;
        private readonly DisplayMode[] _modes = new DisplayMode[MaxScanouts];
        private VirtioGpuScanout _scanout;
        /// <summary>Display commands sent without waiting (blob scanouts and their flushes), in the order the device answers them.</summary>
        private VirtioGpuFenceTimeline _display = new VirtioGpuFenceTimeline(-1);
        private volatile bool _disposed;
        private int _nextResourceId;
        private long _nextFence;
        private long _completedFence;
        private long _commands;
        private long _errors;
        private long _cursorCommands;
        private long _cursorDropped;
        private long _displayEvents;

        /// <summary>Takes over <paramref name="pci"/> (it is disposed with the driver) and starts the device.</summary>
        public VirtioGpu(PciFunction pci)
        {
            _pci = pci;
            _transport = new VirtioPciTransport(pci);
            ulong features = _transport.Negotiate(FeatureEdid | FeatureVirgl | FeatureResourceBlob | FeatureContextInit);
            HasEdid = (features & FeatureEdid) != 0;
            Has3D = (features & FeatureVirgl) != 0;
            HasBlobs = (features & FeatureResourceBlob) != 0;
            HasContextInit = (features & FeatureContextInit) != 0;
            _control = _transport.CreateQueue(0, 64);
            // Apps' submissions, presenters' shows and the completion thread meet at both (LockWaitEvents).
            _control.PrepareLockWaitEvent();
            LockWaitEvents.Prepare(_submitLock);
            _cursor = _transport.CreateQueue(1, CursorSlots, interrupt: false);
            _cursor.SuppressInterrupts();
            _configLine = _transport.RouteConfigInterrupt();
            Scanouts = Math.Min((int)_transport.DeviceConfig.Read32(ConfigScanouts), MaxScanouts);
            int capsets = Has3D ? (int)Math.Min(_transport.DeviceConfig.Read32(ConfigCapsets), MaxCapsets) : 0;
            _hostVisible = HasBlobs ? _transport.FindSharedMemory(SharedMemoryHostVisible) : null;

            int slots = Math.Min(_control.Size / 3, 16);          // at most 64: the free slots are bits of a long
            _slotMemory = DmaBuffer.Allocate(slots * SlotBytes);
            _slots = new Slot[slots];
            for (int i = 0; i < slots; i++)
            {
                _slots[i] = new Slot(i, _slotMemory.Pointer + i * SlotBytes, _slotMemory.Physical + (ulong)(i * SlotBytes));
                _freeSlots |= 1L << i;
            }
            _cursorMemory = DmaBuffer.Allocate(CursorSlots * 64);
            for (int i = 0; i < CursorSlots; i++)
            {
                _cursorTokens[i] = i;
                _freeCursorSlots.Push(i);
            }

            _transport.Start();
            _completion = new Thread(Complete) { IsBackground = true, Name = "virtio-gpu " + pci.Address };
            _completion.Start();
            RefreshDisplayInfo();
            Capsets = ReadCapsetInfo(capsets);
            _events = new Thread(WatchEvents) { IsBackground = true, Name = "virtio-gpu events " + pci.Address };
            _events.Start();
        }

        public PciAddress Address => _pci.Address;
        public int Scanouts { get; }
        public bool HasEdid { get; }

        /// <summary>VIRTIO_GPU_F_VIRGL: the device runs 3D contexts (<c>virtio-gpu-gl</c>).</summary>
        public bool Has3D { get; }

        /// <summary>VIRTIO_GPU_F_RESOURCE_BLOB: blob resources, and mapping them into the host-visible region.</summary>
        public bool HasBlobs { get; }

        /// <summary>VIRTIO_GPU_F_CONTEXT_INIT: a context names its capset, and fences name a context ring.</summary>
        public bool HasContextInit { get; }

        /// <summary>Whether control completions arrive by interrupt (else the completion thread polls).</summary>
        public bool UsesInterrupts => _control.Interrupt != null;

        public long Commands => Interlocked.Read(ref _commands);

        /// <summary>Commands the device answered with an error, or did not answer in time.</summary>
        public long Errors => Interlocked.Read(ref _errors);

        /// <summary>The highest fence a completed command carried; equal to <see cref="LastFence"/> when nothing is in flight.</summary>
        public long CompletedFence => Interlocked.Read(ref _completedFence);
        public long LastFence => Interlocked.Read(ref _nextFence);

        /// <summary>Cursor commands the device consumed or was given, and those dropped because its queue was full.</summary>
        public long CursorCommands => Interlocked.Read(ref _cursorCommands);
        public long CursorDropped => Interlocked.Read(ref _cursorDropped);

        /// <summary>Display events (mode requests) the device raised.</summary>
        public long DisplayEvents => Interlocked.Read(ref _displayEvents);

        /// <summary>The scanout opened by <see cref="OpenScanout"/>, if any.</summary>
        public VirtioGpuScanout Scanout => Volatile.Read(ref _scanout);

        /// <summary>What the display information last said of <paramref name="scanout"/>: the size its window asks for.</summary>
        public DisplayMode Mode(int scanout)
        {
            lock (_modes)
                return _modes[scanout];
        }

        /// <summary>Shows a surface of the size scanout 0 asks for; later display events reach it as mode requests.</summary>
        /// <exception cref="InvalidOperationException">A scanout is open already.</exception>
        public VirtioGpuScanout OpenScanout()
        {
            if (Scanout != null)
                throw new InvalidOperationException("virtio-gpu: the scanout is open already");
            var scanout = new VirtioGpuScanout(this, 0);
            if (Interlocked.CompareExchange(ref _scanout, scanout, null) != null)
            {
                scanout.Dispose();
                throw new InvalidOperationException("virtio-gpu: the scanout is open already");
            }
            return scanout;
        }

        internal void Closed(VirtioGpuScanout scanout) => Interlocked.CompareExchange(ref _scanout, null, scanout);

        /// <summary>GET_DISPLAY_INFO: the size and state of every scanout, which <see cref="Mode"/> then reports.</summary>
        public void RefreshDisplayInfo()
        {
            Slot slot = Begin(CommandGetDisplayInfo, HeaderBytes);
            Span<DisplayMode> modes = stackalloc DisplayMode[MaxScanouts];
            try
            {
                Run(slot, ResponseDisplayInfo, HeaderBytes + MaxScanouts * 24);
                for (int i = 0; i < MaxScanouts; i++)
                {
                    uint* mode = (uint*)(slot.Response + HeaderBytes + i * 24);
                    modes[i] = new DisplayMode((int)mode[2], (int)mode[3], mode[4] != 0);
                }
            }
            finally
            {
                Release(slot);
            }
            lock (_modes)
                modes.CopyTo(_modes);
        }

        /// <summary>GET_EDID: the EDID blob the device makes up for <paramref name="scanout"/>; empty without the feature.</summary>
        public byte[] GetEdid(int scanout)
        {
            if (!HasEdid)
                return Array.Empty<byte>();
            Slot slot = Begin(CommandGetEdid, HeaderBytes + 8);
            try
            {
                *(uint*)(slot.Request + HeaderBytes) = (uint)scanout;
                Run(slot, ResponseEdid, HeaderBytes + 8 + 1024);
                uint size = Math.Min(*(uint*)(slot.Response + HeaderBytes), 1024u);
                return new ReadOnlySpan<byte>(slot.Response + HeaderBytes + 8, (int)size).ToArray();
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>
        /// A 2D resource of <paramref name="width"/> by <paramref name="height"/> B8G8R8X8 pixels (0x00RRGGBB as a
        /// little-endian word), backed by zeroed DMA memory in runs of whole rows.
        /// </summary>
        /// <exception cref="VirtioGpuException">The device refused it, e.g. out of host memory.</exception>
        /// <exception cref="OutOfMemoryException">No DMA memory for its backing.</exception>
        public VirtioGpuResource CreateResource(int width, int height, VirtioGpuFormat format = VirtioGpuFormat.B8G8R8X8)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            uint id = (uint)Interlocked.Increment(ref _nextResourceId);
            Slot slot = Begin(CommandResourceCreate2D, HeaderBytes + 16);
            try
            {
                uint* request = (uint*)(slot.Request + HeaderBytes);
                request[0] = id;
                request[1] = (uint)format;
                request[2] = (uint)width;
                request[3] = (uint)height;
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }

            int stride = width * 4;
            int rowsPerChunk = Math.Max(1, BackingChunkBytes / stride);
            int chunkCount = (height + rowsPerChunk - 1) / rowsPerChunk;
            var chunks = new DmaBuffer[chunkCount];
            try
            {
                if (chunkCount > MaxBackingEntries)
                    throw new OutOfMemoryException("virtio-gpu: a resource of " + width + "x" + height + " needs too many backing runs");
                for (int i = 0; i < chunkCount; i++)
                    chunks[i] = DmaBuffer.Allocate(Math.Min(rowsPerChunk, height - i * rowsPerChunk) * stride);
                AttachBacking(id, chunks);
            }
            catch
            {
                Unreference(id);
                foreach (DmaBuffer chunk in chunks)
                    chunk?.Dispose();
                throw;
            }
            return new VirtioGpuResource(id, width, height, chunks, rowsPerChunk);
        }

        private void AttachBacking(uint id, DmaBuffer[] chunks)
        {
            Slot slot = Begin(CommandAttachBacking, HeaderBytes + 8 + chunks.Length * 16);
            try
            {
                uint* request = (uint*)(slot.Request + HeaderBytes);
                request[0] = id;
                request[1] = (uint)chunks.Length;
                for (int i = 0; i < chunks.Length; i++)
                {
                    byte* entry = slot.Request + HeaderBytes + 8 + i * 16;
                    *(ulong*)entry = chunks[i].Physical;
                    *(uint*)(entry + 8) = (uint)chunks[i].Length;
                    *(uint*)(entry + 12) = 0;
                }
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>RESOURCE_UNREF, which also detaches the backing; then frees the backing.</summary>
        public void Destroy(VirtioGpuResource resource)
        {
            try
            {
                Unreference(resource.Id);
            }
            finally
            {
                resource.FreeBacking();
            }
        }

        /// <summary>RESOURCE_UNREF of a resource id.</summary>
        public void Unreference(uint resourceId)
        {
            Slot slot = Begin(CommandResourceUnref, HeaderBytes + 8);
            try
            {
                *(uint*)(slot.Request + HeaderBytes) = resourceId;
                *(uint*)(slot.Request + HeaderBytes + 4) = 0;
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>SET_SCANOUT: shows <paramref name="resourceId"/>'s rectangle on <paramref name="scanout"/>; resource 0 disables it.</summary>
        public void SetScanout(int scanout, uint resourceId, int x, int y, int width, int height)
        {
            Slot slot = Begin(CommandSetScanout, HeaderBytes + 24);
            try
            {
                uint* request = (uint*)(slot.Request + HeaderBytes);
                WriteRectangle(request, x, y, width, height);
                request[4] = (uint)scanout;
                request[5] = resourceId;
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>
        /// SET_SCANOUT_BLOB then RESOURCE_FLUSH, sent without waiting: <paramref name="resourceId"/> (a blob the host can
        /// scan out: with virgl, one exported as a dma-buf) is shown on <paramref name="scanout"/> in place, its pixels at
        /// offset 0 with <paramref name="stride"/> bytes per row. The flush covers <paramref name="damage"/> (what changed
        /// since the frame shown before; the whole blob when unsure). The returned show completes once the device answered
        /// both. Allocates nothing once warm.
        /// </summary>
        /// <remarks>QEMU 11 ignores the offset (it imports the dma-buf from its start) and imports with an implicit
        /// modifier, so the blob must hold a linear image at offset 0.</remarks>
        public VirtioGpuShow SetScanoutBlob(int scanout, uint resourceId, VirtioGpuFormat format, int width, int height, int stride,
            (int X, int Y, int Width, int Height) damage)
        {
            VirtioGpuFenceTimeline display = _display;
            if (display.Failure != null)                // one refused show does not refuse the next
                Interlocked.CompareExchange(ref _display, new VirtioGpuFenceTimeline(-1), display);
            display = _display;
            Slot set = Begin(CommandSetScanoutBlob, HeaderBytes + 72);
            uint* request = (uint*)(set.Request + HeaderBytes);
            WriteRectangle(request, 0, 0, width, height);
            request[4] = (uint)scanout;
            request[5] = resourceId;
            request[6] = (uint)width;
            request[7] = (uint)height;
            request[8] = (uint)format;
            request[10] = (uint)stride;                 // strides[0]; offsets[0] stays 0
            Send(set, display, 0, 0);
            Slot flush = Begin(CommandResourceFlush, HeaderBytes + 24);
            WriteFlush(flush, resourceId, damage.X, damage.Y, damage.Width, damage.Height);
            return new VirtioGpuShow(display, Send(flush, display, 0, 0));
        }

        /// <summary>
        /// TRANSFER_TO_HOST_2D then RESOURCE_FLUSH of one rectangle, both in flight at once: the host copies the
        /// rectangle from the backing and shows it on the scanouts the resource is set on. Allocates nothing.
        /// </summary>
        public void TransferAndFlush(uint resourceId, int x, int y, int width, int height, int stride)
        {
            Slot transfer = Begin(CommandTransferToHost2D, HeaderBytes + 32);
            Slot flush = null;
            try
            {
                WriteTransfer(transfer, resourceId, x, y, width, height, stride);
                flush = Begin(CommandResourceFlush, HeaderBytes + 24);
                WriteFlush(flush, resourceId, x, y, width, height);
                Submit(transfer, HeaderBytes);
                Submit(flush, HeaderBytes);
                _control.Notify();
                try
                {
                    Finish(transfer, ResponseOk);
                }
                finally
                {
                    Finish(flush, ResponseOk);
                }
            }
            finally
            {
                Release(transfer);
                if (flush != null)
                    Release(flush);
            }
        }

        /// <summary>TRANSFER_TO_HOST_2D alone: the host's copy is updated, nothing is shown.</summary>
        public void Transfer(uint resourceId, int x, int y, int width, int height, int stride)
        {
            Slot slot = Begin(CommandTransferToHost2D, HeaderBytes + 32);
            try
            {
                WriteTransfer(slot, resourceId, x, y, width, height, stride);
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>RESOURCE_FLUSH alone: shows the host's copy of the rectangle.</summary>
        public void Flush(uint resourceId, int x, int y, int width, int height)
        {
            Slot slot = Begin(CommandResourceFlush, HeaderBytes + 24);
            try
            {
                WriteFlush(slot, resourceId, x, y, width, height);
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        private static void WriteTransfer(Slot slot, uint resourceId, int x, int y, int width, int height, int stride)
        {
            uint* request = (uint*)(slot.Request + HeaderBytes);
            WriteRectangle(request, x, y, width, height);
            *(ulong*)(request + 4) = (ulong)y * (ulong)stride + (ulong)x * 4;       // where the rectangle starts in the backing
            request[6] = resourceId;
            request[7] = 0;
        }

        private static void WriteFlush(Slot slot, uint resourceId, int x, int y, int width, int height)
        {
            uint* request = (uint*)(slot.Request + HeaderBytes);
            WriteRectangle(request, x, y, width, height);
            request[4] = resourceId;
            request[5] = 0;
        }

        private static void WriteRectangle(uint* at, int x, int y, int width, int height)
        {
            at[0] = (uint)x;
            at[1] = (uint)y;
            at[2] = (uint)width;
            at[3] = (uint)height;
        }

        /// <summary>
        /// UPDATE_CURSOR: <paramref name="image"/> (a <see cref="CursorSize"/>-square B8G8R8A8 resource, transferred
        /// already) becomes the cursor on <paramref name="scanout"/> at (<paramref name="x"/>, <paramref name="y"/>);
        /// a null image hides it.
        /// </summary>
        /// <returns>False if the cursor queue was full and the command was dropped.</returns>
        public bool UpdateCursor(int scanout, VirtioGpuResource image, int hotX, int hotY, int x, int y)
            => SubmitCursor(CommandUpdateCursor, scanout, image?.Id ?? 0, hotX, hotY, x, y);

        /// <summary>MOVE_CURSOR: the cursor's image stays, its position changes.</summary>
        /// <returns>False if the cursor queue was full and the move was dropped.</returns>
        public bool MoveCursor(int scanout, int x, int y) => SubmitCursor(CommandMoveCursor, scanout, 0, 0, 0, x, y);

        /// <summary>Cursor commands the device has not consumed yet.</summary>
        public int CursorPending
        {
            get
            {
                lock (_cursorLock)
                {
                    ReclaimCursorSlots();
                    return CursorSlots - _freeCursorSlots.Count;
                }
            }
        }

        private bool SubmitCursor(uint type, int scanout, uint resourceId, int hotX, int hotY, int x, int y)
        {
            lock (_cursorLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ReclaimCursorSlots();
                if (_freeCursorSlots.Count == 0)
                {
                    Interlocked.Increment(ref _cursorDropped);
                    return false;
                }
                int index = _freeCursorSlots.Pop();
                byte* command = _cursorMemory.Pointer + index * 64;
                new Span<byte>(command, CursorCommandBytes).Clear();
                *(uint*)command = type;
                uint* body = (uint*)(command + HeaderBytes);
                body[0] = (uint)scanout;
                body[1] = (uint)x;
                body[2] = (uint)y;
                body[4] = resourceId;
                body[5] = (uint)hotX;
                body[6] = (uint)hotY;
                Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[1];
                chain[0] = new Virtqueue.Buffer { Physical = _cursorMemory.Physical + (ulong)(index * 64), Length = CursorCommandBytes };
                if (!_cursor.Add(chain, _cursorTokens[index]))
                    throw new InvalidOperationException("virtio-gpu: the cursor queue is full");      // slots never outnumber descriptors
                _cursor.Notify();
                Interlocked.Increment(ref _cursorCommands);
                return true;
            }
        }

        private void ReclaimCursorSlots()
        {
            while (_cursor.TryTakeUsed(out object token, out _))
                _freeCursorSlots.Push((int)token);
        }

        /// <summary>
        /// A free slot with the command's header written, fenced; on context <paramref name="contextId"/>'s ring
        /// <paramref name="ring"/> when that is 0 or more (the response then waits for that ring's fence), else on the
        /// device's own timeline. The rest of the request is the caller's.
        /// </summary>
        private Slot Begin(uint type, int requestBytes, uint contextId = 0, int ring = -1)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Slot slot = TakeSlot();
            slot.RequestBytes = requestBytes;
            new Span<byte>(slot.Request, requestBytes).Clear();
            *(uint*)slot.Request = type;
            *(uint*)(slot.Request + 4) = ring >= 0 ? FlagFence | FlagInfoRingIndex : FlagFence;
            slot.Fence = Interlocked.Increment(ref _nextFence);
            *(ulong*)(slot.Request + 8) = (ulong)slot.Fence;
            *(uint*)(slot.Request + 16) = contextId;
            slot.Request[20] = (byte)Math.Max(ring, 0);
            slot.Timeline = null;
            return slot;
        }

        /// <summary>Submits, notifies and waits for one command; throws for an error response.</summary>
        private void Run(Slot slot, uint expected, int responseBytes)
        {
            Submit(slot, responseBytes);
            _control.Notify();
            Finish(slot, expected);
        }

        /// <param name="payloadPhysical">Request bytes outside the slot (a context's command buffer), after the slot's; <paramref name="payloadBytes"/> 0 for none.</param>
        /// <param name="responseBytes">At most <see cref="SlotResponseBytes"/>; a longer response continues at <paramref name="extraResponsePhysical"/>.</param>
        private void Submit(Slot slot, int responseBytes, ulong payloadPhysical = 0, uint payloadBytes = 0, ulong extraResponsePhysical = 0, uint extraResponseBytes = 0)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            *(uint*)slot.Response = 0;
            Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[3];          // a payload and an extra response never meet
            int buffers = 0;
            chain[buffers++] = new Virtqueue.Buffer { Physical = slot.Physical, Length = (uint)slot.RequestBytes };
            if (payloadBytes != 0)
                chain[buffers++] = new Virtqueue.Buffer { Physical = payloadPhysical, Length = payloadBytes };
            chain[buffers++] = new Virtqueue.Buffer { Physical = slot.Physical + ResponseOffset, Length = (uint)responseBytes, DeviceWrites = true };
            if (extraResponseBytes != 0)
                chain[buffers++] = new Virtqueue.Buffer { Physical = extraResponsePhysical, Length = extraResponseBytes, DeviceWrites = true };
            slot.Prepare();
            if (!_control.Add(chain[..buffers], slot))
                throw new InvalidOperationException("virtio-gpu: the control queue is full");      // slots never outnumber chains
            Interlocked.Increment(ref _commands);
        }

        /// <summary>Waits for a submitted command and checks its response and fence.</summary>
        private void Finish(Slot slot, uint expected)
        {
            Nucleus.ExpectWait(Nucleus.IoWait);
            if (!slot.WaitDone(CommandTimeoutMilliseconds))
            {
                slot.Retire();
                Interlocked.Increment(ref _errors);
                throw new VirtioGpuException(0, "virtio-gpu: command " + CommandName(*(uint*)slot.Request) + " not answered within " + CommandTimeoutMilliseconds + " ms");
            }
            if (slot.Abandoned)
                throw new VirtioGpuException(0, "virtio-gpu: the device stopped before the command completed");
            VirtioGpuException failure = CheckResponse(slot, expected);
            if (failure != null)
                throw failure;
        }

        /// <summary>The finished command's error, or null; counts errors and advances <see cref="CompletedFence"/>.</summary>
        private VirtioGpuException CheckResponse(Slot slot, uint expected)
        {
            uint type = *(uint*)slot.Response;
            if (type != expected)
            {
                Interlocked.Increment(ref _errors);
                return new VirtioGpuException(type, "virtio-gpu: " + CommandName(*(uint*)slot.Request) + " failed: " + VirtioGpuException.ResponseName(type));
            }
            if ((*(uint*)(slot.Response + 4) & FlagFence) == 0 || *(ulong*)(slot.Response + 8) != (ulong)slot.Fence)
            {
                Interlocked.Increment(ref _errors);
                return new VirtioGpuException(type, "virtio-gpu: the response does not carry the command's fence");
            }
            long completed;
            while (slot.Fence > (completed = Interlocked.Read(ref _completedFence))
                   && Interlocked.CompareExchange(ref _completedFence, slot.Fence, completed) != completed)
            {
            }
            return null;
        }

        /// <summary>Returns a finished slot to the pool; a retired one stays out of it for good.</summary>
        private void Release(Slot slot)
        {
            if (slot.Retired)
                return;
            Interlocked.Or(ref _freeSlots, 1L << slot.Index);
            if (Volatile.Read(ref _slotWaiters) != 0)
                _slotFreed.Release();
        }

        /// <summary>A free slot, waiting up to the command timeout while all are in use.</summary>
        /// <remarks>
        /// A waiter counts itself before it looks at the free slots again, and <see cref="Release"/> frees its slot before
        /// it looks for waiters (both interlocked), so a slot freed meanwhile is either seen or wakes it. A wake-up no waiter
        /// needed only makes a later wait look again.
        /// </remarks>
        private Slot TakeSlot()
        {
            long start = Environment.TickCount64;
            while (true)
            {
                long free = Volatile.Read(ref _freeSlots);
                if (free != 0)
                {
                    int index = BitOperations.TrailingZeroCount(free);
                    if (Interlocked.CompareExchange(ref _freeSlots, free & ~(1L << index), free) == free)
                        return _slots[index];
                    continue;
                }
                long left = CommandTimeoutMilliseconds - (Environment.TickCount64 - start);
                Interlocked.Increment(ref _slotWaiters);
                try
                {
                    if (Volatile.Read(ref _freeSlots) == 0 && (left <= 0 || !_slotFreed.Wait((int)left)))
                    {
                        Interlocked.Increment(ref _errors);
                        throw new VirtioGpuException(0, "virtio-gpu: no command slot freed within " + CommandTimeoutMilliseconds + " ms");
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _slotWaiters);
                }
            }
        }

        private static string CommandName(uint type) => type switch
        {
            CommandGetDisplayInfo => "GET_DISPLAY_INFO",
            CommandResourceCreate2D => "RESOURCE_CREATE_2D",
            CommandResourceUnref => "RESOURCE_UNREF",
            CommandSetScanout => "SET_SCANOUT",
            CommandResourceFlush => "RESOURCE_FLUSH",
            CommandTransferToHost2D => "TRANSFER_TO_HOST_2D",
            CommandAttachBacking => "RESOURCE_ATTACH_BACKING",
            CommandGetEdid => "GET_EDID",
            CommandSetScanoutBlob => "SET_SCANOUT_BLOB",
            CommandGetCapsetInfo => "GET_CAPSET_INFO",
            CommandGetCapset => "GET_CAPSET",
            CommandResourceCreateBlob => "RESOURCE_CREATE_BLOB",
            CommandContextCreate => "CTX_CREATE",
            CommandContextDestroy => "CTX_DESTROY",
            CommandContextAttachResource => "CTX_ATTACH_RESOURCE",
            CommandContextDetachResource => "CTX_DETACH_RESOURCE",
            CommandSubmit3D => "SUBMIT_3D",
            CommandResourceMapBlob => "RESOURCE_MAP_BLOB",
            CommandResourceUnmapBlob => "RESOURCE_UNMAP_BLOB",
            _ => "0x" + type.ToString("x4"),
        };

        /// <summary>
        /// The completion thread: waits for the control queue's line, then drains the used ring until it is empty. A
        /// waited command wakes its submitter; a context submission completes its ring's fence here and its slot returns
        /// to the pool. It also wakes on its own, to time out context submissions the device does not answer.
        /// </summary>
        private void Complete()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            InterruptLine line = _control.Interrupt;
            while (!_disposed)
            {
                while (_control.TryTakeUsed(out object token, out _))
                {
                    var slot = (Slot)token;
                    if (slot.Timeline != null)
                        CompleteSubmission(slot);
                    else
                        slot.Finish(abandoned: false);
                }
                if (Volatile.Read(ref _submissionsInFlight) > 0)
                    RetireOverdueSubmissions();
                ReportStalledDisplay();
                // Bounded even when idle: a submission made while this thread waits is not seen until it wakes.
                int wait = Volatile.Read(ref _submissionsInFlight) > 0 ? OverdueScanMilliseconds : IdleScanMilliseconds;
                if (line == null)
                    Thread.Sleep(1);
                else if (line.Wait(wait) < 0)
                    break;
            }
            foreach (Slot slot in _slots)
            {
                if (slot.Timeline != null && slot.TakePending())
                    slot.Timeline.Fail(slot.Fence, new VirtioGpuException(0, "virtio-gpu: the device stopped before the submission completed"));
                else
                    slot.Finish(abandoned: true);
            }
        }

        /// <summary>When the display timeline first had a fence outstanding, unless reported (Tech-Debt S44, S48).</summary>
        private long _displayBehindSince;
        private bool _displayStallReported;

        /// <summary>
        /// On the completion thread: a display fence outstanding over 2 s logs the timeline and the slots holding fences,
        /// once (Tech-Debt S44, S48: a show the device answered but the presenter still waited for).
        /// </summary>
        private void ReportStalledDisplay()
        {
            VirtioGpuFenceTimeline display = _display;
            if (display.CompletedFence >= display.LastSubmitted && display.Waiting == 0)
            {
                _displayBehindSince = 0;
                _displayStallReported = false;
                return;
            }
            long now = Stopwatch.GetTimestamp();
            if (_displayBehindSince == 0)
                _displayBehindSince = now;
            if (_displayStallReported || now - _displayBehindSince < 2 * Stopwatch.Frequency)
                return;
            _displayStallReported = true;
            var text = new System.Text.StringBuilder($"virtio-gpu: display fence {display.LastSubmitted} submitted, {display.CompletedFence} completed, "
                + $"{display.Completions} completions ({display.OutOfOrder} out of order), {Volatile.Read(ref _submissionsInFlight)} submissions in flight; "
                + $"waiting for: {display.DescribeWaiters()}; slots with fences:");
            foreach (Slot slot in _slots)
            {
                VirtioGpuFenceTimeline timeline = slot.Timeline;
                if (timeline != null || slot.Retired)
                    text.Append($" [{slot.Fence} {CommandName(*(uint*)slot.Request)} ring {timeline?.Ring.ToString() ?? "-"}{(timeline == display ? " display" : "")}"
                        + $"{(slot.IsPending ? " pending" : "")}{(slot.Retired ? " retired" : "")}]");
            }
            Console.WriteLine(text.ToString());
        }

        /// <summary>The events thread: on a display event, rereads the display information and asks the open scanout to follow.</summary>
        private void WatchEvents()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            while (!_disposed)
            {
                if (_configLine == null)
                    Thread.Sleep(EventPollMilliseconds);
                else if (_configLine.Wait() < 0)
                    break;
                if (_disposed)
                    break;
                uint events = _transport.DeviceConfig.Read32(ConfigEventsRead);
                if (events == 0)
                    continue;
                _transport.DeviceConfig.Write32(ConfigEventsClear, events);
                if ((events & EventDisplay) == 0)
                    continue;
                Interlocked.Increment(ref _displayEvents);
                try
                {
                    RefreshDisplayInfo();
                    Scanout?.OnModeRequested();
                }
                catch (Exception e) when (e is VirtioGpuException or ObjectDisposedException)
                {
                    // Counted in Errors, or the driver is stopping; the next event tries again.
                }
            }
        }

        /// <summary>Closes the scanout, resets the device (the display returns to VGA on virtio-vga), ends the threads and frees the memory and the function.</summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            try
            {
                Scanout?.Dispose();
            }
            catch (VirtioGpuException)
            {
            }
            _disposed = true;
            _transport.Reset();                     // the host lets go of every context and resource
            _control.Interrupt?.Dispose();          // the completion thread's wait ends with -1
            _configLine?.Dispose();
            _completion.Join();
            _events.Join();
            ReleaseAfterReset();
            _control.Dispose();
            _cursor.Dispose();
            _slotMemory.Dispose();
            _cursorMemory.Dispose();
            _pci.Dispose();
        }

        /// <summary>One command and its response in DMA memory, and the thread waiting for it.</summary>
        private sealed class Slot(int index, byte* memory, ulong physical)
        {
            private readonly ManualResetEventSlim _done = new ManualResetEventSlim();
            private int _pending;

            public int Index => index;
            public byte* Request => memory;
            public byte* Response => memory + ResponseOffset;
            public ulong Physical => physical;
            public int RequestBytes;
            public long Fence;
            public bool Abandoned;
            /// <summary>The ring a context submission completes; null for a command its submitter waits for.</summary>
            public VirtioGpuFenceTimeline Timeline;
            /// <summary>When a context submission went to the device (<see cref="System.Diagnostics.Stopwatch"/> ticks).</summary>
            public long SubmittedAt;
            /// <summary>
            /// Its waiter gave up: the device may still write the memory, so the slot never returns to the pool. Only a
            /// device that stopped answering retires slots, and then each later command times out the same way.
            /// </summary>
            public bool Retired;

            public void Prepare()
            {
                Abandoned = false;
                _done.Reset();
                Volatile.Write(ref _pending, 1);
            }

            /// <remarks>Signalling is the last access: the waiter may release the slot, and another command reuse it, at once.</remarks>
            public void Finish(bool abandoned)
            {
                if (Interlocked.Exchange(ref _pending, 0) == 0)
                    return;
                Abandoned = abandoned;
                _done.Set();
            }

            /// <summary>Claims a context submission's completion: true for whoever ends it first (the device's answer, or its timeout).</summary>
            public bool TakePending() => Interlocked.Exchange(ref _pending, 0) == 1;

            public bool IsPending => Volatile.Read(ref _pending) == 1;

            public bool WaitDone(int timeoutMilliseconds) => _done.Wait(timeoutMilliseconds);

            public void Retire() => Retired = true;
        }
    }

    /// <summary>What the display information says of one scanout.</summary>
    public readonly record struct DisplayMode(int Width, int Height, bool Enabled);

    /// <summary>The 2D pixel formats (virtio spec 5.7.6.8) this driver uses.</summary>
    public enum VirtioGpuFormat : uint
    {
        B8G8R8A8 = 1,
        B8G8R8X8 = 2,
    }

    /// <summary>A device's error response (VIRTIO_GPU_RESP_ERR_*), or a command it did not answer.</summary>
    /// <summary>A show sent to the device (<see cref="VirtioGpu.SetScanoutBlob"/>): done once the device answered its flush.</summary>
    public readonly struct VirtioGpuShow(VirtioGpuFenceTimeline display, long fence)
    {
        /// <summary>Blocks until the device answered; allocates nothing once warm.</summary>
        /// <exception cref="VirtioGpuException">The device refused the show, or the display timeline failed.</exception>
        /// <exception cref="TimeoutException">No answer within the timeline's backstop.</exception>
        public void Wait() => display.Wait(fence);
    }

    public sealed class VirtioGpuException(uint response, string message) : IOException(message)
    {
        public const uint Unspecified = 0x1200;
        public const uint OutOfMemory = 0x1201;
        public const uint InvalidScanoutId = 0x1202;
        public const uint InvalidResourceId = 0x1203;
        public const uint InvalidContextId = 0x1204;
        public const uint InvalidParameter = 0x1205;

        /// <summary>The response type; 0 when the device did not answer.</summary>
        public uint Response => response;

        public static string ResponseName(uint type) => type switch
        {
            Unspecified => "ERR_UNSPEC",
            OutOfMemory => "ERR_OUT_OF_MEMORY",
            InvalidScanoutId => "ERR_INVALID_SCANOUT_ID",
            InvalidResourceId => "ERR_INVALID_RESOURCE_ID",
            InvalidContextId => "ERR_INVALID_CONTEXT_ID",
            InvalidParameter => "ERR_INVALID_PARAMETER",
            0 => "no response",
            _ => "response 0x" + type.ToString("x4"),
        };
    }

    /// <summary>A 2D resource and its backing: whole rows in runs of DMA memory, which the device reads on a transfer.</summary>
    public sealed unsafe class VirtioGpuResource
    {
        private readonly DmaBuffer[] _chunks;
        private readonly int _rowsPerChunk;

        internal VirtioGpuResource(uint id, int width, int height, DmaBuffer[] chunks, int rowsPerChunk)
        {
            Id = id;
            Width = width;
            Height = height;
            _chunks = chunks;
            _rowsPerChunk = rowsPerChunk;
        }

        public uint Id { get; }
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;

        /// <summary>Row <paramref name="y"/>'s pixels in the backing.</summary>
        public Span<uint> Row(int y)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
            DmaBuffer chunk = _chunks[y / _rowsPerChunk];
            return new Span<uint>(chunk.Pointer + (y % _rowsPerChunk) * Stride, Width);
        }

        /// <summary>Only after the device let go of it (unreferenced, or reset).</summary>
        internal void FreeBacking()
        {
            foreach (DmaBuffer chunk in _chunks)
                chunk.Dispose();
        }
    }
}

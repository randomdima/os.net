using System;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// virtio-net (virtio spec 5.1) over the modern PCI transport. Receive queue 0 keeps a ring of posted buffers; a
    /// receive thread blocks on its interrupt line, hands every used buffer to the receiver straight from DMA memory,
    /// re-posts them with one notify per batch, then tells the receiver the batch is over (NAPI's shape, OS-Plan.md
    /// §3.5). Transmit queue 1 is a ring of slots reclaimed lazily on the next send, without interrupts. Each buffer
    /// starts with the 12-byte virtio-net header (VERSION_1 layout), all zero: no offloads.
    /// </summary>
    public sealed unsafe class VirtioNet : INetworkInterface, IDisposable
    {
        public const ushort DeviceType = 1;
        private const ulong FeatureMac = 1UL << 5;
        private const int HeaderBytes = 12;
        private const int BufferBytes = 2048;
        private const ushort QueueSize = 256;
        /// <summary>Without an interrupt line, the receive thread polls this often.</summary>
        private const int PollMilliseconds = 1;

        private readonly PciFunction _pci;
        private readonly VirtioPciTransport _transport;
        private readonly Virtqueue _receive;
        private readonly Virtqueue _transmit;
        private readonly DmaBuffer _receiveMemory;
        private readonly DmaBuffer _transmitMemory;
        private readonly object[] _receiveTokens;
        private readonly object[] _transmitTokens;
        private readonly int[] _freeTransmit;
        private int _freeTransmitCount;
        private readonly Lock _transmitLock = new Lock();
        private readonly byte[] _mac = new byte[6];
        private readonly Thread _receiver;
        private volatile IFrameReceiver _frameReceiver;
        private volatile bool _disposed;
        private long _received;
        private long _sent;
        private long _transmitFull;
        private long _receiveFailures;

        /// <summary>Takes over <paramref name="pci"/> (it is disposed with the driver) and starts the device.</summary>
        public VirtioNet(PciFunction pci)
        {
            _pci = pci;
            _transport = new VirtioPciTransport(pci);
            ulong features = _transport.Negotiate(FeatureMac);
            if ((features & FeatureMac) != 0)
            {
                for (uint i = 0; i < 6; i++)
                    _mac[i] = _transport.DeviceConfig.Read8(i);
            }
            else
            {
                _mac = new byte[] { 0x02, 0x00, 0x00, 0x00, 0x00, 0x01 };      // locally administered
            }
            _receive = _transport.CreateQueue(0, QueueSize);
            _transmit = _transport.CreateQueue(1, QueueSize);
            _transmit.SuppressInterrupts();

            _receiveMemory = DmaBuffer.Allocate(_receive.Size * BufferBytes);
            _receiveTokens = new object[_receive.Size];
            for (int i = 0; i < _receive.Size; i++)
            {
                _receiveTokens[i] = i;
                Post(i);
            }
            _transmitMemory = DmaBuffer.Allocate(_transmit.Size * BufferBytes);
            _transmitTokens = new object[_transmit.Size];
            _freeTransmit = new int[_transmit.Size];
            for (int i = 0; i < _transmit.Size; i++)
            {
                _transmitTokens[i] = i;
                _freeTransmit[_freeTransmitCount++] = i;
            }
            _transport.Start();
            _receive.Notify();
            _receiver = new Thread(ReceiveLoop) { IsBackground = true, Name = "virtio-net " + pci.Address };
            _receiver.Start();
        }

        public PciAddress Address => _pci.Address;
        public ReadOnlySpan<byte> MacAddress => _mac;
        public int Mtu => 1500;

        /// <summary>Whether frames arrive by interrupt (else the receive thread polls).</summary>
        public bool UsesInterrupts => _receive.Interrupt != null;

        /// <summary>Interrupts the receive queue has delivered.</summary>
        public long Interrupts => _receive.Interrupt?.Delivered ?? 0;

        public long FramesReceived => Interlocked.Read(ref _received);
        public long FramesSent => Interlocked.Read(ref _sent);

        /// <summary>Received frames the receiver failed on.</summary>
        public long ReceiveFailures => Interlocked.Read(ref _receiveFailures);

        /// <summary>Frames dropped because every transmit slot was still in use.</summary>
        public long TransmitRingFull => Interlocked.Read(ref _transmitFull);

        public void Start(IFrameReceiver receiver) => _frameReceiver = receiver;

        public bool Send(ReadOnlySpan<byte> frame)
        {
            if (frame.Length > BufferBytes - HeaderBytes)
                throw new ArgumentException("virtio-net: frame too large");
            lock (_transmitLock)
            {
                if (_disposed)
                    return false;
                while (_transmit.TryTakeUsed(out object token, out _))
                    _freeTransmit[_freeTransmitCount++] = (int)token;
                if (_freeTransmitCount == 0)
                {
                    Interlocked.Increment(ref _transmitFull);
                    return false;
                }
                int slot = _freeTransmit[--_freeTransmitCount];
                byte* buffer = _transmitMemory.Pointer + slot * BufferBytes;
                new Span<byte>(buffer, HeaderBytes).Clear();
                frame.CopyTo(new Span<byte>(buffer + HeaderBytes, frame.Length));
                Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[1];
                chain[0] = new Virtqueue.Buffer { Physical = _transmitMemory.Physical + (ulong)(slot * BufferBytes), Length = (uint)(HeaderBytes + frame.Length) };
                if (!_transmit.Add(chain, _transmitTokens[slot]))
                    throw new InvalidOperationException("virtio-net: the transmit queue is full");      // slots never outnumber descriptors
                _transmit.Notify();
                _sent++;
                return true;
            }
        }

        private void Post(int index)
        {
            Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[1];
            chain[0] = new Virtqueue.Buffer { Physical = _receiveMemory.Physical + (ulong)(index * BufferBytes), Length = BufferBytes, DeviceWrites = true };
            _receive.Add(chain, _receiveTokens[index]);
        }

        /// <summary>The receive thread: waits for the queue's line, then drains the used ring until it is empty.</summary>
        private void ReceiveLoop()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            InterruptLine line = _receive.Interrupt;
            while (!_disposed)
            {
                int handled = 0;
                IFrameReceiver receiver = _frameReceiver;
                while (_receive.TryTakeUsed(out object token, out uint written))
                {
                    int index = (int)token;
                    if (written > HeaderBytes && receiver != null)
                    {
                        try
                        {
                            receiver.Receive(new ReadOnlySpan<byte>(_receiveMemory.Pointer + index * BufferBytes + HeaderBytes, (int)written - HeaderBytes));
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref _receiveFailures);    // one bad frame must not end the thread
                        }
                    }
                    Post(index);
                    handled++;
                }
                if (handled != 0)
                {
                    receiver?.Flush();                  // waiters wake before the notify's exit to the device
                    _receive.Notify();
                    Interlocked.Add(ref _received, handled);
                    continue;                           // look again before sleeping: frames may have come meanwhile
                }
                if (line == null)
                    Thread.Sleep(PollMilliseconds);
                else if (line.Wait() < 0)
                    break;
            }
        }

        /// <summary>Resets the device, ends the receive thread, frees the DMA memory and the function.</summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _frameReceiver = null;
            lock (_transmitLock)
                _disposed = true;
            _transport.Reset();
            _receive.Interrupt?.Dispose();          // the receive thread's wait ends with -1
            _receiver.Join();
            _transmit.Interrupt?.Dispose();
            _receive.Dispose();
            _transmit.Dispose();
            _receiveMemory.Dispose();
            _transmitMemory.Dispose();
            _pci.Dispose();
        }
    }
}

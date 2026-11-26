using System;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Drivers.Virtio;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Drivers.Network
{
    /// <summary>
    /// virtio-net (virtio spec 5.1) over the modern PCI transport: receive queue 0 with a ring of posted buffers,
    /// whose interrupt sets <see cref="Received"/>; transmit queue 1 with one frame in flight, polled. Each buffer starts with the 12-byte virtio-net
    /// header (VERSION_1 layout), all zero here: no checksum offload, no segmentation.
    /// </summary>
    internal sealed unsafe class VirtioNet
    {
        private const ushort DeviceType = 1;
        private const ulong FeatureMac = 1UL << 5;
        private const int HeaderBytes = 12;
        private const int BufferBytes = 2048;
        private const ushort ReceiveBuffers = 16;

        private readonly Virtqueue _receive;
        private readonly Virtqueue _transmit;
        private readonly byte* _receiveMemory;
        private readonly ulong _receivePhysical;
        private readonly byte* _transmitBuffer;
        private readonly ulong _transmitPhysical;
        private readonly System.Threading.Lock _lock = new System.Threading.Lock();

        public static VirtioNet Device { get; private set; }

        /// <summary>The station address.</summary>
        public byte[] Mac { get; } = new byte[6];

        /// <summary>Set when frames arrive (by the receive interrupt), and by anyone queueing work for the receiver.</summary>
        public Threading.KernelEvent Received { get; } = new Threading.KernelEvent(autoReset: true);

        /// <summary>Whether <see cref="Received"/> is driven by the device's interrupt; if not, receivers must poll.</summary>
        public bool ReceiveInterrupts => _receive.HasInterrupt;

        private VirtioNet(PciDevice pci)
        {
            var transport = new VirtioPciTransport(pci);
            ulong features = transport.Negotiate(FeatureMac);
            if ((features & FeatureMac) != 0)
            {
                for (int i = 0; i < 6; i++)
                    Mac[i] = transport.DeviceConfig[i];
            }
            else
            {
                Mac = new byte[] { 0x02, 0x00, 0x00, 0x00, 0x00, 0x01 };      // locally administered
            }
            _receive = transport.CreateQueue(0, ReceiveBuffers, Received.Set);
            _transmit = transport.CreateQueue(1, 16);

            ulong frames = (ulong)_receive.Size * BufferBytes / PhysicalMemory.FrameSize;
            _receivePhysical = PhysicalMemory.AllocateContiguous(frames, PhysicalMemory.FrameSize);
            _receiveMemory = (byte*)PhysicalMemory.ToVirtual(_receivePhysical);
            for (ushort i = 0; i < _receive.Size; i++)
                _receive.Post(i, _receivePhysical + (ulong)i * BufferBytes, BufferBytes, deviceWrites: true);
            _transmitPhysical = PhysicalMemory.AllocateZeroedFrame();
            _transmitBuffer = (byte*)PhysicalMemory.ToVirtual(_transmitPhysical);
            transport.Start();
            _receive.Notify();
        }

        /// <summary>Starts the driver for the first virtio-net device, if there is one.</summary>
        public static void Probe()
        {
            foreach (PciDevice pci in PciBus.Devices)
            {
                if (pci.VendorId != VirtioPciTransport.VendorId || pci.DeviceId != VirtioPciTransport.ModernDeviceIdBase + DeviceType
                    || !pci.TryClaim("virtio-net"))
                    continue;
                Device = new VirtioNet(pci);
                Log.Write("virtio-net: ");
                Log.Write(pci.ToString());
                Log.Write(", MAC ");
                for (int i = 0; i < 6; i++)
                {
                    if (i != 0)
                        Log.WriteChar(':');
                    Log.WriteChar("0123456789abcdef"[Device.Mac[i] >> 4]);
                    Log.WriteChar("0123456789abcdef"[Device.Mac[i] & 0xF]);
                }
                Log.WriteChar('\n');
                return;
            }
        }

        /// <summary>Sends one Ethernet frame (without FCS) and waits until the device has taken it.</summary>
        public void Send(ReadOnlySpan<byte> frame)
        {
            if (frame.Length > BufferBytes - HeaderBytes)
                throw new ArgumentException("virtio-net: frame too large");
            lock (_lock)
            {
                new Span<byte>(_transmitBuffer, HeaderBytes).Clear();
                frame.CopyTo(new Span<byte>(_transmitBuffer + HeaderBytes, frame.Length));
                Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[1];
                chain[0] = new Virtqueue.Buffer { Physical = _transmitPhysical, Length = (uint)(HeaderBytes + frame.Length) };
                _transmit.Submit(chain);
            }
        }

        /// <summary>Copies the next received frame into <paramref name="destination"/>; 0 if none is waiting.</summary>
        public int TryReceive(Span<byte> destination)
        {
            lock (_lock)
            {
                while (_receive.TryTakeUsed(out ushort descriptor, out uint written))
                {
                    int length = written > HeaderBytes ? (int)Math.Min(written - HeaderBytes, (uint)destination.Length) : 0;
                    new ReadOnlySpan<byte>(_receiveMemory + descriptor * BufferBytes + HeaderBytes, length).CopyTo(destination);
                    _receive.Post(descriptor, _receivePhysical + (ulong)descriptor * BufferBytes, BufferBytes, deviceWrites: true);
                    _receive.Notify();
                    if (length != 0)
                        return length;
                }
                return 0;
            }
        }
    }
}

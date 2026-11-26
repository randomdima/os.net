using System;
using System.Threading;
using OsNet.Kernel.Drivers.Pci;

namespace OsNet.Kernel.Drivers.Virtio
{
    /// <summary>
    /// The virtio 1.x PCI transport (virtio spec 4.1, "modern" devices): configuration structures located through
    /// vendor-specific PCI capabilities, device initialisation (3.1.1), feature negotiation and queue setup.
    /// </summary>
    internal sealed unsafe class VirtioPciTransport
    {
        public const ushort VendorId = 0x1AF4;
        /// <summary>Modern device IDs are 0x1040 plus the virtio device type (5.x).</summary>
        public const ushort ModernDeviceIdBase = 0x1040;

        private const byte CapabilityVendorSpecific = 0x09;
        private const byte ConfigCommon = 1;
        private const byte ConfigNotify = 2;
        private const byte ConfigIsr = 3;
        private const byte ConfigDevice = 4;

        private const byte StatusAcknowledge = 1;
        private const byte StatusDriver = 2;
        private const byte StatusDriverOk = 4;
        private const byte StatusFeaturesOk = 8;
        private const byte StatusFailed = 0x80;

        /// <summary>VIRTIO_F_VERSION_1: the device follows the 1.x spec (required for modern devices).</summary>
        public const ulong FeatureVersion1 = 1UL << 32;

        private readonly PciDevice _pci;
        private readonly byte* _common;
        private readonly byte* _notify;
        private readonly uint _notifyMultiplier;
        private MsiX _msix;
        private bool _msixUnavailable;
        private int _nextMsixEntry;

        public VirtioPciTransport(PciDevice pci)
        {
            _pci = pci;
            pci.EnableMemoryAndBusMaster();
            for (int capability = pci.NextCapability(CapabilityVendorSpecific); capability != 0;
                 capability = pci.NextCapability(CapabilityVendorSpecific, capability))
            {
                byte type = pci.ReadByte(capability + 3);
                byte bar = pci.ReadByte(capability + 4);
                uint offset = pci.ReadDword(capability + 8);
                uint length = pci.ReadDword(capability + 12);
                byte* mapped = type is ConfigCommon or ConfigNotify or ConfigIsr or ConfigDevice ? pci.MapBar(bar, offset, length) : null;
                switch (type)
                {
                    case ConfigCommon when _common == null:
                        _common = mapped;
                        break;
                    case ConfigNotify when _notify == null:
                        _notify = mapped;
                        _notifyMultiplier = pci.ReadDword(capability + 16);
                        break;
                    case ConfigDevice when DeviceConfig == null:
                        DeviceConfig = mapped;
                        break;
                }
            }
            if (_common == null || _notify == null)
                throw new InvalidOperationException("virtio: device lacks the common or notify configuration structure");
        }

        /// <summary>The device-specific configuration structure (e.g. virtio-blk's capacity).</summary>
        public byte* DeviceConfig { get; }

        // Common configuration structure (virtio spec 4.1.4.3), accessed volatile: it is device memory.
        private const int DeviceFeatureSelect = 0;
        private const int DeviceFeature = 4;
        private const int DriverFeatureSelect = 8;
        private const int DriverFeature = 12;
        private const int DeviceStatus = 20;
        private const int QueueSelect = 22;
        private const int QueueSize = 24;
        private const int QueueMsixVector = 26;
        private const ushort NoVector = 0xFFFF;
        private const int QueueEnable = 28;
        private const int QueueNotifyOffset = 30;
        private const int QueueDescriptors = 32;
        private const int QueueDriverArea = 40;
        private const int QueueDeviceArea = 48;

        private byte Read8(int offset) => Volatile.Read(ref *(_common + offset));
        private ushort Read16(int offset) => Volatile.Read(ref *(ushort*)(_common + offset));
        private uint Read32(int offset) => Volatile.Read(ref *(uint*)(_common + offset));
        private void Write8(int offset, byte value) => Volatile.Write(ref *(_common + offset), value);
        private void Write16(int offset, ushort value) => Volatile.Write(ref *(ushort*)(_common + offset), value);
        private void Write32(int offset, uint value) => Volatile.Write(ref *(uint*)(_common + offset), value);
        private void Write64(int offset, ulong value)
        {
            Write32(offset, (uint)value);
            Write32(offset + 4, (uint)(value >> 32));
        }

        /// <summary>
        /// Resets the device, acknowledges it, and accepts the subset of <paramref name="wanted"/> it offers
        /// (VERSION_1 is always required). Returns the accepted features.
        /// </summary>
        public ulong Negotiate(ulong wanted)
        {
            Write8(DeviceStatus, 0);
            while (Read8(DeviceStatus) != 0)
                Arch.X64.Cpu.Pause();
            Write8(DeviceStatus, StatusAcknowledge);
            Write8(DeviceStatus, StatusAcknowledge | StatusDriver);

            Write32(DeviceFeatureSelect, 0);
            ulong offered = Read32(DeviceFeature);
            Write32(DeviceFeatureSelect, 1);
            offered |= (ulong)Read32(DeviceFeature) << 32;
            ulong accepted = offered & (wanted | FeatureVersion1);
            if ((accepted & FeatureVersion1) == 0)
                Fail("device does not offer VIRTIO_F_VERSION_1");

            Write32(DriverFeatureSelect, 0);
            Write32(DriverFeature, (uint)accepted);
            Write32(DriverFeatureSelect, 1);
            Write32(DriverFeature, (uint)(accepted >> 32));
            Write8(DeviceStatus, (byte)(Read8(DeviceStatus) | StatusFeaturesOk));
            if ((Read8(DeviceStatus) & StatusFeaturesOk) == 0)
                Fail("device rejected the negotiated features");
            return accepted;
        }

        /// <summary>
        /// Sets up queue <paramref name="index"/> with at most <paramref name="maxSize"/> entries. With
        /// <paramref name="onInterrupt"/>, the device signals used buffers through an MSI-X vector that runs it (in
        /// interrupt context), if the device and the table allow; <see cref="Virtqueue.HasInterrupt"/> tells.
        /// </summary>
        public Virtqueue CreateQueue(ushort index, ushort maxSize, Action onInterrupt = null)
        {
            Write16(QueueSelect, index);
            ushort size = Read16(QueueSize);
            if (size == 0)
                Fail("queue does not exist");
            if (size > maxSize)
                size = maxSize;
            Write16(QueueSize, size);
            var queue = new Virtqueue(size, (ushort*)(_notify + Read16(QueueNotifyOffset) * _notifyMultiplier), index);
            Write64(QueueDescriptors, queue.DescriptorsPhysical);
            Write64(QueueDriverArea, queue.AvailablePhysical);
            Write64(QueueDeviceArea, queue.UsedPhysical);
            if (onInterrupt != null)
                queue.HasInterrupt = RouteInterrupt(onInterrupt);
            Write16(QueueEnable, 1);
            return queue;
        }

        /// <summary>Gives the selected queue its own MSI-X entry and vector; false if that is not possible.</summary>
        private bool RouteInterrupt(Action onInterrupt)
        {
            if (_msix == null && !_msixUnavailable)
            {
                _msix = MsiX.TryEnable(_pci);
                _msixUnavailable = _msix == null;
            }
            if (_msix == null || _nextMsixEntry >= _msix.TableSize)
                return false;
            Arch.X64.InterruptLine line = Arch.X64.DeviceInterrupts.Allocate(onInterrupt);
            if (line == null)
                return false;
            ushort entry = (ushort)_nextMsixEntry++;
            _msix.Route(entry, line.Vector);
            Write16(QueueMsixVector, entry);
            if (Read16(QueueMsixVector) == entry)
                return true;
            Write16(QueueMsixVector, NoVector);          // the device could not allocate it
            _msix.Mask(entry);
            line.Close();
            return false;
        }

        /// <summary>Initialisation is complete: the device may start using its queues.</summary>
        public void Start() => Write8(DeviceStatus, (byte)(Read8(DeviceStatus) | StatusDriverOk));

        private void Fail(string reason)
        {
            Write8(DeviceStatus, (byte)(Read8(DeviceStatus) | StatusFailed));
            throw new InvalidOperationException("virtio " + _pci.ToString() + ": " + reason);
        }
    }
}

using System;
using System.Collections.Generic;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// The virtio 1.x PCI transport (virtio spec 4.1, "modern" devices) over a <see cref="PciFunction"/>: configuration
    /// structures located through vendor-specific capabilities, device initialisation (3.1.1), feature negotiation, and
    /// queues that each come with their interrupt line.
    /// </summary>
    public sealed class VirtioPciTransport
    {
        public const ushort VendorId = 0x1AF4;
        /// <summary>Modern device IDs are 0x1040 plus the virtio device type (5.x).</summary>
        public const ushort ModernDeviceIdBase = 0x1040;
        /// <summary>VIRTIO_F_VERSION_1: the device follows the 1.x spec (required for modern devices).</summary>
        public const ulong FeatureVersion1 = 1UL << 32;

        private const byte CapabilityVendorSpecific = 0x09;
        private const byte ConfigCommon = 1;
        private const byte ConfigNotify = 2;
        private const byte ConfigDevice = 4;
        private const byte ConfigSharedMemory = 8;

        private const byte StatusAcknowledge = 1;
        private const byte StatusDriver = 2;
        private const byte StatusDriverOk = 4;
        private const byte StatusFeaturesOk = 8;
        private const byte StatusFailed = 0x80;

        // Common configuration structure (virtio spec 4.1.4.3).
        private const uint DeviceFeatureSelect = 0;
        private const uint DeviceFeature = 4;
        private const uint DriverFeatureSelect = 8;
        private const uint DriverFeature = 12;
        private const uint ConfigMsixVector = 16;
        private const uint DeviceStatus = 20;
        private const uint QueueSelect = 22;
        private const uint QueueSize = 24;
        private const uint QueueMsixVector = 26;
        private const uint QueueEnable = 28;
        private const uint QueueNotifyOffset = 30;
        private const uint QueueDescriptors = 32;
        private const uint QueueDriverArea = 40;
        private const uint QueueDeviceArea = 48;
        private const ushort NoVector = 0xFFFF;

        private readonly PciFunction _pci;
        private readonly MmioRegion _common;
        private readonly MmioRegion _notify;
        private readonly uint _notifyMultiplier;
        private readonly List<VirtioSharedMemory> _sharedMemory = new List<VirtioSharedMemory>();
        private int _nextMsixEntry;

        public VirtioPciTransport(PciFunction pci)
        {
            _pci = pci;
            pci.EnableMemory();
            for (int capability = pci.NextCapability(CapabilityVendorSpecific); capability != 0;
                 capability = pci.NextCapability(CapabilityVendorSpecific, capability))
            {
                byte type = pci.Read8(capability + 3);
                byte bar = pci.Read8(capability + 4);
                uint offset = pci.Read32(capability + 8);
                uint length = pci.Read32(capability + 12);
                switch (type)
                {
                    case ConfigCommon when _common == null:
                        _common = pci.MapBar(bar, offset, length);
                        break;
                    case ConfigNotify when _notify == null:
                        _notify = pci.MapBar(bar, offset, length);
                        _notifyMultiplier = pci.Read32(capability + 16);
                        break;
                    case ConfigDevice when DeviceConfig == null:
                        DeviceConfig = pci.MapBar(bar, offset, length);
                        break;
                    case ConfigSharedMemory:            // struct virtio_pci_cap64 (4.1.4.7): the high halves follow
                        _sharedMemory.Add(new VirtioSharedMemory(pci.Read8(capability + 5), bar,
                            offset | (ulong)pci.Read32(capability + 16) << 32, length | (ulong)pci.Read32(capability + 20) << 32));
                        break;
                }
            }
            if (_common == null || _notify == null)
                throw new InvalidOperationException("virtio " + pci.Address + ": no common or notify configuration structure");
        }

        /// <summary>The device-specific configuration structure (e.g. virtio-blk's capacity).</summary>
        public MmioRegion DeviceConfig { get; }

        /// <summary>The device's shared memory regions (virtio spec 2.10), as its capabilities describe them.</summary>
        public IReadOnlyList<VirtioSharedMemory> SharedMemory => _sharedMemory;

        /// <summary>Shared memory region <paramref name="id"/>, if the device has one.</summary>
        public VirtioSharedMemory? FindSharedMemory(byte id)
        {
            foreach (VirtioSharedMemory region in _sharedMemory)
            {
                if (region.Id == id)
                    return region;
            }
            return null;
        }

        /// <summary>Maps all of <paramref name="region"/>; null if the nucleus refuses (not inside its BAR).</summary>
        public DeviceMemory Map(VirtioSharedMemory region, MemoryCaching caching) => _pci.MapMemory(region.Bar, region.Offset, region.Length, caching);

        /// <summary>
        /// Resets the device, acknowledges it, and accepts the subset of <paramref name="wanted"/> it offers
        /// (VERSION_1 is always required). Returns the accepted features.
        /// </summary>
        public ulong Negotiate(ulong wanted)
        {
            Reset();
            _pci.EnableBusMaster();
            _common.Write8(DeviceStatus, StatusAcknowledge);
            _common.Write8(DeviceStatus, StatusAcknowledge | StatusDriver);

            _common.Write32(DeviceFeatureSelect, 0);
            ulong offered = _common.Read32(DeviceFeature);
            _common.Write32(DeviceFeatureSelect, 1);
            offered |= (ulong)_common.Read32(DeviceFeature) << 32;
            ulong accepted = offered & (wanted | FeatureVersion1);
            if ((accepted & FeatureVersion1) == 0)
                Fail("device does not offer VIRTIO_F_VERSION_1");

            _common.Write32(DriverFeatureSelect, 0);
            _common.Write32(DriverFeature, (uint)accepted);
            _common.Write32(DriverFeatureSelect, 1);
            _common.Write32(DriverFeature, (uint)(accepted >> 32));
            _common.Write8(DeviceStatus, (byte)(_common.Read8(DeviceStatus) | StatusFeaturesOk));
            if ((_common.Read8(DeviceStatus) & StatusFeaturesOk) == 0)
                Fail("device rejected the negotiated features");
            return accepted;
        }

        /// <summary>
        /// Sets up queue <paramref name="index"/> with at most <paramref name="maxSize"/> entries, and its interrupt line:
        /// an MSI-X entry of its own when the device and the nucleus allow, else none (<see cref="Virtqueue.Interrupt"/> is
        /// null, and the driver polls).
        /// </summary>
        /// <param name="interrupt">False for a queue reclaimed lazily, which needs no line (and spends no MSI-X entry).</param>
        public Virtqueue CreateQueue(ushort index, ushort maxSize, bool interrupt = true)
        {
            _common.Write16(QueueSelect, index);
            ushort size = _common.Read16(QueueSize);
            if (size == 0)
                Fail("queue " + index + " does not exist");
            size = (ushort)Math.Min(size, (int)maxSize);
            _common.Write16(QueueSize, size);
            uint notifyOffset = _common.Read16(QueueNotifyOffset) * _notifyMultiplier;
            var queue = new Virtqueue(size, index, _notify, notifyOffset);
            _common.Write64(QueueDescriptors, queue.DescriptorsPhysical);
            _common.Write64(QueueDriverArea, queue.AvailablePhysical);
            _common.Write64(QueueDeviceArea, queue.UsedPhysical);
            if (interrupt)
                queue.Interrupt = RouteInterrupt(QueueMsixVector);
            _common.Write16(QueueEnable, 1);
            return queue;
        }

        /// <summary>
        /// The line the device signals configuration changes on (virtio spec 4.1.5.1.2), with an MSI-X entry of its own;
        /// null without one (the driver polls its configuration). Call before <see cref="Start"/>.
        /// </summary>
        public InterruptLine RouteConfigInterrupt() => RouteInterrupt(ConfigMsixVector);

        /// <param name="vectorRegister">The common-configuration field naming the entry: the selected queue's, or the configuration's.</param>
        private InterruptLine RouteInterrupt(uint vectorRegister)
        {
            ushort entry = (ushort)_nextMsixEntry;
            InterruptLine line = _pci.OpenMsiX(entry);
            if (line == null)
                return null;
            _nextMsixEntry++;
            _common.Write16(vectorRegister, entry);
            if (_common.Read16(vectorRegister) == entry)
                return line;
            _common.Write16(vectorRegister, NoVector);          // the device could not allocate it
            line.Dispose();
            return null;
        }

        /// <summary>Initialisation is complete: the device may start using its queues.</summary>
        public void Start() => _common.Write8(DeviceStatus, (byte)(_common.Read8(DeviceStatus) | StatusDriverOk));

        /// <summary>Resets the device: it stops using its queues, so their memory can be freed.</summary>
        /// <exception cref="InvalidOperationException">The device did not finish its reset within a second.</exception>
        public void Reset()
        {
            _common.Write8(DeviceStatus, 0);
            long deadline = Environment.TickCount64 + 1000;
            while (_common.Read8(DeviceStatus) != 0)
            {
                if (Environment.TickCount64 > deadline)
                    throw new InvalidOperationException("virtio: the device did not reset");
                System.Threading.Thread.SpinWait(16);
            }
        }

        private void Fail(string reason)
        {
            _common.Write8(DeviceStatus, (byte)(_common.Read8(DeviceStatus) | StatusFailed));
            throw new InvalidOperationException("virtio " + _pci.Address + ": " + reason);
        }
    }

    /// <summary>A shared memory region: memory of the device's (the host's, for a virtual one) the driver maps through a BAR.</summary>
    public readonly record struct VirtioSharedMemory(byte Id, int Bar, ulong Offset, ulong Length);
}

using System;
using System.Collections.Generic;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Drivers.Virtio;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Drivers.Storage
{
    /// <summary>
    /// virtio-blk (virtio spec 5.2) over the modern PCI transport: one request queue, one request in flight, the
    /// requesting thread sleeping until the completion interrupt. Data goes through a bounce page, so callers'
    /// buffers need not be physically contiguous.
    /// </summary>
    internal sealed unsafe class VirtioBlock : IBlockDevice
    {
        private const ushort DeviceType = 2;
        private const uint RequestIn = 0;
        private const uint RequestOut = 1;
        private const byte StatusOk = 0;
        private const int BounceBytes = (int)PhysicalMemory.FrameSize;

        private static readonly List<VirtioBlock> s_devices = new List<VirtioBlock>();

        private readonly Virtqueue _queue;
        private readonly System.Threading.Lock _lock = new System.Threading.Lock();
        private readonly ulong _requestPhysical;     // header (16 bytes), then the status byte
        private readonly byte* _request;
        private readonly ulong _bouncePhysical;
        private readonly byte* _bounce;

        private VirtioBlock(PciDevice pci)
        {
            var transport = new VirtioPciTransport(pci);
            transport.Negotiate(0);
            var completion = new Threading.KernelEvent(autoReset: true);
            _queue = transport.CreateQueue(0, 16, completion.Set);
            _queue.Completion = completion;
            SectorCount = *(ulong*)transport.DeviceConfig;          // capacity, in 512-byte sectors
            _requestPhysical = PhysicalMemory.AllocateZeroedFrame();
            _request = (byte*)PhysicalMemory.ToVirtual(_requestPhysical);
            _bouncePhysical = PhysicalMemory.AllocateZeroedFrame();
            _bounce = (byte*)PhysicalMemory.ToVirtual(_bouncePhysical);
            transport.Start();
        }

        public static IReadOnlyList<VirtioBlock> Devices => s_devices;

        /// <summary>Starts a driver for every virtio-blk device on the PCI bus.</summary>
        public static void Probe()
        {
            foreach (PciDevice pci in PciBus.Devices)
            {
                if (pci.VendorId != VirtioPciTransport.VendorId || pci.DeviceId != VirtioPciTransport.ModernDeviceIdBase + DeviceType)
                    continue;
                var disk = new VirtioBlock(pci);
                s_devices.Add(disk);
                Log.Write("virtio-blk: ");
                Log.Write(pci.ToString());
                Log.Write(", ");
                Log.WriteDecimal(disk.SectorCount * 512 / (1024 * 1024));
                Log.WriteLine(" MiB");
            }
        }

        /// <summary>Whether completions arrive by interrupt (else the requester spins on the used ring).</summary>
        public bool UsesInterrupts => _queue.HasInterrupt;

        public int SectorSize => 512;
        public ulong SectorCount { get; }

        public void Read(ulong sector, Span<byte> destination)
        {
            CheckRange(sector, destination.Length);
            lock (_lock)
            {
                for (int done = 0; done < destination.Length; done += BounceBytes)
                {
                    int chunk = Math.Min(BounceBytes, destination.Length - done);
                    Transfer(RequestIn, sector + (ulong)(done / 512), chunk);
                    new ReadOnlySpan<byte>(_bounce, chunk).CopyTo(destination.Slice(done));
                }
            }
        }

        public void Write(ulong sector, ReadOnlySpan<byte> source)
        {
            CheckRange(sector, source.Length);
            lock (_lock)
            {
                for (int done = 0; done < source.Length; done += BounceBytes)
                {
                    int chunk = Math.Min(BounceBytes, source.Length - done);
                    source.Slice(done, chunk).CopyTo(new Span<byte>(_bounce, chunk));
                    Transfer(RequestOut, sector + (ulong)(done / 512), chunk);
                }
            }
        }

        private void CheckRange(ulong sector, int bytes)
        {
            if (bytes % 512 != 0)
                throw new ArgumentException("virtio-blk: transfers are whole sectors");
            if (sector + (ulong)(bytes / 512) > SectorCount)
                throw new ArgumentOutOfRangeException(nameof(sector), "virtio-blk: beyond the end of the disk");
        }

        /// <summary>One request: header (type, sector), the bounce page's first <paramref name="bytes"/>, status.</summary>
        private void Transfer(uint type, ulong sector, int bytes)
        {
            *(uint*)_request = type;
            *(uint*)(_request + 4) = 0;
            *(ulong*)(_request + 8) = sector;
            _request[16] = 0xFF;
            Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[3];
            chain[0] = new Virtqueue.Buffer { Physical = _requestPhysical, Length = 16 };
            chain[1] = new Virtqueue.Buffer { Physical = _bouncePhysical, Length = (uint)bytes, DeviceWrites = type == RequestIn };
            chain[2] = new Virtqueue.Buffer { Physical = _requestPhysical + 16, Length = 1, DeviceWrites = true };
            _queue.Submit(chain);
            if (_request[16] != StatusOk)
                throw new System.IO.IOException("virtio-blk: request failed with status " + _request[16]);
        }
    }
}

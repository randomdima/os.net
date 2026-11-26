using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Devices;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Pci;
using OsNet.Drivers.Virtio;
using OsNet.Storage;

namespace OsNet.Host
{
    /// <summary>
    /// The host's own checks of its drivers, run once it has started when the kernel command line has <c>test</c>
    /// (<c>make test</c>): each verdict goes to the nucleus's test run, which waits for them.
    /// </summary>
    internal sealed class SelfTestService(IServiceProvider services, ILogger<SelfTestService> logger) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(async () =>
        {
            await Check("host.pci_drivers_matched", PciDriversMatched);
            await Check("host.virtio_blk_reads_writes", VirtioBlockReadsAndWrites);
            await Check("host.virtio_blk_requests_in_flight", VirtioBlockRequestsInFlight);
            await Check("host.virtio_blk_async", VirtioBlockAsync);
            await Check("host.interrupt_line_waits", InterruptLineWaits);
            await Check("host.disk_mounted", DiskMounted);
            Nucleus.TestsDone();
        }, stoppingToken);

        private async Task Check(string name, Func<Task<bool>> test)
        {
            bool passed;
            try
            {
                passed = await test();
            }
            catch (Exception e)
            {
                logger.LogError(e, "{Test} failed", name);
                passed = false;
            }
            Nucleus.TestResult(name, passed);
        }

        private IBlockDevice Disk => services.GetRequiredKeyedService<IBlockDevice>("disk0");

        /// <summary>The enumerator found the disk and gave it to virtio-blk; virtio-net, the nucleus's, has no host driver.</summary>
        private Task<bool> PciDriversMatched()
        {
            var devices = services.GetRequiredService<PciDeviceList>().Devices;
            bool disk = devices.Any(d => d.Function.VendorId == 0x1AF4 && d.Function.DeviceId == 0x1042 && d.Name == "disk0" && d.Driver == "virtio-blk");
            bool net = devices.Any(d => d.Function.DeviceId == 0x1041 && d.Driver == null);
            bool bridge = devices.Any(d => d.Function.VendorId == 0x8086 && d.Function.DeviceId == 0x29C0);
            return Task.FromResult(disk && net && bridge);
        }

        /// <summary>The test disk's FAT boot sector, then a multi-page write and read-back of its last sectors.</summary>
        private Task<bool> VirtioBlockReadsAndWrites()
        {
            IBlockDevice disk = Disk;
            var boot = new byte[512];
            disk.Read(0, boot);
            bool signature = boot[510] == 0x55 && boot[511] == 0xAA && boot[3] == (byte)'m' && boot[4] == (byte)'k' && boot[5] == (byte)'f';
            var pattern = new byte[3 * 4096];
            for (int i = 0; i < pattern.Length; i++)
                pattern[i] = (byte)(i * 7);
            ulong last = disk.SectorCount - (ulong)(pattern.Length / 512);
            disk.Write(last, pattern);
            var back = new byte[pattern.Length];
            disk.Read(last, back);
            return Task.FromResult(disk.SectorCount == 128UL * 1024 * 1024 / 512 && signature && back.AsSpan().SequenceEqual(pattern));
        }

        /// <summary>A large transfer goes out as several requests at once, completed by MSI-X interrupts.</summary>
        private Task<bool> VirtioBlockRequestsInFlight()
        {
            var disk = (VirtioBlock)Disk;
            long interrupts = disk.Interrupts;
            var data = new byte[1024 * 1024];
            disk.Read(0, data);
            var again = new byte[512];
            disk.Read(2047, again);
            return Task.FromResult(disk.UsesInterrupts && disk.Interrupts > interrupts && disk.MaxInFlight > 1
                && again.AsSpan().SequenceEqual(data.AsSpan(2047 * 512, 512)));
        }

        /// <summary>Awaited reads, several at once, see what synchronous reads see.</summary>
        private async Task<bool> VirtioBlockAsync()
        {
            IBlockDevice disk = Disk;
            var expected = new byte[8 * 4096];
            disk.Read(64, expected);
            var buffers = Enumerable.Range(0, 8).Select(_ => new byte[4096]).ToArray();
            await Task.WhenAll(buffers.Select((buffer, i) => disk.ReadAsync(64 + (ulong)i * 8, buffer).AsTask()));
            return buffers.Select((buffer, i) => buffer.AsSpan().SequenceEqual(expected.AsSpan(i * 4096, 4096))).All(same => same);
        }

        /// <summary>A line through the real vector path: a blocking wait, an awaited one, and closing ending a wait.</summary>
        private async Task<bool> InterruptLineWaits()
        {
            using InterruptLine blocking = InterruptLine.Software();
            blocking.Raise();
            bool waited = blocking.Wait(1000) == 1 && blocking.Wait(10) == 0;

            InterruptLine awaited = InterruptLine.Software();
            ValueTask<int> pending = awaited.WaitAsync();
            bool notYet = !pending.IsCompleted;
            awaited.Raise();
            bool completed = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5)) >= 1;
            ValueTask<int> abandoned = awaited.WaitAsync();
            awaited.Dispose();
            bool closed;
            try
            {
                await abandoned.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                closed = false;
            }
            catch (System.IO.IOException)
            {
                closed = true;
            }
            return waited && notYet && completed && closed;
        }

        private Task<bool> DiskMounted()
            => Task.FromResult(services.GetRequiredService<Vfs>().Resolve("/disk/readme.txt", out _) is { Length: 52 });
    }
}

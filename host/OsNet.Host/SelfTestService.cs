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
using OsNet.Network;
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
            await Check("host.net_dhcp", DhcpConfiguredAddress);
            await Check("host.net_ping", PingsGatewayAndLoopback);
            await Check("host.net_dns", DnsResolves);
            await Check("host.virtio_net_interrupts", VirtioNetUsesInterrupts);
            await Check("host.app_releases_descriptors", AppReleasesDescriptors);
            await Check("host.apps_share_services", AppsShareServices);
            await Check("host.app_crash_contained", AppCrashContained);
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

        private Apps.AppManager AppManager => services.GetRequiredService<Apps.AppManager>();

        /// <summary>
        /// apps/Leaky opens files and sockets, ignores the stop request and blocks on a socket: stopping it closes all of them,
        /// which wakes it, and its listener's port can be bound again.
        /// </summary>
        private async Task<bool> AppReleasesDescriptors()
        {
            OsNet.Apps.IRunningApp app = AppManager.Start("leaky");
            for (int i = 0; i < 600 && app.OpenDescriptors < 6; i++)
                await Task.Delay(100);
            int held = app.OpenDescriptors;
            int exitCode = await app.StopAsync();
            int left = app.OpenDescriptors;
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 7777);
            listener.Start();
            bool unloaded = await Unloaded(app);
            logger.LogInformation("leaky held {Held} descriptors, {Left} left after stop (exit code {ExitCode}); port 7777 bound again; unloaded: {Unloaded}",
                held, left, exitCode, unloaded);
            return held >= 6 && left == 0 && unloaded;
        }

        /// <summary>Whether <paramref name="app"/>'s load context is reclaimed within half a minute of its stop.</summary>
        private static async Task<bool> Unloaded(OsNet.Apps.IRunningApp app)
        {
            for (int i = 0; i < 300 && app.State != OsNet.Apps.AppState.Unloaded; i++)
                await Task.Delay(100);
            return app.State == OsNet.Apps.AppState.Unloaded;
        }

        /// <summary>
        /// apps/GreetServer exports a greeter; apps/GreetClient imports it, exchanges objects by reference, then keeps calling
        /// while the server stops: its calls fail with ServiceRevokedException and it carries on to exit 0.
        /// </summary>
        private async Task<bool> AppsShareServices()
        {
            Apps.AppManager apps = AppManager;
            OsNet.Apps.IRunningApp server = apps.Start("greetserver");
            for (int i = 0; i < 600 && !apps.Exports.Exported().Any(export => export.Name == "greeter"); i++)
                await Task.Delay(100);
            int direct = apps.Run("greetclient");
            OsNet.Apps.IRunningApp watcher = apps.Start("greetclient watch");
            await Task.Delay(3000);
            int serverExit = await server.StopAsync();
            int watcherExit = await watcher.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            bool unloaded = await Unloaded(server) && await Unloaded(watcher);
            logger.LogInformation("greetclient {Direct}, watching {Watcher}; greetserver stopped with {Server}; both unloaded: {Unloaded}",
                direct, watcherExit, serverExit, unloaded);
            return direct == 0 && watcherExit == 0 && serverExit == 0 && unloaded && !apps.Exports.Exported().Any(export => export.Name == "greeter");
        }

        /// <summary>An exception nothing handles on one of an app's threads ends that app with 255; the host carries on.</summary>
        private Task<bool> AppCrashContained()
        {
            int thread = AppManager.Run("fault thread");
            int pool = AppManager.Run("fault pool");
            return Task.FromResult(thread == OsNet.Apps.IAppManager.Crashed && pool == OsNet.Apps.IAppManager.Crashed && AppManager.Run("hello") == 0);
        }

        /// <summary>The enumerator found the disk and the network interface and gave them to their virtio drivers.</summary>
        private Task<bool> PciDriversMatched()
        {
            var devices = services.GetRequiredService<PciDeviceList>().Devices;
            bool disk = devices.Any(d => d.Function.VendorId == 0x1AF4 && d.Function.DeviceId == 0x1042 && d.Name == "disk0" && d.Driver == "virtio-blk");
            bool net = devices.Any(d => d.Function.DeviceId == 0x1041 && d.Name == "net0" && d.Driver == "virtio-net");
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

        private NetworkStack Network => services.GetRequiredService<NetworkStack>();

        /// <summary>QEMU's user-mode network hands out 10.0.2.15/24 with gateway 10.0.2.2 (the test host waits for DHCP).</summary>
        private Task<bool> DhcpConfiguredAddress()
            => Task.FromResult(Network.Address == 0x0A00_020F && Network.Gateway == 0x0A00_0202 && Network.SubnetMask == 0xFFFF_FF00);

        /// <summary>
        /// The gateway answers (ARP resolved, ICMP answered), also after the receive thread has run on its own for a while;
        /// loopback answers within the stack. QEMU's user-mode network never pings us, so answering is not tested here.
        /// </summary>
        private async Task<bool> PingsGatewayAndLoopback()
        {
            bool first = Network.Ping(0x0A00_0202, 1, 2000) >= 0;
            await Task.Delay(200);
            bool again = Network.Ping(0x0A00_0202, 2, 2000) >= 0;
            return first && again && Network.Ping(IPv4.Loopback, 3, 2000) >= 0;
        }

        /// <summary>A, multiple A, CNAME then A, NXDOMAIN, and the names resolved locally, from tools/echo-server.py's zone.</summary>
        private Task<bool> DnsResolves()
        {
            DnsResolver resolver = services.GetRequiredService<DnsResolver>();
            bool echo = resolver.Resolve("echo.osnet.test", out _, out uint[] addresses) == DnsResolver.Status.Success
                && addresses is [0x0A00_0202];
            bool multi = resolver.Resolve("multi.osnet.test", out _, out uint[] several) == DnsResolver.Status.Success
                && several is [_, 0xC000_0202];
            bool alias = resolver.Resolve("alias.osnet.test", out string canonical, out _) == DnsResolver.Status.Success
                && canonical == "echo.osnet.test";
            bool missing = resolver.Resolve("missing.osnet.test", out _, out _) == DnsResolver.Status.NoName;
            bool local = resolver.Resolve("localhost", out _, out uint[] loopback) == DnsResolver.Status.Success && loopback is [IPv4.Loopback];
            return Task.FromResult(echo && multi && alias && missing && local);
        }

        /// <summary>Frames arrive by MSI-X interrupt on the receive queue.</summary>
        private Task<bool> VirtioNetUsesInterrupts()
        {
            var nic = (VirtioNet)services.GetRequiredKeyedService<INetworkInterface>("net0");
            return Task.FromResult(nic.UsesInterrupts && nic.Interrupts > 0 && nic.FramesReceived > 0 && nic.ReceiveFailures == 0);
        }
    }
}

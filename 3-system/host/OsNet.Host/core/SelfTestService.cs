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
    /// (<c>dotnet build -t:Kernel</c>): each verdict goes to the nucleus's test run, which waits for them.
    /// </summary>
    internal sealed partial class SelfTestService(IServiceProvider services, ILogger<SelfTestService> logger) : BackgroundService
    {
        private CancellationToken _stopping;

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(async () =>
        {
            _stopping = stoppingToken;
            await Check("host.pci_drivers_matched", PciDriversMatched);
            await Check("host.virtio_blk_reads_writes", VirtioBlockReadsAndWrites);
            await Check("host.virtio_blk_requests_in_flight", VirtioBlockRequestsInFlight);
            await Check("host.virtio_blk_async", VirtioBlockAsync);
            await Check("host.interrupt_line_waits", InterruptLineWaits);
            await Check("host.amd_definitions", AmdDefinitions);
            await Check("host.amd_pipelines", AmdPipelines);
            await Check("host.disk_mounted", DiskMounted);
            await Check("host.net_dhcp", DhcpConfiguredAddress);
            await Check("host.net_ping", PingsGatewayAndLoopback);
            await Check("host.net_dns", DnsResolves);
            await Check("host.net_interfaces", InterfacesListed);
            await Check("host.virtio_net_interrupts", VirtioNetUsesInterrupts);
            await Check("host.app_releases_descriptors", AppReleasesDescriptors);
            await Check("host.apps_share_services", AppsShareServices);
            await Check("host.app_crash_contained", AppCrashContained);
            await Check("host.app_output_captured", AppOutputCaptured);
            await Check("host.app_changes_announced", AppChangesAnnounced);
            await Check("host.app_json_unloads", AppJsonUnloads);
            await Check("host.app_load_contexts", AppLoadContexts);
            await Check("host.shell_session_streams", ShellSessionOverStreams);
            await Check("host.system_status", SystemStatusSampled);
            await Check("host.system_information", SystemInformationRead);
            await Check("host.app_metrics", AppMetricsCharged);
            await Check("host.status_history", StatusHistoryKept);
            await Check("host.settings_store", SettingsStoreKept);
            await Check("host.isolated_uses_service", IsolatedUsesService);
            await Check("host.isolated_contained", IsolatedContained);
            if (Gpu != null)
            {
                await Check("host.virtio_gpu_display", GpuDisplay);
                await Check("host.virtio_gpu_presents", GpuPresents);
                if (!Gpu.Has3D)                 // virgl answers these 2D mistakes differently (or not at all)
                    await Check("host.virtio_gpu_errors_reported", GpuErrorsReported);
                await Check("host.virtio_gpu_cursor", GpuCursor);
                if (Gpu.Has3D)
                {
                    await Check("host.virtio_gpu_capsets", GpuCapsets);
                    await Check("host.virtio_gpu_contexts", GpuContexts);
                    await Check("host.virtio_gpu_venus_round_trip", GpuVenusRoundTrip);
                    await Check("host.virtio_gpu_blobs", GpuBlobs);
                    await Check("host.virtio_gpu_fence_order", GpuFenceOrder);
                    await Check("host.virtio_gpu_3d_errors_reported", Gpu3DErrorsReported);
                }
                if (OsNet.Vulkan.FrontEnd.VulkanDriver.Current?.Backend != null)
                {
                    await Check("host.vulkan_compute_samples", VulkanComputeSamples);
                    await Check("host.vulkan_app_stop_releases", VulkanAppStopReleases);
                    await Check("host.vulkan_swapchain_app_stop", VulkanSwapchainAppStop);
                    await Check("host.vulkan_malformed_stream_is_device_loss", VulkanMalformedStreamIsDeviceLoss);
                    await Check("host.vulkan_ended_context_is_device_loss", VulkanEndedContextIsDeviceLoss);
                }
            }
            Nucleus.TestsDone();
        }, stoppingToken);

        /// <remarks>
        /// A check the host's stop overtakes gets no verdict: a test boot stops and restarts the host (ee.host_shell_scripted),
        /// whose checks then fail on its disposed container (Tech-Debt T18).
        /// </remarks>
        /// <summary>
        /// Whether the kernel command line's <c>tests=</c> leaves <paramref name="name"/> out with a <c>!PREFIX</c>, as it does
        /// the nucleus's own tests: a machine without virtio-blk (a RAM disk for <c>/disk</c>) leaves out its checks.
        /// </summary>
        private bool Excluded(string name)
        {
            string filter = services.GetService<Microsoft.Extensions.Configuration.IConfiguration>()?["tests"];
            if (string.IsNullOrEmpty(filter))
                return false;
            foreach (string prefix in filter.Split(','))
            {
                if (prefix.Length > 1 && prefix[0] == '!' && name.StartsWith(prefix.Substring(1), StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private async Task Check(string name, Func<Task<bool>> test)
        {
            if (_stopping.IsCancellationRequested || Excluded(name))
                return;
            bool passed;
            try
            {
                passed = await test();
            }
            catch (Exception e) when (_stopping.IsCancellationRequested)
            {
                logger.LogInformation("{Test} not judged: the host is stopping ({Message})", name, e.Message);
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "{Test} failed", name);
                passed = false;
            }
            if (!passed && _stopping.IsCancellationRequested)
            {
                logger.LogInformation("{Test} not judged: the host is stopping", name);
                return;
            }
            Nucleus.TestResult(name, passed);
        }

        private IBlockDevice Disk => services.GetRequiredKeyedService<IBlockDevice>("disk0");

        private Apps.AppManager AppManager => services.GetRequiredService<Apps.AppManager>();

        /// <summary>
        /// 2-runtime/contexts/tests/apps/Leaky opens files and sockets, ignores the stop request and blocks on a socket: stopping it closes all of them,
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

        /// <summary>
        /// An app started to capture its output (System-UI-Plan.md U5.1): what it prints is its own, forwarded too, and
        /// reaches neither the console nor another app; positions past the end wait for more.
        /// </summary>
        private async Task<bool> AppOutputCaptured()
        {
            var forwarded = new System.IO.StringWriter();
            OsNet.Apps.IRunningApp app = AppManager.Start("hello", new OsNet.Apps.AppStartOptions { CaptureOutput = true, OutputCapacity = 16, ForwardOutput = forwarded });
            int exitCode = await app.Completion;
            string kept = app.Output.Read(0);
            long written = app.Output.Written;
            bool waits = !app.Output.WaitForOutputAsync(written).IsCompleted && app.Output.WaitForOutputAsync(written - 1).IsCompleted;
            bool unloaded = await Unloaded(app);
            string all = forwarded.ToString();
            logger.LogInformation("hello's captured output: {Written} characters, the last {Kept} kept; forwarded {Forwarded} ({Text}); exit code {ExitCode}",
                written, kept.Length, all.Length, all.Replace("\n", "|"), exitCode);
            return exitCode == 0 && all.Contains("Hello from IL on os.net!") && all.Contains("42") && written == all.Length
                && kept.Length == Math.Min(16, written) && all.EndsWith(kept, StringComparison.Ordinal) && app.Output.Oldest == written - kept.Length
                && waits && unloaded;
        }

        /// <summary>An app that serialized its own type with System.Text.Json's default options still unloads (Tech-Debt R41).</summary>
        private async Task<bool> AppJsonUnloads()
        {
            OsNet.Apps.IRunningApp app = AppManager.Start("json", new OsNet.Apps.AppStartOptions { CaptureOutput = true });
            int exitCode = await app.Completion;
            bool unloaded = await Unloaded(app);
            logger.LogInformation("json: {Output}; exit code {ExitCode}; unloaded: {Unloaded}", app.Output.Read(0).Trim(), exitCode, unloaded);
            return exitCode == 0 && unloaded;
        }

        /// <summary>
        /// An app's own AssemblyLoadContext (Desktop-Plan.md DT3): 3-system/host/tests/apps/Nested loads a second copy of its
        /// private library by path, with statics of its own, the host's contracts shared and reflection in it, and unloads it;
        /// then the app unloads too.
        /// </summary>
        private async Task<bool> AppLoadContexts()
        {
            OsNet.Apps.IRunningApp app = AppManager.Start("nested", new OsNet.Apps.AppStartOptions { CaptureOutput = true });
            int exitCode = await app.Completion;
            bool unloaded = await Unloaded(app);
            logger.LogInformation("nested: exit code {ExitCode}; unloaded: {Unloaded}; {Output}", exitCode, unloaded, app.Output.Read(0).Trim());
            return exitCode == 0 && unloaded;
        }

        /// <summary>The app manager's version moves when an app starts, ends and unloads, and a waiter wakes for each.</summary>
        private async Task<bool> AppChangesAnnounced()
        {
            OsNet.Apps.IAppManager apps = AppManager;
            long before = apps.Version;
            Task started = apps.WaitForChangeAsync(before);
            bool waited = !started.IsCompleted;
            OsNet.Apps.IRunningApp app = apps.Start("hello", new OsNet.Apps.AppStartOptions { CaptureOutput = true });
            bool woke = await Task.WhenAny(started, Task.Delay(5000)) == started;
            long afterStart = apps.Version;
            await app.Completion;
            bool unloaded = await Unloaded(app);
            long afterUnload = apps.Version;
            for (int i = 0; i < 50; i++)                    // the unload's own change follows the state the test polled
            {
                await Task.Delay(100);
                if (apps.Version == afterUnload)
                    break;
                afterUnload = apps.Version;
            }
            using var cancel = new CancellationTokenSource();
            Task idle = apps.WaitForChangeAsync(afterUnload, cancel.Token);
            cancel.Cancel();
            bool cancelled = await Task.WhenAny(idle, Task.Delay(5000)) == idle && idle.IsCanceled;
            logger.LogInformation("app manager versions: {Before} before, {Started} after the start, {Unloaded} after the unload; waited {Waited}, woke {Woke}, cancelled {Cancelled}",
                before, afterStart, afterUnload, waited, woke, cancelled);
            // Start, end and unload each move the version; a slow machine (TCG) may read afterStart after all three.
            return waited && woke && afterStart > before && afterUnload >= before + 3 && unloaded && cancelled;
        }

        /// <summary>
        /// A shell session over an app's reader and writer (System-UI-Plan.md U5.1): the console's commands, the output of
        /// the app it runs in its writer, and its end at the end of input.
        /// </summary>
        private async Task<bool> ShellSessionOverStreams()
        {
            var output = new System.IO.StringWriter();
            var input = new System.IO.StringReader("echo from the session\nrun hello\nuptime\nnosuch\n");
            Task session = services.GetRequiredService<OsNet.Apps.IShell>().RunSessionAsync(input, output);
            bool ended = await Task.WhenAny(session, Task.Delay(30_000)) == session && session.IsCompletedSuccessfully;
            string text = output.ToString();
            logger.LogInformation("a shell session over streams wrote {Length} characters: {Text}", text.Length, text.Replace("\n", "|"));
            return ended && text.Contains(ShellSession.Prompt) && text.Contains("from the session") && text.Contains("Hello from IL on os.net!")
                && text.Contains("hello exited with 0") && text.Contains("up ") && text.Contains("unknown command: nosuch");
        }

        /// <summary>Two samples of the system's status (System-UI-Plan.md U5.1): plausible values, and counters that move on.</summary>
        private async Task<bool> SystemStatusSampled()
        {
            var status = services.GetRequiredService<OsNet.Apps.ISystemStatus>();
            OsNet.Apps.SystemStatus first = status.Sample();
            await Task.Delay(200);
            OsNet.Apps.SystemStatus second = status.Sample();
            logger.LogInformation("system status: up {Up} ms, {Processors} CPUs, busy {Busy} ms, {Free} of {Memory} MiB free, heap {Heap} MiB, {Collections} collections, network {Address}",
                second.UptimeNanoseconds / 1_000_000, second.Processors, second.BusyNanoseconds / 1_000_000, second.MemoryFreeBytes >> 20, second.MemoryBytes >> 20,
                second.HeapBytes >> 20, second.Collections, second.NetworkAddress ?? "down");
            return second.UptimeNanoseconds - first.UptimeNanoseconds >= 150_000_000 && second.Processors == Environment.ProcessorCount
                && second.BusyNanoseconds >= first.BusyNanoseconds && second.BusyNanoseconds <= second.UptimeNanoseconds * second.Processors
                && second.MemoryFreeBytes > 0 && second.MemoryFreeBytes < second.MemoryBytes && second.HeapBytes > 0
                && second.NetworkUp && second.NetworkAddress != null;
        }

        /// <summary>Whether <paramref name="app"/>'s load context is reclaimed within half a minute of its stop.</summary>
        private static async Task<bool> Unloaded(OsNet.Apps.IRunningApp app)
        {
            for (int i = 0; i < 300 && app.State != OsNet.Apps.AppState.Unloaded; i++)
                await Task.Delay(100);
            return app.State == OsNet.Apps.AppState.Unloaded;
        }

        /// <summary>
        /// 4-apps/ipc/GreetServer exports a greeter; 4-apps/ipc/GreetClient imports it, exchanges objects by reference, then keeps calling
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
            await Watching(apps);
            int serverExit = await server.StopAsync();
            int watcherExit = await watcher.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            bool unloaded = await Unloaded(server) && await Unloaded(watcher);
            logger.LogInformation("greetclient {Direct}, watching {Watcher}; greetserver stopped with {Server}; both unloaded: {Unloaded}",
                direct, watcherExit, serverExit, unloaded);
            return direct == 0 && watcherExit == 0 && serverExit == 0 && unloaded && !apps.Exports.Exported().Any(export => export.Name == "greeter");
        }

        /// <summary>
        /// 4-apps/ipc/GreetClient, isolated (OS-Plan.md P9), uses 4-apps/ipc/GreetServer's greeter through the same contract: strings, a
        /// record, a list and its wrapped callback cross by copy, and a private object is refused. Then both proxies are
        /// timed, forwarding and copying, and the isolated client survives the server's stop, as the trusted one does.
        /// </summary>
        private async Task<bool> IsolatedUsesService()
        {
            Apps.AppManager apps = AppManager;
            OsNet.Apps.IRunningApp server = apps.Start("greetserver");
            for (int i = 0; i < 600 && !apps.Exports.Exported().Any(export => export.Name == "greeter"); i++)
                await Task.Delay(100);
            int isolated = apps.Run("-i greetclient");
            int forwarding = apps.Run("greetclient bench 2000");
            int copying = apps.Run("-i greetclient bench 2000");
            OsNet.Apps.IRunningApp watcher = apps.Start("-i greetclient watch");
            await Watching(apps);
            int serverExit = await server.StopAsync();
            int watcherExit = await watcher.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            bool unloaded = await Unloaded(server) && await Unloaded(watcher);
            logger.LogInformation("isolated greetclient {Isolated}, benches {Forwarding}/{Copying}, watching {Watcher}; greetserver stopped with {Server}; unloaded: {Unloaded}",
                isolated, forwarding, copying, watcherExit, serverExit, unloaded);
            return isolated == 0 && forwarding == 0 && copying == 0 && watcherExit == 0 && serverExit == 0 && unloaded && watcher.Isolated;
        }

        /// <summary>
        /// 4-apps/ipc/tests/apps/Hostile, isolated, leaks descriptors, 32 MiB, threads, a timer and GC handles, hands the greeter a private
        /// object and tries to write the code cache, then crashes. It ends with 255; its descriptors close, its port is free,
        /// its universe is reclaimed with its memory, the cache is as it was, and the host, a trusted app and the greeter work.
        /// </summary>
        private async Task<bool> IsolatedContained()
        {
            Apps.AppManager apps = AppManager;
            OsNet.Apps.IRunningApp server = apps.Start("greetserver");
            for (int i = 0; i < 600 && !apps.Exports.Exported().Any(export => export.Name == "greeter"); i++)
                await Task.Delay(100);
            await CodeCacheService.SettleAsync(TimeSpan.FromSeconds(30));
            string cacheBefore = CacheListing();
            long liveBefore = LiveBytes();
            OsNet.Apps.IRunningApp hostile = apps.Start("-i hostile");
            int exitCode = await hostile.Completion.WaitAsync(TimeSpan.FromSeconds(120));
            bool unloaded = await Unloaded(hostile);
            int left = hostile.OpenDescriptors;
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 7778);
            listener.Start();
            long liveAfter = LiveBytes();
            await CodeCacheService.SettleAsync(TimeSpan.FromSeconds(30));
            bool cacheKept = CacheListing() == cacheBefore;
            OsNet.Apps.IRunningApp aborting = apps.Start("-i hostile abort");
            int abortExit = await aborting.Completion.WaitAsync(TimeSpan.FromSeconds(120));
            bool abortUnloaded = await Unloaded(aborting);
            bool trusted = apps.Run("hello") == 0 && apps.Run("greetclient") == 0;
            int serverExit = await server.StopAsync();
            bool serverUnloaded = await Unloaded(server);
            logger.LogInformation("hostile ended with {ExitCode}; {Left} descriptors left; unloaded: {Unloaded}; GC heap live {Before} -> {After} KiB; cache unchanged: {Cache}; aborting hostile ended with {Abort}, unloaded: {AbortUnloaded}; trusted apps after: {Trusted}",
                exitCode, left, unloaded, liveBefore / 1024, liveAfter / 1024, cacheKept, abortExit, abortUnloaded, trusted);
            // Its 32 MiB of ballast went with it; the host itself grows meanwhile (code it compiled for the BCL ABI, records).
            return exitCode == OsNet.Apps.IAppManager.Crashed && left == 0 && unloaded && liveAfter < liveBefore + 16 * 1024 * 1024
                && cacheKept && abortExit == OsNet.Apps.IAppManager.Crashed && abortUnloaded && trusted && serverExit == 0 && serverUnloaded;
        }

        /// <summary>Live bytes in the GC heap after full collections, with finalizers run in between.</summary>
        private static long LiveBytes()
        {
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return GC.GetTotalMemory(forceFullCollection: true);
        }

        /// <summary>
        /// What hostile tried to write in the code cache, as the host sees it: the files it targeted that the host had
        /// written (size and hash), and whether its planted file exists. The host may write the app's own image meanwhile.
        /// </summary>
        private static string CacheListing()
        {
            var text = new System.Text.StringBuilder();
            foreach (string name in new[] { "shared.jitcache", "apps/hello.jitcache", "planted.jitcache" })
            {
                string file = CodeCacheService.Directory + "/" + name;
                if (!System.IO.File.Exists(file))
                {
                    text.Append(name).Append(" absent\n");
                    continue;
                }
                byte[] bytes = System.IO.File.ReadAllBytes(file);
                text.Append(name).Append(' ').Append(bytes.Length).Append(' ').Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))).Append('\n');
            }
            return text.ToString();
        }

        /// <summary>
        /// Until a watching greetclient has greeted a few times (an isolated one may take long to start), at most a minute.
        /// The contract is a disk library the host does not reference: its greeting count is read by reflection.
        /// </summary>
        private static async Task Watching(Apps.AppManager apps)
        {
            Type contract = Type.GetType("OsNet.Samples.Greeting.IGreeter, OsNet.Samples.Greeting", throwOnError: true);
            OsNet.Runtime.IRevocable greeter = apps.Exports.ImportRevocable("greeter", contract);
            System.Reflection.PropertyInfo count = contract.GetProperty("Count");
            int Count() => (int)count.GetValue(greeter.Target);
            int before = Count();
            for (int i = 0; i < 600 && Count() < before + 3; i++)
                await Task.Delay(100);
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
            bool dataDiskSize = disk.SectorCount == 256UL * 1024 * 1024 / 512;              // common/build/image.targets' DataDisk
            return Task.FromResult(dataDiskSize && signature && back.AsSpan().SequenceEqual(pattern));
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

        /// <summary>A, multiple A, CNAME then A, NXDOMAIN, and the names resolved locally, from the zone of common/tools/qemu's EchoServer.</summary>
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

        /// <summary>
        /// The BCL's interface listing (Desktop-Plan.md DT7): <c>lo</c> and <c>net0</c> up with their IPv4 addresses, net0's
        /// MAC the stack's, and DHCP's DNS server from the generated <c>/etc/resolv.conf</c>.
        /// </summary>
        private Task<bool> InterfacesListed()
        {
            System.Net.NetworkInformation.NetworkInterface[] all = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
            string Describe(System.Net.NetworkInformation.NetworkInterface face)
            {
                System.Net.NetworkInformation.IPInterfaceProperties properties = face.GetIPProperties();
                return $"{face.Name} {face.NetworkInterfaceType} {face.OperationalStatus} {face.GetPhysicalAddress()} "
                    + string.Join(",", properties.UnicastAddresses.Select(a => $"{a.Address}/{a.PrefixLength}")) + " dns "
                    + string.Join(",", properties.DnsAddresses);
            }
            string[] described = [.. all.Select(Describe)];
            foreach (string line in described)
                logger.LogInformation("interface: {Interface}", line);
            string mac = Convert.ToHexString(Network.MacAddress);
            return Task.FromResult(described is [var lo, var net]
                && lo.StartsWith("lo Loopback Up  127.0.0.1/8 dns 10.0.2.3", StringComparison.Ordinal)
                && net == $"net0 Ethernet Up {mac} 10.0.2.15/24 dns 10.0.2.3");
        }

        /// <summary>Frames arrive by MSI-X interrupt on the receive queue.</summary>
        private Task<bool> VirtioNetUsesInterrupts()
        {
            var nic = (VirtioNet)services.GetRequiredKeyedService<INetworkInterface>("net0");
            return Task.FromResult(nic.UsesInterrupts && nic.Interrupts > 0 && nic.FramesReceived > 0 && nic.ReceiveFailures == 0);
        }
    }
}

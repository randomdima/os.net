using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OsNet.Apps;

namespace OsNet.Host
{
    /// <summary>The host contracts a system monitor reads (Desktop-Plan.md DT5).</summary>
    internal sealed partial class SelfTestService
    {
        /// <summary>The machine as the shell's commands show it: CPUID's names, the PCI list with its drivers, the network, the image and runtime.</summary>
        private Task<bool> SystemInformationRead()
        {
            SystemStatus status = services.GetRequiredService<ISystemStatus>().Sample();
            SystemInformation info = services.GetRequiredService<ISystemInformation>().Read();
            ProcessorInformation cpu = info.Processor;
            PciDeviceInformation disk = info.PciDevices.FirstOrDefault(device => device.Driver == "virtio-blk");
            logger.LogInformation("system information: {Model} ({Vendor} {Family:x}h/{ModelNumber:x}h/{Stepping}), {Processors} CPUs at {Isa}; {Memory} MiB; " +
                "{Pci} PCI functions, {Gpus} GPUs, Vulkan {Vulkan}; display {Display}; network {Driver} {Mac} {Address}; {Os} image {Build} from {Source}, {Runtime}; boot {Boot}",
                cpu.Model, cpu.Vendor, cpu.Family, cpu.ModelNumber, cpu.Stepping, cpu.Processors, cpu.InstructionSet, info.MemoryBytes >> 20,
                info.PciDevices.Count, info.Gpus.Count, info.VulkanBackend ?? "none", info.Display is { } d ? $"{d.Width}x{d.Height}" : "none",
                info.Network?.Driver, info.Network?.MacAddress, info.Network?.Address, info.OperatingSystem, info.ImageBuild, info.ImageSource, info.RuntimeVersion, info.BootId);
            return Task.FromResult(cpu.Vendor.Length == 12 && !string.IsNullOrWhiteSpace(cpu.Model) && cpu.Family > 0 && cpu.Processors == Environment.ProcessorCount
                && cpu.InstructionSet.StartsWith("x86-64-v", StringComparison.Ordinal) && info.MemoryBytes == status.MemoryBytes
                && disk is { Kind: "storage controller", Name: "disk0" } && info.Network is { Driver: "virtio-net", Address: not null } && info.Network.MacAddress.Length == 17
                && info.RuntimeVersion.StartsWith(".NET", StringComparison.Ordinal) && info.BootId == status.BootId && info.ImageBuild == status.ImageBuild
                && info.UptimeNanoseconds >= status.UptimeNanoseconds);
        }

        /// <summary>
        /// 3-system/host/tests/apps/Busy spins and allocates 16 MiB on each of two threads of its own, then on the pool, then
        /// holds: it is charged for its threads' time, its allocations and its exited threads, not for the pool's work, which
        /// the system's share takes.
        /// </summary>
        private async Task<bool> AppMetricsCharged()
        {
            const int Milliseconds = 300, Threads = 2, Mebibytes = 16;
            IAppMetrics metrics = services.GetRequiredService<IAppMetrics>();
            AppMetrics before = metrics.Sample();
            IRunningApp app = AppManager.Start($"busy {Milliseconds} {Threads} {Mebibytes} 5", new AppStartOptions { CaptureOutput = true });
            for (int i = 0; i < 600 && !app.Output.Read(0).Contains("holding"); i++)
                await Task.Delay(100);
            AppMetrics during = metrics.Sample();
            AppUsage busy = during.Apps.FirstOrDefault(usage => usage.Id == app.Id);
            int exitCode = await app.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            bool unloaded = await Unloaded(app);
            if (busy == null)
                return false;
            long systemCpu = during.System.CpuNanoseconds - before.System.CpuNanoseconds;
            logger.LogInformation("busy ({Id}) while holding: {Threads} threads, {Exited} exited, {Cpu} ms CPU, {Allocated} KiB allocated, {Descriptors} descriptors; " +
                "the system meanwhile: {SystemCpu} ms CPU, {SystemAllocated} KiB, {SystemThreads} threads; busy {Busy} ms of all CPUs; exit {ExitCode}, unloaded {Unloaded}",
                busy.Id, busy.Threads, busy.ExitedThreads, busy.CpuNanoseconds / 1_000_000, busy.AllocatedBytes >> 10, busy.OpenDescriptors,
                systemCpu / 1_000_000, (during.System.AllocatedBytes - before.System.AllocatedBytes) >> 10, during.System.Threads,
                (during.BusyNanoseconds - before.BusyNanoseconds) / 1_000_000, exitCode, unloaded);
            const long Own = (long)Threads * Mebibytes << 20;
            return busy.Name == "busy" && busy.State == AppState.Running && busy.Threads >= 1 && busy.ExitedThreads >= Threads
                && busy.CpuNanoseconds >= Milliseconds * 800_000L && busy.CpuNanoseconds <= during.BusyNanoseconds - before.BusyNanoseconds
                && busy.AllocatedBytes >= Own && busy.AllocatedBytes < Own + (Mebibytes << 20) / 2
                && systemCpu >= Milliseconds * 500_000L && during.System.Threads > 0
                && exitCode == 0 && unloaded;
        }

        /// <summary>The host's status history fills once a second, oldest first, and a reader waiting for the next sample is woken.</summary>
        private async Task<bool> StatusHistoryKept()
        {
            ISystemStatusHistory history = services.GetRequiredService<ISystemStatusHistory>();
            long version = history.Version;
            Task next = history.WaitForChangeAsync(version);
            bool waited = !next.IsCompleted;
            bool woke = await Task.WhenAny(next, Task.Delay(5000)) == next;
            var samples = history.Read();
            var since = history.Read(samples[^1].UptimeNanoseconds);
            bool ordered = samples.Zip(samples.Skip(1)).All(pair => pair.Second.UptimeNanoseconds > pair.First.UptimeNanoseconds);
            logger.LogInformation("status history: {Count} samples over {Seconds:F1} s, version {Version}; waited {Waited}, woke {Woke}",
                samples.Count, (samples[^1].UptimeNanoseconds - samples[0].UptimeNanoseconds) / 1e9, history.Version, waited, woke);
            return waited && woke && history.Version > version && samples.Count >= 2 && samples.Count <= ISystemStatusHistory.Capacity
                && ordered && since.Count == 0;
        }
    }
}

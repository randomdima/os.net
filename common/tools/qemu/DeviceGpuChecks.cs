using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OsNet.GpuHarness;

namespace OsNet.Qemu
{
    /// <summary>
    /// The device tier's GPU part (GPU-Device-Plan.md R13b, §8 "On the device"): the device checks that run unattended,
    /// against a machine with the 780M; skipped, and said so, on one without an AMD GPU (the device-like machine).
    /// </summary>
    /// <remarks>
    /// <para>The GPU's engines start once per platform reset (Tech-Debt S114), so the part starts with a reboot, reloads
    /// <c>device-gpu</c> (<c>Gpu.Amd=queues</c> at boot), drives the checks through the admin service, and ends with a
    /// reboot, leaving the machine's own image with the GPU as its firmware left it; or, when that image starts the GPU
    /// itself, runs them on it (<see cref="Target"/>).</para>
    /// <para>Not here, since they need a person or a reference that does not exist: what the monitor shows, the on-screen
    /// captures at the monitor's size, a panic or a reload during a run, the in-place mode-2 reset (Tech-Debt S119, S127).</para>
    /// </remarks>
    /// <param name="image">The <c>device-gpu</c> reload image's directory.</param>
    /// <param name="captures">Where the off-screen captures are fetched to, and a mismatch's images written.</param>
    public sealed partial class DeviceGpuChecks(RemoteClient remote, string image, string captures)
    {
        /// <summary>
        /// The harness's scenes that run on the 780M (GPU-Device-Plan.md §10, R10 and R12), rendered off screen at the
        /// references' size and compared with them.
        /// </summary>
        private static readonly string[] SceneNames = ["triangle", "cubes", "textures", "page-text", "page-flex", "page-panel", "page-images"];

        /// <summary>How long the sustained load runs while the PMFW's metrics are read once a second.</summary>
        private const int LoadSeconds = 120;

        /// <summary>
        /// The graphics core's highest temperature the load may reach: 5 °C under the part's 100 °C limit (Tjmax of
        /// AMD's Ryzen 7 255), where the PMFW starts to throttle.
        /// </summary>
        private const double GraphicsLimitCelsius = 95;

        private static readonly TimeSpan Command = TimeSpan.FromMinutes(3);

        [GeneratedRegex(@"over (?<s>[0-9]+) s, (?<n>[0-9]+) readings: graphics (?<min>[0-9.]+)-(?<max>[0-9.]+) °C.*activity mean (?<activity>[0-9]+) %")]
        private static partial Regex MetricsRange();

        [GeneratedRegex(@"^\s*system memory: .*, (?<free>[0-9]+) KiB free", RegexOptions.Multiline)]
        private static partial Regex SystemFree();

        [GeneratedRegex(@"^\s*carve-out: .*, (?<free>[0-9]+) MiB free", RegexOptions.Multiline)]
        private static partial Regex CarveOutFree();

        [GeneratedRegex(@"^\s*app [0-9]+ \(vkcompute\): carve-out .*$", RegexOptions.Multiline)]
        private static partial Regex LoadAccount();

        private readonly List<string> _rows = [];

        /// <returns>Null when every check held, or there is no AMD GPU; otherwise the first that did not.</returns>
        public string Run(TextWriter report)
        {
            RemoteClient.Result status = remote.Run(Command, "exec", "gpu amd status");
            if (status.ExitCode != 0)
                return status.Describe("gpu amd status");
            if (status.Output.Contains("no AMD GPU", StringComparison.Ordinal))
            {
                report.WriteLine("device-loop: gpu: SKIPPED: no AMD GPU on this machine (the device-like machine has none); the GPU part runs on the device");
                return null;
            }
            report.WriteLine("device-loop: gpu: a reboot first, since the GPU's engines start once per platform reset (Tech-Debt S114)");
            string failure = Reboot(report)
                ?? Target(report)
                ?? Exec(report, "gpu amd sdma check", "gpu: amd sdma check: passed")
                ?? Exec(report, "gpu amd compute check", "gpu: amd compute check: passed")
                ?? Exec(report, "gpu amd sdma bench", "gpu: amd sdma bench: passed")
                ?? Exec(report, "run vkcompute all", "vkcompute: all samples match the CPU")
                ?? Scenes(report)
                ?? Load(report)
                ?? Exec(report, "gpu amd sdma hang", "gpu: amd sdma hang: passed")
                ?? Exec(report, "gpu amd compute hang", "gpu: amd compute hang: passed")
                ?? Exec(report, "run vkcompute add", "matches the CPU")
                ?? Exec(report, "gpu amd stop", "the engines left EnginesStopped");
            string back = Reboot(report);
            report.WriteLine("device-loop: gpu: | check | result | measured |");
            report.WriteLine("device-loop: gpu: |---|---|---|");
            foreach (string row in _rows)
                report.WriteLine($"device-loop: gpu: {row}");
            return failure ?? back;
        }

        /// <summary>A platform reset: the machine's own image back, its GPU as the firmware leaves it.</summary>
        private string Reboot(TextWriter report)
        {
            RemoteClient.Result boot = remote.Run(Command, "wait", "--timeout=60");
            if (boot.ExitCode != 0)
                return boot.Describe("wait before the reboot");
            remote.Run(Command, "exec", "reboot");                  // the connection may end with the machine
            RemoteClient.Result back = remote.Run(TimeSpan.FromMinutes(6), "wait", $"--new-boot={boot.Output.Trim()}", "--timeout=300");
            if (back.ExitCode != 0)
                return back.Describe("wait for the machine's own image after the reboot");
            report.WriteLine($"device-loop: gpu: rebooted, boot {back.Output.Trim()}");
            return null;
        }

        /// <summary>
        /// The boot the checks run on: this build's <c>device-gpu</c>, reloaded; or, when the machine's own image already
        /// starts the GPU's engines at boot (a stick written from an image with <c>Gpu.Amd=queues</c>), that boot, since a
        /// reload after it would be refused the engines (Tech-Debt S114). The table says which build was checked.
        /// </summary>
        private string Target(TextWriter report)
        {
            RemoteClient.Result status = remote.Run(Command, "status");
            if (status.ExitCode != 0)
                return status.Describe("status after the reboot");
            if (Started(report, TimeSpan.FromSeconds(30), quiet: true) == null)
            {
                string build = BuildLine().Match(status.Output) is { Success: true } line ? line.Groups["id"].Value : "unknown";
                report.WriteLine($"device-loop: gpu: the machine's own image starts the GPU at boot: the checks run on it, build {build}, not on device-gpu (Tech-Debt S114)");
                Row("the machine's own image's GPU at boot", true, $"build {build}, golden: a reload would be refused the engines (S114)");
                // Its apps (uidemo on such a stick) would hold Blazor Native's assemblies and the GPU's memory the checks count.
                foreach (Match app in RunningApp().Matches(status.Output))
                {
                    if (app.Groups["name"].Value != "admin" && Exec(report, $"stop {app.Groups["name"].Value}", "") is { } notStopped)
                        return notStopped;
                }
                return null;
            }
            return Step(report, "reload device-gpu", remote.Run(TimeSpan.FromMinutes(20), report, "reload", image), "confirm:")
                ?? Started(report, TimeSpan.FromMinutes(2));
        }

        [GeneratedRegex(@"^image .*build (?<id>[0-9a-f]{16})", RegexOptions.Multiline)]
        private static partial Regex BuildLine();

        [GeneratedRegex(@"^app [0-9]+ (?<name>\S+) Running", RegexOptions.Multiline)]
        private static partial Regex RunningApp();

        /// <summary>The driver started at boot in the background: its backend attached, or why not.</summary>
        /// <param name="quiet">Only asks: no row, and "not started" ends the wait at once.</param>
        private string Started(TextWriter report, TimeSpan timeout, bool quiet = false)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < timeout)
            {
                RemoteClient.Result status = remote.Run(Command, "exec", "gpu amd status");
                if (status.Output.Contains("vulkan: the AMD backend", StringComparison.Ordinal))
                {
                    if (!quiet)
                        Row("the driver's start at boot", true, $"backend attached within {clock.Elapsed.TotalSeconds:F0} s of the reload");
                    return null;
                }
                if (status.Output.Contains("the last start stopped", StringComparison.Ordinal) || quiet && status.Output.Contains("not started", StringComparison.Ordinal))
                    return quiet ? "not started" : Failed(report, "the driver's start at boot", status.Output);
                System.Threading.Thread.Sleep(2000);
            }
            return quiet ? "not started" : Failed(report, "the driver's start at boot", $"no Vulkan backend within {timeout.TotalSeconds:F0} s");
        }

        /// <summary>Each scene rendered off screen at the references' size, fetched and compared with its reference.</summary>
        private string Scenes(TextWriter report)
        {
            Directory.CreateDirectory(captures);
            foreach (string name in SceneNames)
            {
                Scene scene = OsNet.GpuHarness.Scenes.All[name];
                string remotePath = $"/disk/harness/{name}.device.ppm", local = Path.Combine(captures, $"{name}.device.ppm");
                string run = $"run {scene.App} 1 --offscreen {OsNet.GpuHarness.Scenes.Arguments(name)} --size {OsNet.GpuHarness.Scenes.Width}x{OsNet.GpuHarness.Scenes.Height} --dump {remotePath}";
                if (Exec(report, run, "frame written to") is { } failed)
                    return failed;
                RemoteClient.Result get = remote.Run(Command, "get", remotePath, local);
                if (get.ExitCode != 0)
                    return Failed(report, $"{name}: fetched", get.Describe("get"));
                List<string> differences = ImageComparison.CheckCapture($"{name}.device", name, local, captures);
                if (differences.Count > 0)
                    return Failed(report, $"{name} against its reference", string.Join("; ", differences));
                Row($"{name} against its reference", true, "within its tolerance");
            }
            return null;
        }

        /// <summary>
        /// The sustained load (<c>vkcompute loop</c>: a Mandelbrot of 1024 by 1024 at 20,000 iterations, eight dispatches
        /// a submission): its memory charged to it, the temperatures in range over <see cref="LoadSeconds"/>, then the app
        /// stopped with its work in flight, giving back its memory and leaving the queue to the next app.
        /// </summary>
        private string Load(TextWriter report)
        {
            RemoteClient.Result before = remote.Run(Command, "exec", "gpu amd status");
            if (SystemFree().Match(before.Output) is not { Success: true } systemBefore || CarveOutFree().Match(before.Output) is not { Success: true } carveBefore)
                return Failed(report, "the heaps before the load", before.Output);
            if (Exec(report, "start vkcompute loop", "started") is { } notStarted)
                return notStarted;
            System.Threading.Thread.Sleep(3000);
            RemoteClient.Result during = remote.Run(Command, "exec", "gpu amd status");
            if (LoadAccount().Match(during.Output) is not { Success: true } account)
                return Failed(report, "the load's memory charged to it", during.Output);
            Row("the load's memory charged to it", true, account.Value.Trim());

            RemoteClient.Result metrics = remote.Run(TimeSpan.FromSeconds(LoadSeconds + 120), report, "exec", $"gpu amd metrics {LoadSeconds}");
            if (MetricsRange().Match(metrics.Output) is not { Success: true } range)
                return Failed(report, "the metrics under the load", metrics.Describe("gpu amd metrics"));
            double max = double.Parse(range.Groups["max"].Value, CultureInfo.InvariantCulture);
            string measured = $"graphics {range.Groups["min"].Value}-{range.Groups["max"].Value} °C over {range.Groups["s"].Value} s, activity mean {range.Groups["activity"].Value} %";
            if (max >= GraphicsLimitCelsius)
                return Failed(report, $"temperatures under the load below {GraphicsLimitCelsius} °C", measured);
            Row($"temperatures under the load below {GraphicsLimitCelsius} °C", true, measured);

            if (Exec(report, "stop vkcompute", "") is { } notStopped)
                return notStopped;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            RemoteClient.Result after;
            do
            {
                System.Threading.Thread.Sleep(1000);
                after = remote.Run(Command, "exec", "gpu amd status");
            }
            while (LoadAccount().IsMatch(after.Output) && clock.Elapsed < TimeSpan.FromSeconds(30));
            if (LoadAccount().IsMatch(after.Output)
                || SystemFree().Match(after.Output) is not { Success: true } systemAfter || systemAfter.Groups["free"].Value != systemBefore.Groups["free"].Value
                || CarveOutFree().Match(after.Output) is not { Success: true } carveAfter || carveAfter.Groups["free"].Value != carveBefore.Groups["free"].Value)
                return Failed(report, "the load stopped with work in flight gives its memory back", after.Output);
            Row("the load stopped with work in flight gives its memory back", true,
                $"system {systemBefore.Groups["free"].Value} KiB free before and after, carve-out {carveBefore.Groups["free"].Value} MiB, in {clock.Elapsed.TotalSeconds:F0} s");
            return null;
        }

        /// <summary>A shell command whose output must hold <paramref name="expected"/>, and no failure line.</summary>
        private string Exec(TextWriter report, string command, string expected)
            => Step(report, command, remote.Run(Command, report, "exec", command), expected);

        private string Step(TextWriter report, string what, RemoteClient.Result result, string expected)
        {
            if (result.ExitCode != 0 || !result.Output.Contains(expected, StringComparison.Ordinal))
                return Failed(report, what, result.Describe(what));
            Row(what, true, "");
            return null;
        }

        private string Failed(TextWriter report, string what, string why)
        {
            Row(what, false, why.ReplaceLineEndings(" ").Trim());
            report.WriteLine($"device-loop: gpu: FAILED: {what}");
            return $"gpu: {what}";
        }

        private void Row(string what, bool passed, string measured) => _rows.Add($"| {what} | {(passed ? "passed" : "FAILED")} | {measured} |");
    }
}

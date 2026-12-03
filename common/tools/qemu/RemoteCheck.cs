using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace OsNet.Qemu
{
    /// <summary>
    /// The client's check on the device-like machine (Remote-Diagnostics-Plan.md A3): osnet-remote (common/tools/remote),
    /// run as an agent runs it, through the forwarded admin port. <c>status</c>; <c>exec</c> of a command and of one that
    /// fails; a file <c>put</c>, read back with <c>get</c> and removed, and one refused outside <c>/disk</c>; <c>log --follow</c>
    /// seeing a line that an <c>exec</c> logs; and the app swap: two builds of an app, uploaded and run one after the other
    /// on one boot, each answering with its own code, each instance unloaded after; <c>screen</c> saving a PNG; the
    /// virtual HID typing a command into the console, read back from the screen; <c>exec "gpu firmware"</c> reading the device image's GPU firmware; and <c>exec "gpu amd dry-run --queues"</c>
    /// running the AMD driver's sequence, engines and queues, against its model with that firmware.
    /// </summary>
    /// <param name="client">osnet-remote.dll, run with this process's dotnet.</param>
    /// <param name="swapApps">The app's two builds (4-apps/web/tests/apps/SwapApp, SwapAppChanged): one assembly name, other code.</param>
    /// <param name="scratch">A file name this check may write and its <c>.back</c> beside it; both deleted after.</param>
    /// <param name="text">Reads the console's text from a screen capture.</param>
    public sealed partial class RemoteCheck(string client, int port, string[] swapApps, string scratch, ScreenText text)
    {
        private readonly RemoteClient remote = new(client, port);

        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan UnloadTimeout = TimeSpan.FromSeconds(20);

        /// <summary>What the throughput is measured with: large enough that the connection's start does not count.</summary>
        private const int UploadBytes = 16 << 20;

        private const string SwapAppName = "swapapp";

        [GeneratedRegex(@"\(([0-9.]+) MiB/s\)")]
        private static partial Regex Rate();

        /// <returns>Null when every part held; otherwise the first that did not.</returns>
        public string Run(TextWriter report)
        {
            string token = Guid.NewGuid().ToString("N")[..12];
            try
            {
                return CheckStatus(report) ?? CheckExec(token) ?? CheckFiles(report) ?? CheckFollow(token) ?? CheckSwap(report) ?? CheckScreen(report)
                       ?? CheckInput(token, report) ?? CheckFirmware(report) ?? CheckGpuDryRun(report);
            }
            finally
            {
                File.Delete(scratch);
                File.Delete(scratch + ".back");
            }
        }

        /// <summary><c>screen --scale=2</c> saves the machine's screen as a PNG of half its size (GPU-Device-Plan.md R0).</summary>
        private string CheckScreen(TextWriter report)
        {
            RemoteClient.Result screen = Client("screen", "--scale=2", scratch);
            if (screen.ExitCode != 0 || !screen.Output.StartsWith($"screen: {scratch}: 2560x1440, ", StringComparison.Ordinal))
                return screen.Describe("screen");
            report.WriteLine($"qemu: osnet-remote: {screen.Output.Trim()}");
            PngImage image = PngImage.DecodePng(File.ReadAllBytes(scratch));
            return (image.Width, image.Height) == (1280, 720) ? null : $"screen --scale=2: a PNG of {image.Width}x{image.Height}";
        }

        /// <summary>
        /// The virtual HID (GPU-Device-Plan.md R12) as an agent drives it: <c>type</c> and <c>key enter</c> run a command in
        /// the console's shell, whose output is then read back from <c>screen</c>'s PNG; <c>move</c> answers where the pointer
        /// went; a character the layout lacks is refused (exit 1); and the log marks the events as injected.
        /// </summary>
        private string CheckInput(string token, TextWriter report)
        {
            string mark = $"hid-{token}";
            RemoteClient.Result type = Client("type", $"echo {mark}");
            if (type.ExitCode != 0 || !type.Output.StartsWith("input: typed ", StringComparison.Ordinal))
                return type.Describe("type");
            RemoteClient.Result enter = Client("key", "enter");
            if (enter.ExitCode != 0 || enter.Output != "input: key enter: 2 events injected\n")
                return enter.Describe("key enter");
            string lines = "";
            for (int attempt = 0; attempt < 10 && !lines.Split('\n').Contains(mark); attempt++)
            {
                Thread.Sleep(500);
                RemoteClient.Result screen = Client("screen", scratch);
                if (screen.ExitCode != 0)
                    return screen.Describe("screen");
                lines = text.Read(PngImage.DecodePng(File.ReadAllBytes(scratch)));
            }
            if (!lines.Split('\n').Contains(mark))
                return $"type, key enter: the screen never showed the echoed line \"{mark}\": {lines.Trim().Split('\n')[^1]}";
            RemoteClient.Result move = Client("move", "1000", "600");
            if (move.ExitCode != 0 || move.Output != "input: pointer at 1000,600\n")
                return move.Describe("move");
            RemoteClient.Result refused = Client("type", "€");
            if (refused.ExitCode != 1 || !refused.Output.StartsWith("input: refused: layout us has no key for '€'", StringComparison.Ordinal))
                return refused.Describe("type of a character the layout lacks (exit 1 expected)");
            RemoteClient.Result log = Client("log");
            if (log.ExitCode != 0 || !log.Output.Contains("input: injected: key 0x28 down, key 0x28 up\n", StringComparison.Ordinal)
                || !log.Output.Contains("input: injected: pointer to 1000,600\n", StringComparison.Ordinal))
                return "log: the injected events are not logged as such";
            report.WriteLine($"qemu: osnet-remote: type \"echo {mark}\", key enter: the screen shows \"{mark}\"; move: {move.Output.Trim()}");
            return null;
        }

        /// <summary>
        /// <c>exec "gpu firmware"</c>: the device image carries the GPU's firmware (OS-Plan.md D70,
        /// <c>/system/amdgpu-firmware.tar</c>), and the AMD driver's loader, under the kernel's JIT, finds every file as its
        /// manifest says and reads its header.
        /// </summary>
        private string CheckFirmware(TextWriter report)
        {
            RemoteClient.Result firmware = Client("exec", "gpu firmware");
            string last = firmware.Output.TrimEnd('\n').Split('\n')[^1];
            if (firmware.ExitCode != 0 || !last.StartsWith("gpu: firmware: ", StringComparison.Ordinal)
                || !last.EndsWith(" each as its manifest says", StringComparison.Ordinal))
                return firmware.Describe("exec gpu firmware");
            report.WriteLine($"qemu: osnet-remote: {last}");
            return null;
        }

        /// <summary>
        /// <c>exec "gpu amd dry-run --queues"</c>: the AMD driver's whole sequence, R6's engines, R7's queues and checks (the
        /// hand-assembled kernel run by the model's shader core, the three hung queues recovered, the graphics ring's by the
        /// mode-2 reset) and the stop included, under the kernel's JIT against its model of the 780M with the image's own
        /// firmware (GPU-Device-Plan.md R6, R7, R13a).
        /// </summary>
        private string CheckGpuDryRun(TextWriter report)
        {
            RemoteClient.Result run = Client("exec", "gpu amd dry-run --queues");
            string last = run.Output.TrimEnd('\n').Split('\n')[^1];
            if (run.ExitCode != 0 || !last.StartsWith("gpu: amd dry-run: queues running; ", StringComparison.Ordinal)
                || !last.Contains("queue checks 6 of 6 passed", StringComparison.Ordinal)
                || !last.Contains("stopped, leaving EnginesStopped, 0 system-memory blocks kept; no protocol error", StringComparison.Ordinal))
                return run.Describe("exec gpu amd dry-run --queues");
            report.WriteLine($"qemu: osnet-remote: {last}");
            return null;
        }

        private string CheckStatus(TextWriter report)
        {
            RemoteClient.Result summary = Client("status");
            RemoteClient.Result json = Client("status", "--json");
            if (summary.ExitCode != 0 || !summary.Output.StartsWith("boot ", StringComparison.Ordinal))
                return summary.Describe("status");
            if (json.ExitCode != 0)
                return json.Describe("status --json");
            using JsonDocument status = JsonDocument.Parse(json.Output);
            string bootId = status.RootElement.GetProperty("bootId").GetString();
            report.WriteLine($"qemu: osnet-remote: status: {summary.Output.Split('\n')[0]}");
            return summary.Output.Contains(bootId, StringComparison.Ordinal) ? null : $"status does not show the boot ID {bootId}";
        }

        private string CheckExec(string token)
        {
            RemoteClient.Result echo = Client("exec", $"echo {token}-exec");
            if (echo.ExitCode != 0 || echo.Output != $"{token}-exec\n")
                return echo.Describe("exec echo");
            RemoteClient.Result unknown = Client("exec", $"no-such-command-{token}");
            return unknown.ExitCode == 1 && unknown.Output.StartsWith("unknown command: ", StringComparison.Ordinal) ? null
                : unknown.Describe("exec of an unknown command (exit 1 expected)");
        }

        /// <summary><c>put</c> of random bytes, <c>get</c> back, <c>rm</c>; and a <c>put</c> outside <c>/disk</c> refused.</summary>
        private string CheckFiles(TextWriter report)
        {
            byte[] bytes = new byte[UploadBytes];
            Random.Shared.NextBytes(bytes);
            File.WriteAllBytes(scratch, bytes);
            const string Remote = "/disk/remote-check/upload.bin";
            RemoteClient.Result put = Client("put", scratch, Remote);
            if (put.ExitCode != 0 || Rate().Match(put.Output) is not { Success: true } rate)
                return put.Describe("put");
            report.WriteLine($"qemu: osnet-remote: {put.Output.Trim()}");
            RemoteClient.Result get = Client("get", Remote, scratch + ".back");
            if (get.ExitCode != 0 || !File.ReadAllBytes(scratch + ".back").AsSpan().SequenceEqual(bytes))
                return get.ExitCode != 0 ? get.Describe("get") : "get: the file read back differs from the one put";
            RemoteClient.Result remove = Client("rm", Remote);
            if (remove.ExitCode != 0)
                return remove.Describe("rm");
            RemoteClient.Result gone = Client("get", Remote, scratch + ".back");
            RemoteClient.Result refused = Client("put", scratch, "/disk/../system/upload.bin");
            report.WriteLine($"qemu: osnet-remote: {UploadBytes >> 20} MiB put at {rate.Groups[1].Value} MiB/s, read back the same, removed");
            return gone.ExitCode != 1 ? gone.Describe("get after rm (exit 1 expected)")
                : refused.ExitCode != 1 ? refused.Describe("put outside /disk (exit 1 expected)")
                : null;
        }

        /// <summary><c>log --follow</c> started, then a line logged through <c>exec</c>: the follow sees it and ends.</summary>
        private string CheckFollow(string token)
        {
            string mark = $"admin: shell: echo {token}-log";
            using Process follow = Start("log", "--follow", $"--until={mark}", "--timeout=60");
            var output = new StringBuilder();
            var notes = new StringBuilder();
            using var following = new ManualResetEventSlim();
            follow.OutputDataReceived += (_, line) => { lock (output) output.Append(line.Data).Append('\n'); };
            follow.ErrorDataReceived += (_, line) =>
            {
                lock (notes)
                    notes.Append(line.Data).Append('\n');
                if (line.Data?.StartsWith("log: following ", StringComparison.Ordinal) == true)
                    following.Set();
            };
            follow.BeginOutputReadLine();
            follow.BeginErrorReadLine();
            if (!following.Wait(TimeSpan.FromSeconds(30)))
            {
                Stop(follow);
                return $"log --follow: never connected: {notes.ToString().Trim()}";
            }
            RemoteClient.Result echo = Client("exec", $"echo {token}-log");
            if (echo.ExitCode != 0)
            {
                Stop(follow);
                return echo.Describe("exec echo");
            }
            if (!follow.WaitForExit(TimeSpan.FromSeconds(70)))
            {
                Stop(follow);
                return "log --follow: did not end";
            }
            follow.WaitForExit();
            lock (output)
            {
                return follow.ExitCode == 0 && output.ToString().Contains(mark + "\n", StringComparison.Ordinal) ? null
                    : $"log --follow --until: exit {follow.ExitCode}, {output.Length} characters, \"{notes.ToString().Trim()}\"";
            }
        }

        /// <summary>Each build run with <c>run</c> on one boot: its own output, then its instance unloaded.</summary>
        private string CheckSwap(TextWriter report)
        {
            string[] expected = ["swapapp: build 1, arguments [one two]", "swapapp: build 2, arguments reversed [two one]"];
            for (int build = 0; build < swapApps.Length; build++)
            {
                var clock = Stopwatch.StartNew();
                RemoteClient.Result run = Client("run", swapApps[build], "one", "two");
                long runMs = clock.ElapsedMilliseconds;
                if (run.ExitCode != 0 || !run.Output.Contains(expected[build] + "\n", StringComparison.Ordinal)
                    || !run.Output.Contains($"  {SwapAppName} exited with 0 after ", StringComparison.Ordinal))
                    return run.Describe($"run of build {build + 1}");
                clock.Restart();
                while (Instances() is var instances && instances != 0)
                {
                    if (instances < 0 || clock.Elapsed > UnloadTimeout)
                        return instances < 0 ? "status --json failed" : $"build {build + 1}'s instance of {SwapAppName} not unloaded after {UnloadTimeout.TotalSeconds:F0} s";
                    Thread.Sleep(200);
                }
                report.WriteLine($"qemu: osnet-remote: run build {build + 1}: \"{expected[build]}\", uploaded and run in {runMs} ms, unloaded {clock.ElapsedMilliseconds} ms after");
            }
            return null;
        }

        /// <summary>How many instances of the swap app the app manager lists, unloading ones included; -1 when status failed.</summary>
        private int Instances()
        {
            RemoteClient.Result json = Client("status", "--json");
            if (json.ExitCode != 0)
                return -1;
            using JsonDocument status = JsonDocument.Parse(json.Output);
            return status.RootElement.GetProperty("apps").EnumerateArray().Count(app => app.GetProperty("name").GetString() == SwapAppName);
        }

        private RemoteClient.Result Client(params string[] arguments) => remote.Run(CommandTimeout, arguments);

        private Process Start(params string[] arguments) => remote.Start(arguments);

        private static void Stop(Process process) => RemoteClient.Stop(process);
    }
}

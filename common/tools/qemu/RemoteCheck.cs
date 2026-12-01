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
    /// on one boot, each answering with its own code, each instance unloaded after.
    /// </summary>
    /// <param name="client">osnet-remote.dll, run with this process's dotnet.</param>
    /// <param name="swapApps">The app's two builds (4-apps/web/tests/apps/SwapApp, SwapAppChanged): one assembly name, other code.</param>
    /// <param name="scratch">A file name this check may write and its <c>.back</c> beside it; both deleted after.</param>
    public sealed partial class RemoteCheck(string client, int port, string[] swapApps, string scratch)
    {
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
                return CheckStatus(report) ?? CheckExec(token) ?? CheckFiles(report) ?? CheckFollow(token) ?? CheckSwap(report);
            }
            finally
            {
                File.Delete(scratch);
                File.Delete(scratch + ".back");
            }
        }

        private string CheckStatus(TextWriter report)
        {
            Result summary = Client("status");
            Result json = Client("status", "--json");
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
            Result echo = Client("exec", $"echo {token}-exec");
            if (echo.ExitCode != 0 || echo.Output != $"{token}-exec\n")
                return echo.Describe("exec echo");
            Result unknown = Client("exec", $"no-such-command-{token}");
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
            Result put = Client("put", scratch, Remote);
            if (put.ExitCode != 0 || Rate().Match(put.Output) is not { Success: true } rate)
                return put.Describe("put");
            report.WriteLine($"qemu: osnet-remote: {put.Output.Trim()}");
            Result get = Client("get", Remote, scratch + ".back");
            if (get.ExitCode != 0 || !File.ReadAllBytes(scratch + ".back").AsSpan().SequenceEqual(bytes))
                return get.ExitCode != 0 ? get.Describe("get") : "get: the file read back differs from the one put";
            Result remove = Client("rm", Remote);
            if (remove.ExitCode != 0)
                return remove.Describe("rm");
            Result gone = Client("get", Remote, scratch + ".back");
            Result refused = Client("put", scratch, "/disk/../system/upload.bin");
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
            Result echo = Client("exec", $"echo {token}-log");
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
                Result run = Client("run", swapApps[build], "one", "two");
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
            Result json = Client("status", "--json");
            if (json.ExitCode != 0)
                return -1;
            using JsonDocument status = JsonDocument.Parse(json.Output);
            return status.RootElement.GetProperty("apps").EnumerateArray().Count(app => app.GetProperty("name").GetString() == SwapAppName);
        }

        private sealed record Result(int ExitCode, string Output, string Errors)
        {
            public string Describe(string what) => $"{what}: exit {ExitCode}, \"{Output.Trim()}\"{(Errors.Length != 0 ? $", \"{Errors.Trim()}\"" : "")}";
        }

        private Result Client(params string[] arguments)
        {
            using Process process = Start(arguments);
            var errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEndAsync().WaitAsync(CommandTimeout).GetAwaiter().GetResult();
            if (!process.WaitForExit(CommandTimeout))
            {
                Stop(process);
                return new Result(-1, output, "timed out");
            }
            return new Result(process.ExitCode, output, errors.GetAwaiter().GetResult());
        }

        private Process Start(params string[] arguments)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in new List<string> { client, $"--device=127.0.0.1:{port}" }.Concat(arguments))
                start.ArgumentList.Add(argument);
            return Process.Start(start);
        }

        private static void Stop(Process process)
        {
            try
            {
                process.Kill();
                process.WaitForExit();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}

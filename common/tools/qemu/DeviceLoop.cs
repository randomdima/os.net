using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace OsNet.Qemu
{
    /// <summary>
    /// The device tier's gate (Remote-Diagnostics-Plan.md A5, Hardware-Plan.md H6): the agent's loop, unattended, against
    /// one machine, the device or the device-like machine in QEMU. <c>osnet-remote test</c> of this build's reload image
    /// several times in a row, each a reload whose kernel suites must pass and whose boot must be confirmed; then a run whose
    /// suites fail on purpose (<c>ee.app_context_data</c> given another answer), which must exit 1 naming the test and its
    /// assertion, stay unconfirmed, and give way to the machine's own image when its trial ends. Each run's phases are
    /// timed from the client's own lines. Then, with <paramref name="gpu"/>, the GPU part (<see cref="DeviceGpuChecks"/>).
    /// </summary>
    /// <param name="suites">The kernel suites' part; false runs only the GPU part.</param>
    public sealed partial class DeviceLoop(RemoteClient remote, int loops, DeviceGpuChecks gpu = null, bool suites = true)
    {
        /// <summary>One <c>osnet-remote test</c>: the reload, the suites (about a minute) and the confirm, with room to spare.</summary>
        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(20);

        /// <summary>The failing run's trial: its one test and the host's start take seconds, so the reset comes soon after.</summary>
        private const int FailingTrialSeconds = 60;

        /// <summary>From the failing run's end until the machine's own image answers: the rest of the trial, a firmware reset, the boot.</summary>
        private const int ResetSeconds = FailingTrialSeconds + 240;

        private const string FailingTest = "ee.app_context_data";

        [GeneratedRegex(@"^upload: (?<s>[0-9.]+) s, (?<sent>[0-9]+) of (?<files>[0-9]+) files sent .*\((?<mib>[0-9.]+) MiB,", RegexOptions.Multiline)]
        private static partial Regex UploadLine();

        [GeneratedRegex(@"^stage: (?<s>[0-9.]+) s", RegexOptions.Multiline)]
        private static partial Regex StageLine();

        [GeneratedRegex(@"^boot: (?<id>\S+) answered (?<s>[0-9.]+) s after the stop: the new kernel entered about (?<entry>[0-9.]+) s after it, and answered (?<answer>[0-9.]+) s after its entry", RegexOptions.Multiline)]
        private static partial Regex BootLine();

        [GeneratedRegex(@"^suites: (?<verdict>PASSED|FAILED), (?<passed>[0-9]+) passed, (?<failed>[0-9]+) failed, (?<s>[0-9.]+) s from kernel entry to the verdict, (?<after>[0-9.]+) s after the boot answered", RegexOptions.Multiline)]
        private static partial Regex SuitesLine();

        [GeneratedRegex(@"^suites: machine: (?<cpus>[0-9]+ of [0-9]+ CPUs)", RegexOptions.Multiline)]
        private static partial Regex MachineLine();

        [GeneratedRegex(@"^confirm: (?<s>[0-9.]+) s", RegexOptions.Multiline)]
        private static partial Regex ConfirmLine();

        [GeneratedRegex(@"^total: (?<s>[0-9.]+) s, boot (?<id>\S+)", RegexOptions.Multiline)]
        private static partial Regex TotalLine();

        /// <returns>Null when every run held; otherwise the first that did not.</returns>
        public string Run(TextWriter report)
        {
            RemoteClient.Result first = remote.Run(TimeSpan.FromMinutes(5), "wait", "--timeout=240");
            if (first.ExitCode != 0)
                return first.Describe($"wait for {remote.Device}");
            report.WriteLine($"device-loop: {remote.Device} answers, boot {first.Output.Trim()}");
            if (suites && Suites(report) is { } failed)
                return failed;
            return gpu?.Run(report);
        }

        /// <returns>Null when every suites run held; otherwise the first that did not.</returns>
        private string Suites(TextWriter report)
        {
            var rows = new List<string>();
            for (int n = 1; n <= loops; n++)
            {
                report.WriteLine($"device-loop: run {n} of {loops}: osnet-remote test");
                RemoteClient.Result run = remote.Run(RunTimeout, report, "test");
                if (run.ExitCode != 0 || !SuitesLine().IsMatch(run.Output) || !ConfirmLine().IsMatch(run.Output))
                    return run.Describe($"run {n}: osnet-remote test (exit 0, the suites passed and the boot confirmed, expected)");
                rows.Add(Row(n, run.Output));
            }
            report.WriteLine("device-loop: | run | upload | stage | stop to entry | entry to first answer | entry to verdict | CPUs | first answer to verdict read | confirm | total |");
            report.WriteLine("device-loop: |---|---|---|---|---|---|---|---|---|---|");
            foreach (string row in rows)
                report.WriteLine($"device-loop: {row}");

            return Failing(report);
        }

        /// <summary>The failing run: exit 1, the test and its assertion named, no confirm, and the machine's own image back after the trial.</summary>
        private string Failing(TextWriter report)
        {
            report.WriteLine($"device-loop: a run that fails on purpose: {FailingTest} with app.OsNet.Tests.Answer=41, on a {FailingTrialSeconds} s trial");
            RemoteClient.Result run = remote.Run(RunTimeout, report, "test", $"--trial={FailingTrialSeconds}", "--",
                $"tests={FailingTest}", "app.OsNet.Tests.Answer=41");
            Match total = TotalLine().Match(run.Output);
            if (run.ExitCode != 1 || !total.Success
                || SuitesLine().Match(run.Output) is not { Success: true } suites || suites.Groups["verdict"].Value != "FAILED" || suites.Groups["failed"].Value != "1"
                || !run.Output.Contains($"suites: failed: {FailingTest}\n", StringComparison.Ordinal)
                || !run.Output.Contains("assertion failed: app.* command-line option read through AppContext.GetData", StringComparison.Ordinal)
                || !run.Output.Contains("confirm: not asked", StringComparison.Ordinal))
                return run.Describe($"the failing run (exit 1, {FailingTest} FAILED with its assertion, not confirmed, expected)");
            string failedBoot = total.Groups["id"].Value;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            RemoteClient.Result back = remote.Run(TimeSpan.FromSeconds(ResetSeconds + 30), "wait", $"--new-boot={failedBoot}", $"--timeout={ResetSeconds}");
            if (back.ExitCode != 0)
                return back.Describe($"wait for the machine's own image after the failed boot {failedBoot}'s trial");
            double backSeconds = clock.Elapsed.TotalSeconds;
            RemoteClient.Result config = remote.Run(TimeSpan.FromMinutes(1), "exec", "config reload");
            if (config.ExitCode != 0 || config.Output.Contains("reload:", StringComparison.Ordinal))
                return config.Describe("config reload on the boot after the trial (no reload: keys, the machine's own image, expected)");
            report.WriteLine(FormattableString.Invariant(
                $"device-loop: the failed boot {failedBoot} was left on trial; the machine's own image, boot {back.Output.Trim()}, answered {backSeconds:F1} s after the run ended"));
            return null;
        }

        /// <summary>One run's phases as a Markdown table row, from the client's lines.</summary>
        private static string Row(int n, string output)
        {
            Match upload = UploadLine().Match(output), boot = BootLine().Match(output), suites = SuitesLine().Match(output);
            string Seconds(Regex line, string group = "s") => line.Match(output) is { Success: true } match ? match.Groups[group].Value : "?";
            string sent = upload.Success ? $"{upload.Groups["s"].Value} s ({upload.Groups["sent"].Value} of {upload.Groups["files"].Value} files, {upload.Groups["mib"].Value} MiB)" : "?";
            return string.Join(" | ", [$"| {n}", sent, $"{Seconds(StageLine())} s", $"{boot.Groups["entry"].Value} s", $"{boot.Groups["answer"].Value} s",
                $"{suites.Groups["s"].Value} s ({suites.Groups["passed"].Value} passed)", Seconds(MachineLine(), "cpus"),
                $"{suites.Groups["after"].Value} s", $"{Seconds(ConfirmLine())} s", $"{Seconds(TotalLine())} s |"]);
        }
    }
}

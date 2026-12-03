using System.Diagnostics;

namespace OsNet.Remote
{
    /// <summary>
    /// <c>test</c> (Remote-Diagnostics-Plan.md A5): the kernel suites on a reloaded boot, judged from here. The reload
    /// (<see cref="ImageReload"/>) starts the image with <c>test test.end=host</c>: the suites run before the host, which
    /// then starts as on any boot, passed or failed, so the admin service answers; their verdict is read from the boot's
    /// log history (<c>GET /log</c>), and only a boot that passed is confirmed.
    /// </summary>
    internal static class SuitesRun
    {
        /// <summary>Every suites boot's words: the suites, then on to the host (2-runtime's <c>KernelMain.EndTestRun</c>).</summary>
        public static readonly string[] FixedWords = ["test", "test.end=host"];

        /// <summary>
        /// Defaults, each left out when a caller's word sets the same name: the device's suites, without what needs the
        /// development machine's echo and DNS server or QEMU's own devices. The same list as the device ISO's suites entry,
        /// the device suites entry's <c>tests</c> in common/images/device.json.
        /// </summary>
        /// <remarks>Replaced rather than overridden by order: the nucleus takes a name's first value, the engine's <c>app.*</c> and the host's configuration its last.</remarks>
        private static readonly string[] DefaultWords = ["app.OsNet.Tests.Answer=42", "tests=!pci.enumerates_q35,!caps.refuse_what_is_taken,!host.,!ee.run_net"];

        /// <summary>A suites boot's words: <see cref="FixedWords"/>, the caller's, and the <see cref="DefaultWords"/> it does not set.</summary>
        public static string[] Words(IReadOnlyList<string> words)
        {
            static string Name(string word) => word.Split('=')[0];
            return [.. FixedWords, .. words, .. DefaultWords.Where(word => !words.Any(given => Name(given) == Name(word)))];
        }

        /// <summary>
        /// The trial a suites boot gets by default: the device-like machine's suites take about a minute (§9, A5), and a
        /// boot that never answers costs this long before the machine resets into its own image.
        /// </summary>
        public const int DefaultTrialSeconds = 300;

        /// <summary>Logged once the verdict is, as the boot goes on to start its host for good.</summary>
        private const string AfterVerdict = "os.net: boot ok, ";

        /// <summary>How long the host started after the verdict may take until its admin service answers again.</summary>
        private static readonly TimeSpan HostRestart = TimeSpan.FromSeconds(120);

        /// <summary>
        /// Waits for the verdict on the new boot's live log, then reads the log from its start and prints the verdict: the
        /// counts, the time from kernel entry to the verdict, and each failed test's lines. <see cref="ExitCodes.Ok"/> only
        /// when the suites passed.
        /// </summary>
        /// <remarks>
        /// The service usually answers before the verdict: tests that need the host start it in the background
        /// (<c>SystemHostTests.Ensure</c>), and that host starts the image's <c>Apps.Start</c>, the admin service among them.
        /// Each such host has a boot ID of its own, so the live log is followed across boot IDs; the log itself is the
        /// nucleus's, one per boot of the machine. Once the verdict is logged the host starts for good, and the log is read
        /// from that host's service, which the confirm then also reaches.
        /// </remarks>
        public static async Task<int> JudgeAsync(AdminClient client, TextWriter output, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                waiting.CancelAfter(timeout);
                var live = new LiveLog(client, TextWriter.Null, TextWriter.Null) { Until = AfterVerdict };
                if (!await live.FollowAsync(0, waiting.Token))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string config = await client.ShellAsync(["config reload"], _ => { }, cancellationToken);
                    output.WriteLine(FormattableString.Invariant($"suites: no verdict within {timeout.TotalSeconds:F0} s of the boot's answer; ") +
                        (config.Contains("reload:", StringComparison.Ordinal) ? "the reloaded boot still answers"
                            : "the machine was reset into its own image meanwhile (a panic, a hang, or the trial's end); `log --previous` reads the failed boot's log if the machine kept it across the reset"));
                    return ExitCodes.Failed;
                }
            }
            TimeSpan waited = clock.Elapsed;
            (string log, long start) = await ReadFinalLogAsync(client, cancellationToken);
            SuitesVerdict verdict = SuitesVerdict.Read(log);
            string missed = start > 0 ? $"; the log's first {start} characters were no longer kept" : "";
            if (!verdict.Ended)
            {
                output.WriteLine($"suites: the live log showed the verdict, but the log read from its start has none ({log.Length} characters{missed})");
                return ExitCodes.Failed;
            }
            string time = verdict.MillisecondsSinceEntry is { } ms ? FormattableString.Invariant($"{ms / 1000.0:F1} s from kernel entry to the verdict") : "no machine line";
            output.WriteLine(FormattableString.Invariant(
                $"suites: {(verdict.Passed ? "PASSED" : "FAILED")}, {verdict.PassedCount} passed, {verdict.FailedCount} failed, {time}, {waited.TotalSeconds:F2} s after the boot answered{missed}"));
            if (verdict.Machine != null)
                output.WriteLine($"suites: machine: {verdict.Machine}");
            if (verdict.NoMatch != null)
                output.WriteLine($"suites: {verdict.NoMatch}");
            foreach ((string name, IReadOnlyList<string> lines) in verdict.Failures)
            {
                output.WriteLine($"suites: failed: {name}");
                List<string> kept = lines.Where(Telling).ToList();
                foreach (string line in kept)
                    output.WriteLine($"  {line}");
                if (kept.Count < lines.Count)
                    output.WriteLine($"  ({lines.Count - kept.Count} other lines logged meanwhile; `osnet-remote log` has them)");
            }
            return verdict.Passed ? ExitCodes.Ok : ExitCodes.Failed;
        }

        /// <summary>
        /// A failed test's line worth showing: its own <c>[test]</c> lines, its assertions and the indented lines tests
        /// print their measurements and expected values on, and errors; not other apps' or services' chatter.
        /// </summary>
        private static bool Telling(string line)
            => line.StartsWith("[test] ", StringComparison.Ordinal) || line.StartsWith(' ') || line.Contains("Unhandled exception", StringComparison.Ordinal)
                || line.StartsWith("fail: ", StringComparison.Ordinal) || line.StartsWith("crit: ", StringComparison.Ordinal);

        /// <summary>The whole log, from the service of the host started after the verdict: tried until it answers with the line that comes after the verdict.</summary>
        private static async Task<(string Log, long Start)> ReadFinalLogAsync(AdminClient client, CancellationToken cancellationToken)
        {
            for (var clock = Stopwatch.StartNew(); ; await Task.Delay(500, cancellationToken))
            {
                try
                {
                    (string log, long start, _) = await client.ReadLogAsync(0, errorsOnly: false, cancellationToken);
                    if (log.Contains(AfterVerdict, StringComparison.Ordinal) && log.Contains("admin: listening on port", StringComparison.Ordinal)
                        && log.LastIndexOf("admin: listening on port", StringComparison.Ordinal) > log.IndexOf(AfterVerdict, StringComparison.Ordinal))
                        return (log, start);
                }
                catch (Exception e) when (e is HttpRequestException or IOException && clock.Elapsed < HostRestart)
                {
                }
                if (clock.Elapsed >= HostRestart)
                    throw new RemoteFailure(ExitCodes.Transport, $"the admin service did not answer within {HostRestart.TotalSeconds:F0} s of the suites' end");
            }
        }
    }
}

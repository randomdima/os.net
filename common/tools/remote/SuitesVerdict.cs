using System.Globalization;
using System.Text.RegularExpressions;

namespace OsNet.Remote
{
    /// <summary>
    /// The kernel suites' verdict, read from a boot's log (1-boot's <c>TestRun</c>, 2-runtime's <c>KernelMain.EndTestRun</c>):
    /// each test's <c>[test] NAME ...</c>, then <c>[test] NAME ok (N ms)</c> or <c>[test] NAME FAILED</c>; the summary, the
    /// machine line and <c>os.net: kernel suites PASSED|FAILED</c>.
    /// </summary>
    internal sealed partial record SuitesVerdict(bool Ended, bool Passed, int PassedCount, int FailedCount, string Machine,
        long? MillisecondsSinceEntry, string NoMatch, IReadOnlyList<(string Name, IReadOnlyList<string> Lines)> Failures)
    {
        [GeneratedRegex(@"^\[test\] (?<name>\S+) \.\.\.$")]
        private static partial Regex Started();

        [GeneratedRegex(@"^\[test\] (?<name>\S+) (ok \([0-9]+ ms\)|FAILED)$")]
        private static partial Regex Finished();

        [GeneratedRegex(@"^\[test\] summary: (?<passed>[0-9]+) passed, (?<failed>[0-9]+) failed")]
        private static partial Regex Summary();

        [GeneratedRegex(@"^\[test\] machine: (?<text>.*?; kernel entered [0-9]+ ms after reset; (?<since>[0-9]+) ms since)$")]
        private static partial Regex MachineLine();

        private const string PassedLine = "os.net: kernel suites PASSED";
        private const string FailedLine = "os.net: kernel suites FAILED";

        /// <summary>The verdict in <paramref name="log"/>, the whole log of one boot from its start.</summary>
        /// <remarks>
        /// A failed test's lines are those logged between its start and its end: its assertions with their expected and
        /// actual values, and whatever else was logged meanwhile (a background thread's lines among them).
        /// </remarks>
        public static SuitesVerdict Read(string log)
        {
            bool ended = false, passed = false;
            int passedCount = 0, failedCount = 0;
            string machine = null, noMatch = null;
            long? since = null;
            var failures = new List<(string, IReadOnlyList<string>)>();
            var running = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string line in log.Replace("\r", "").Split('\n'))
            {
                foreach (List<string> lines in running.Values)
                    lines.Add(line);
                if (Started().Match(line) is { Success: true } start)
                    running[start.Groups["name"].Value] = [line];
                else if (Finished().Match(line) is { Success: true } end && running.Remove(end.Groups["name"].Value, out List<string> testLines))
                {
                    if (line.EndsWith(" FAILED", StringComparison.Ordinal))
                        failures.Add((end.Groups["name"].Value, testLines));
                }
                else if (Summary().Match(line) is { Success: true } summary)
                {
                    passedCount = int.Parse(summary.Groups["passed"].Value, CultureInfo.InvariantCulture);
                    failedCount = int.Parse(summary.Groups["failed"].Value, CultureInfo.InvariantCulture);
                }
                else if (MachineLine().Match(line) is { Success: true } machineLine)
                {
                    machine = machineLine.Groups["text"].Value;
                    since = long.Parse(machineLine.Groups["since"].Value, CultureInfo.InvariantCulture);
                }
                else if (line.StartsWith("[test] no test matched ", StringComparison.Ordinal))
                    noMatch = line;
                else if (line == PassedLine || line == FailedLine)
                    (ended, passed) = (true, line == PassedLine);
            }
            return new SuitesVerdict(ended, passed, passedCount, failedCount, machine, since, noMatch, failures);
        }
    }
}

using System.Text.RegularExpressions;

namespace OsNet.Remote
{
    /// <summary>
    /// Whether a shell command failed, read from its output: the host's shell has no exit status, so a failure is one of
    /// the lines its commands print when they fail (3-system's <c>ShellSession</c>), or the admin service's own
    /// <c>shell: MESSAGE</c> for a session that threw.
    /// </summary>
    /// <remarks>
    /// The lines recognised: <c>unknown command: X</c>; <c>usage: …</c>; <c>no app named 'X'</c>; <c>no running app 'X'</c>;
    /// <c>run: …</c>, <c>start: …</c>, <c>ls: …</c>, <c>cat: …</c>, <c>shell: …</c>; <c>input: usage…</c>,
    /// <c>input: no layout…</c> and <c>input: refused: …</c> (the virtual HID's); <c>reload: refused: …</c> and <c>reload: unknown option …</c>; and
    /// <c>  APP exited with N after …</c> with N other than 0. Anything else counts as success,
    /// including an app's own output that happens to look like one of these when it starts a line: <c>echo usage: x</c>
    /// "fails".
    /// </remarks>
    internal static partial class ShellVerdict
    {
        [GeneratedRegex(@"^(unknown command: |usage: |no app named '|no running app '|(run|start|ls|cat|shell): |input: (usage|no layout|refused)|reload: (refused: |unknown option ))")]
        private static partial Regex FailureLine();

        [GeneratedRegex(@"^  (?<app>\S+) exited with (?<code>-?[0-9]+) after [0-9]+ ms$")]
        private static partial Regex ExitLine();

        /// <summary>The first line of <paramref name="lines"/> that says a command failed; null if none does.</summary>
        public static string Failure(IEnumerable<string> lines)
            => lines.FirstOrDefault(line => FailureLine().IsMatch(line) || ExitCode(line, null) is { } code && code != 0);

        /// <summary>The exit code <c>run</c> reported on <paramref name="line"/> for <paramref name="app"/> (any app when null); null if the line is not that.</summary>
        public static int? ExitCode(string line, string app)
        {
            Match match = ExitLine().Match(line);
            return match.Success && (app == null || match.Groups["app"].Value == app)
                ? int.Parse(match.Groups["code"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
        }
    }
}

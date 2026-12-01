using System.Text.RegularExpressions;

namespace OsNet.Remote
{
    /// <summary>
    /// <c>log --errors</c>: the lines of the log that report a problem (Remote-Diagnostics-Plan.md §3.4), with the indented
    /// lines that follow one (an exception's stack, a panic's report).
    /// </summary>
    /// <remarks>
    /// A problem is a host logger's <c>warn:</c>, <c>fail:</c> or <c>crit:</c> line (3-system's <c>NucleusLogger</c>), an
    /// app's <c>Unhandled exception</c>, the nucleus's <c>os.net: PANIC</c> or a failed verdict (<c>FAILED</c> in a
    /// <c>[test]</c> line or <c>kernel suites FAILED</c>). Kept with the admin service's own recogniser in mind (A2): the
    /// same rules, applied here so the filter holds whatever the server sends.
    /// </remarks>
    internal sealed partial class LogErrors
    {
        [GeneratedRegex(@"^(warn|fail|crit): |Unhandled exception|os\.net: PANIC|kernel suites FAILED|^\[test\] .*FAILED")]
        private static partial Regex Problem();

        private bool _inProblem;

        /// <summary>Whether <paramref name="line"/> is a problem or continues the one before it; lines are given in order.</summary>
        public bool Keep(string line)
        {
            if (Problem().IsMatch(line))
                return _inProblem = true;
            _inProblem &= line.Length > 0 && (char.IsWhiteSpace(line[0]) || line.StartsWith("---", StringComparison.Ordinal));
            return _inProblem;
        }
    }
}

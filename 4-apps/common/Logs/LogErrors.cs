using System.Text.RegularExpressions;
using OsNet.Apps;

namespace OsNet.Apps.Logs;

/// <summary>How bad a log entry is; <see cref="None"/> for every line that is not an error's.</summary>
internal enum LogSeverity
{
    None,
    /// <summary><c>warn:</c>.</summary>
    Warn,
    /// <summary><c>fail:</c>, an unhandled exception, a failed test or suites run.</summary>
    Fail,
    /// <summary><c>crit:</c>, a panic, a hang dump, a test the watchdog stopped.</summary>
    Crit,
}

/// <summary>
/// Picks the errors out of the log's text, line by line (Remote-Diagnostics-Plan.md §3.4): the one place that decides what
/// an error is, for the admin service's <c>/log?errors</c>, live log and <c>/status</c>, and System Monitor's log
/// (Desktop-Plan.md DT5). Compiled into each of them from here, so that neither depends on the other.
/// </summary>
/// <remarks>
/// <para>An entry starts at a line the host's loggers (<c>NucleusLogger</c>), the apps' unhandled-exception reports
/// (<c>OsNet.Runtime.AppHost</c>), the engine or the nucleus write for an error. It goes on over the indented lines after
/// it (stack frames, registers, <c>---&gt;</c> inner exceptions, and <c>--- End of stack trace …</c>, which os.net writes unindented) and, right after a logger's line, the exception's own
/// first line (<c>System.InvalidOperationException: …</c>), which the logger writes unindented.</para>
/// <para>The state carries from one line to the next, so a reader feeds whole lines in order. One that starts in the
/// middle of an entry (a reconnect at a cursor) misses its remaining lines; an entry is logged in one write, so a reader
/// of whole lines rarely sees half of one.</para>
/// </remarks>
internal sealed partial class LogErrors
{
    private LogSeverity _entry;
    private bool _exceptionMayFollow;

    /// <summary>The severity of <paramref name="line"/> (without its newline), and whether it starts an entry rather than continuing one.</summary>
    public (LogSeverity Severity, bool Starts) Next(string line)
    {
        line = line.TrimEnd('\r');
        LogSeverity head = Head(line);
        if (head != LogSeverity.None)
        {
            _entry = head;
            _exceptionMayFollow = line.Length > 5 && line[4] == ':';      // warn:, fail:, crit: (the loggers')
            return (head, true);
        }
        bool continues = _entry != LogSeverity.None && line.Length > 0
            && (char.IsWhiteSpace(line[0]) || line.StartsWith("--- ", StringComparison.Ordinal)
                || _exceptionMayFollow && ExceptionLine().IsMatch(line));
        _exceptionMayFollow = false;
        if (!continues)
            _entry = LogSeverity.None;
        return (_entry, false);
    }

    /// <summary>The severity of an entry starting at <paramref name="line"/>; <see cref="LogSeverity.None"/> if it starts none.</summary>
    public static LogSeverity Head(string line)
    {
        if (line.Length == 0 || char.IsWhiteSpace(line[0]))
            return line.TrimStart().StartsWith("assertion failed:", StringComparison.Ordinal) ? LogSeverity.Fail : LogSeverity.None;
        if (line.StartsWith("warn: ", StringComparison.Ordinal))
            return LogSeverity.Warn;
        if (line.StartsWith("fail: ", StringComparison.Ordinal) || line.StartsWith("Unhandled exception", StringComparison.Ordinal))
            return LogSeverity.Fail;
        if (line.StartsWith("crit: ", StringComparison.Ordinal))
            return LogSeverity.Crit;
        if (line.StartsWith("os.net: ", StringComparison.Ordinal))
        {
            if (line.StartsWith("os.net: PANIC", StringComparison.Ordinal) || line.StartsWith("os.net: NMI hang dump:", StringComparison.Ordinal))
                return LogSeverity.Crit;
            if (line.StartsWith("os.net: unhandled kernel exception", StringComparison.Ordinal) || line.EndsWith(" ended by an unhandled exception", StringComparison.Ordinal)
                || line.StartsWith("os.net: kernel suites FAILED", StringComparison.Ordinal))
                return LogSeverity.Fail;
            return LogSeverity.None;
        }
        if (line.StartsWith("[test] ", StringComparison.Ordinal))
        {
            if (line.StartsWith("[test] watchdog: ", StringComparison.Ordinal))
                return LogSeverity.Crit;
            if (line.EndsWith(" FAILED", StringComparison.Ordinal))
                return LogSeverity.Fail;
        }
        return LogSeverity.None;
    }

    /// <summary>An exception's <c>ToString()</c> first line: a type name ending in Exception, then its message.</summary>
    [GeneratedRegex(@"^[A-Za-z_][\w.`+]*Exception(:|$)")]
    private static partial Regex ExceptionLine();

    /// <summary>The name of a flagged event in the live log, and of an entry's level in <c>/status</c>.</summary>
    public static string Name(LogSeverity severity) => severity switch
    {
        LogSeverity.Warn => "warn",
        LogSeverity.Fail => "fail",
        LogSeverity.Crit => "crit",
        _ => null,
    };
}

/// <summary>
/// The errors' entries in the log so far, by severity, for <c>/status</c>: counted from the oldest line the history held
/// when first asked (the whole boot, unless the history had already dropped some), and brought up to date on each call.
/// </summary>
internal sealed class LogErrorCounts(ILogHistory log)
{
    private const int Chunk = 256 * 1024;

    private readonly Lock _lock = new Lock();
    private readonly LogErrors _errors = new LogErrors();
    private readonly int[] _counts = new int[4];
    private long _cursor;

    /// <summary>Where the count has reached, and the entries per severity up to there.</summary>
    public (long End, int Warn, int Fail, int Crit) Update()
    {
        lock (_lock)
        {
            LogText read;
            do
            {
                read = log.Read(_cursor, Chunk);
                int end = read.Text.LastIndexOf('\n') + 1;
                for (int position = 0; position < end;)
                {
                    int newline = read.Text.IndexOf('\n', position);
                    (LogSeverity severity, bool starts) = _errors.Next(read.Text.Substring(position, newline - position));
                    if (starts)
                        _counts[(int)severity]++;
                    position = newline + 1;
                }
                _cursor = read.Start + (end == 0 && read.Text.Length == Chunk ? Chunk : end);
            }
            while (read.Text.Length == Chunk);
            return (_cursor, _counts[(int)LogSeverity.Warn], _counts[(int)LogSeverity.Fail], _counts[(int)LogSeverity.Crit]);
        }
    }
}

using OsNet.Apps;
using OsNet.Apps.Logs;

namespace SystemMonitor;

/// <summary>A whole line of the log, numbered from the first one this view read, with its error's severity (<see cref="LogErrors"/>).</summary>
/// <param name="Starts">Whether it starts an error's entry, rather than continuing one (a stack frame).</param>
internal readonly record struct LogLine(long Number, string Text, LogSeverity Severity, bool Starts)
{
    /// <summary>The line's CSS class: <c>warn</c>, <c>fail</c>, <c>crit</c>, or none.</summary>
    public string Class => LogErrors.Name(Severity);
}

/// <summary>
/// The system log for the view (Desktop-Plan.md §2): the newest part of <see cref="ILogHistory"/> at first, then what comes,
/// whole lines only, each with its error's severity as the admin service judges it. Read on the monitor's tick: the
/// history has no wait of its own.
/// </summary>
internal sealed class LogLines(ILogHistory log, int kept = LogLines.DefaultKept, int firstRead = LogLines.DefaultFirstRead)
{
    public const int DefaultKept = 400, DefaultFirstRead = 32 * 1024;

    private const int Chunk = 64 * 1024;

    private readonly LogErrors _errors = new LogErrors();
    private readonly List<LogLine> _lines = new List<LogLine>();
    private long _cursor = -1, _next;
    private bool _midLine;

    /// <summary>The newest lines read, at most <c>kept</c>, oldest first.</summary>
    public IReadOnlyList<LogLine> Lines => _lines;

    /// <summary>Entries of each severity among the lines read since the view opened (not only those kept).</summary>
    public int Warnings { get; private set; }

    public int Failures { get; private set; }

    public int Critical { get; private set; }

    /// <summary>Characters the history no longer held when asked for them: lines this view never saw.</summary>
    public long Missed { get; private set; }

    /// <summary>Reads what the history has past the last whole line read; whether there were new lines.</summary>
    public bool Read()
    {
        if (_cursor < 0)
        {
            _cursor = Math.Max(0, log.End - firstRead);
            _midLine = _cursor > 0;
        }
        long added = _next;
        while (true)
        {
            LogText text = log.Read(_cursor, Chunk);
            if (text.Start > _cursor)
            {
                Missed += text.Start - _cursor;
                _midLine = true;
            }
            int position = 0, end = text.Text.LastIndexOf('\n') + 1;
            if (_midLine)
            {
                // Read from inside a line (the first read, or after a gap): from the next one.
                position = text.Text.IndexOf('\n') + 1;
                if (position == 0)
                {
                    _cursor = text.End;
                    break;
                }
                _midLine = false;
            }
            while (position < end)
            {
                int newline = text.Text.IndexOf('\n', position);
                Add(text.Text.Substring(position, newline - position));
                position = newline + 1;
            }
            _cursor = text.Start + end;
            if (text.Text.Length < Chunk || end == 0)
                break;
        }
        if (_lines.Count > kept)
            _lines.RemoveRange(0, _lines.Count - kept);
        return _next != added;
    }

    private void Add(string line)
    {
        (LogSeverity severity, bool starts) = _errors.Next(line);
        if (starts)
        {
            switch (severity)
            {
                case LogSeverity.Warn:
                    Warnings++;
                    break;
                case LogSeverity.Fail:
                    Failures++;
                    break;
                case LogSeverity.Crit:
                    Critical++;
                    break;
            }
        }
        _lines.Add(new LogLine(_next++, line.TrimEnd('\r'), severity, starts));
    }
}

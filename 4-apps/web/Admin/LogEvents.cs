using System.Text;
using OsNet.Apps;
using OsNet.Apps.Logs;

namespace Admin;

/// <summary>Which of the log's lines a reader gets, and how (<c>errors=</c> on <c>/log</c> and <c>/log/live</c>).</summary>
internal enum LogFilter
{
    /// <summary>Every line, unmarked: A1's stream.</summary>
    All,
    /// <summary>Every line, the errors' entries as events named by their severity (<see cref="LogErrors.Name"/>).</summary>
    Mark,
    /// <summary>Only the errors' entries.</summary>
    Errors,
}

/// <summary>
/// The live log as Server-Sent Events: whole lines, each event's <c>id</c> the history's position after its last line, so
/// a client that reconnects with it as <c>Last-Event-ID</c> continues with neither a gap nor a repeat.
/// </summary>
/// <remarks>
/// A line is sent once its newline is logged; only a line longer than a whole read goes in pieces. Before the lines, an
/// event <c>missed</c> says how many characters the history no longer held when the client asked for them, and an event
/// <c>reset</c> that the client's position was past the end, another boot's, so the stream starts again at the oldest
/// line kept (its data that position). With <see cref="LogFilter.Mark"/> and <see cref="LogFilter.Errors"/> each error's
/// entry is an event of its own named <c>warn</c>, <c>fail</c> or <c>crit</c>; lines skipped by
/// <see cref="LogFilter.Errors"/> still move the <c>id</c>, through an event with no data.
/// </remarks>
internal static class LogEvents
{
    /// <summary>The events for <paramref name="read"/>, which was read from <paramref name="cursor"/>, and where the next read starts.</summary>
    /// <param name="maxCharacters">What the read asked for: a read that full and without a newline is sent as it is.</param>
    /// <param name="errors">The stream's classifier, carried from one read to the next; unused with <see cref="LogFilter.All"/>.</param>
    public static (string Events, long Cursor) Next(LogText read, long cursor, int maxCharacters, LogFilter filter = LogFilter.All, LogErrors errors = null)
    {
        var events = new StringBuilder();
        if (read.Start > cursor)
            events.Append("event: missed\ndata: ").Append(read.Start - cursor).Append("\n\n");
        else if (read.Start < cursor)
            events.Append("event: reset\ndata: ").Append(read.Start).Append("\n\n");
        cursor = read.Start;
        string text = read.Text;
        int end = text.LastIndexOf('\n') + 1;
        if (end == 0 && text.Length >= maxCharacters && text.Length > 0)
            end = text.Length;
        if (end == 0)
            return (events.ToString(), cursor);
        if (filter == LogFilter.All)
            Append(events, null, cursor + end, text.AsSpan(0, end));
        else
            AppendEntries(events, filter, errors, cursor, text.Substring(0, end));
        return (events.ToString(), cursor + end);
    }

    /// <summary>The runs of <paramref name="text"/>'s lines: plain lines together, each error's entry alone.</summary>
    private static void AppendEntries(StringBuilder events, LogFilter filter, LogErrors errors, long start, string text)
    {
        int runStart = 0, position = 0;
        LogSeverity runSeverity = LogSeverity.None;
        while (position < text.Length)
        {
            int newline = text.IndexOf('\n', position);
            int lineEnd = newline < 0 ? text.Length : newline;
            (LogSeverity severity, bool starts) = errors.Next(text.Substring(position, lineEnd - position));
            if (position > runStart && (severity != runSeverity || starts))
            {
                Flush(events, filter, runSeverity, start + position, text.AsSpan(runStart, position - runStart));
                runStart = position;
            }
            runSeverity = severity;
            position = newline < 0 ? text.Length : newline + 1;
        }
        if (!Flush(events, filter, runSeverity, start + text.Length, text.AsSpan(runStart)))
            events.Append("id: ").Append(start + text.Length).Append("\n\n");      // only skipped lines at the end: the cursor still moves
    }

    /// <returns>Whether the run was sent.</returns>
    private static bool Flush(StringBuilder events, LogFilter filter, LogSeverity severity, long end, ReadOnlySpan<char> lines)
    {
        if (lines.IsEmpty || filter == LogFilter.Errors && severity == LogSeverity.None)
            return false;
        Append(events, LogErrors.Name(severity), end, lines);
        return true;
    }

    private static void Append(StringBuilder events, string name, long end, ReadOnlySpan<char> lines)
    {
        if (name != null)
            events.Append("event: ").Append(name).Append('\n');
        events.Append("id: ").Append(end).Append('\n');
        if (lines[^1] == '\n')
            lines = lines[..^1];
        foreach (Range line in lines.Split('\n'))
            events.Append("data: ").Append(lines[line].ToString().Replace("\r", "")).Append('\n');
        events.Append('\n');
    }

    /// <summary>
    /// Only the errors' entries of <paramref name="text"/>, whole lines from its start up to its last newline, through
    /// <paramref name="errors"/>; and how many characters of <paramref name="text"/> were read, the rest being a line not ended yet.
    /// </summary>
    public static (string Errors, int Read) ErrorsOf(string text, LogErrors errors)
    {
        int end = text.LastIndexOf('\n') + 1;
        var kept = new StringBuilder();
        for (int position = 0; position < end;)
        {
            int newline = text.IndexOf('\n', position);
            if (errors.Next(text.Substring(position, newline - position)).Severity != LogSeverity.None)
                kept.Append(text, position, newline + 1 - position);
            position = newline + 1;
        }
        return (kept.ToString(), end);
    }
}

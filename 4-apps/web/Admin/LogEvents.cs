using System.Text;
using OsNet.Apps;

namespace Admin;

/// <summary>
/// The live log as Server-Sent Events: whole lines, each event's <c>id</c> the history's position after its last line, so
/// a client that reconnects with it as <c>Last-Event-ID</c> continues with neither a gap nor a repeat.
/// </summary>
/// <remarks>
/// A line is sent once its newline is logged; only a line longer than a whole read goes in pieces. Before the lines, an
/// event <c>missed</c> says how many characters the history no longer held when the client asked for them, and an event
/// <c>reset</c> that the client's position was past the end, another boot's, so the stream starts again at the oldest
/// line kept (its data that position).
/// </remarks>
internal static class LogEvents
{
    /// <summary>The events for <paramref name="read"/>, which was read from <paramref name="cursor"/>, and where the next read starts.</summary>
    /// <param name="maxCharacters">What the read asked for: a read that full and without a newline is sent as it is.</param>
    public static (string Events, long Cursor) Next(LogText read, long cursor, int maxCharacters)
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
        cursor += end;
        events.Append("id: ").Append(cursor).Append('\n');
        string lines = text[end - 1] == '\n' ? text.Substring(0, end - 1) : text.Substring(0, end);
        foreach (string line in lines.Split('\n'))
            events.Append("data: ").Append(line.Replace("\r", "")).Append('\n');
        events.Append('\n');
        return (events.ToString(), cursor);
    }
}

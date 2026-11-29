using System.Text;

namespace OsNet.AndroidHost;

/// <summary>The console, as an Android app has none: each line to logcat (tag <c>osnet</c>), the last ones kept to show when the app fails and to share.</summary>
internal sealed class ConsoleLog : TextWriter
{
    private const int Kept = 2000;
    private readonly StringBuilder _line = new StringBuilder();
    private readonly Queue<string> _last = new Queue<string>();

    public override Encoding Encoding => Encoding.UTF8;

    public static ConsoleLog Install()
    {
        var log = new ConsoleLog();
        Console.SetOut(TextWriter.Synchronized(log));
        Console.SetError(Console.Out);
        return log;
    }

    public override void Write(char value)
    {
        lock (_last)
        {
            if (value == '\n')
                Flush(_line.ToString());
            else if (value != '\r')
                _line.Append(value);
        }
    }

    /// <summary>The last <paramref name="lines"/> lines written, oldest first.</summary>
    public string Tail(int lines = Kept)
    {
        lock (_last)
            return string.Join('\n', _last.Skip(Math.Max(0, _last.Count - lines)));
    }

    private void Flush(string line)
    {
        _line.Clear();
        global::Android.Util.Log.Info("osnet", line);
        if (_last.Count == Kept)
            _last.Dequeue();
        _last.Enqueue(line);
    }
}

using System.Text;
using System.Threading.Channels;
using OsNet.Apps;

namespace Admin;

/// <summary>
/// Runs command lines in a session of the host's shell (<see cref="IShell"/>) and hands on what each one printed, as it
/// is printed: the session's banner and prompts are cut away.
/// </summary>
internal static class ShellCommands
{
    /// <summary>The prompt the session writes before reading each line (3-system's <c>ShellSession.Prompt</c>).</summary>
    public const string Prompt = "os.net> ";

    /// <summary>
    /// Runs <paramref name="commands"/> in one session and calls <paramref name="output"/> with each piece of the output
    /// of the command at that index. Returns when the last one ended, or the session did (<c>exit</c>, <c>reboot</c>).
    /// </summary>
    /// <remarks>
    /// <paramref name="cancellationToken"/> ends the wait at once, but the session sees it only between commands: one
    /// still running (<c>run APP</c>) runs to its end, and its output is dropped.
    /// </remarks>
    /// <exception cref="Exception">A command failed the session (<c>crash</c>).</exception>
    public static async Task RunAsync(IShell shell, IReadOnlyList<string> commands, Func<int, string, Task> output, CancellationToken cancellationToken)
    {
        var writer = new ShellOutput(commands.Count);
        try
        {
            Task session = shell.RunSessionAsync(new StringReader(string.Join('\n', commands) + "\n"), writer, cancellationToken);
            _ = session.ContinueWith(_ => writer.Close(), TaskScheduler.Default);
            await foreach ((int command, string text) in writer.Reader.ReadAllAsync(cancellationToken))
                await output(command, text);
            await session;
        }
        finally
        {
            writer.Close();
        }
    }

    /// <summary>
    /// The session's writer: text after the <c>N</c>th prompt is command <c>N-1</c>'s output, and nothing after the last
    /// command's is kept. Written from the session's thread and from the threads of apps a command started.
    /// </summary>
    /// <remarks>
    /// An app that a command started (<c>start web</c>) forwards its output to this writer for as long as it runs, long
    /// after the request ended: that is dropped, never thrown on, since the throw would land in the app's own
    /// <c>Console.Write</c>.
    /// </remarks>
    internal sealed class ShellOutput(int commands) : TextWriter
    {
        private readonly Channel<(int Command, string Text)> _pieces = Channel.CreateUnbounded<(int, string)>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Lock _lock = new Lock();
        private int _prompts;

        public override Encoding Encoding => Encoding.UTF8;

        public ChannelReader<(int Command, string Text)> Reader => _pieces.Reader;

        public override void Write(char value) => Add(value.ToString());

        public override void Write(char[] buffer, int index, int count) => Add(new string(buffer, index, count));

        public override void Write(string value)
        {
            if (value != Prompt)
            {
                Add(value);
                return;
            }
            lock (_lock)
            {
                if (++_prompts > commands)
                    _pieces.Writer.TryComplete();
            }
        }

        public override void WriteLine(string value) => Add(value + "\n");

        /// <summary>From now on everything is dropped.</summary>
        public override void Close() => _pieces.Writer.TryComplete();

        private void Add(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            lock (_lock)
            {
                if (_prompts > 0)
                    _pieces.Writer.TryWrite((_prompts - 1, text));
            }
        }
    }
}

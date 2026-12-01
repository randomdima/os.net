using Admin;

namespace OsNet.Apps.Tests;

/// <summary>The admin service's framing (Remote-Diagnostics-Plan.md A1): the live log's events and a shell session's output cut at its prompts.</summary>
public class AdminTests
{
    private static LogText Text(long start, string text) => new LogText { Start = start, Text = text };

    [Fact]
    public void LogEventsCarryWholeLinesAndTheirEnd()
    {
        (string events, long cursor) = LogEvents.Next(Text(100, "one\n  two\n\nthr"), 100, 1024);
        Assert.Equal("id: 111\ndata: one\ndata:   two\ndata: \n\n", events);
        Assert.Equal(111, cursor);
    }

    [Fact]
    public void LogEventsWaitForALinesEnd()
    {
        Assert.Equal(("", 7L), LogEvents.Next(Text(7, "os.net> "), 7, 1024));
        Assert.Equal(("", 7L), LogEvents.Next(Text(7, ""), 7, 1024));
    }

    [Fact]
    public void LogEventsSendALineLongerThanARead()
    {
        (string events, long cursor) = LogEvents.Next(Text(0, "abcd"), 0, 4);
        Assert.Equal("id: 4\ndata: abcd\n\n", events);
        Assert.Equal(4, cursor);
    }

    [Fact]
    public void LogEventsSayWhatWasMissedAndWhenTheCursorWasAnotherBoots()
    {
        Assert.Equal(("event: missed\ndata: 40\n\nid: 52\ndata: x\n\n", 52L), LogEvents.Next(Text(50, "x\n"), 10, 1024));
        Assert.Equal(("event: reset\ndata: 0\n\n", 0L), LogEvents.Next(Text(0, "partial"), 900, 1024));
    }

    [Fact]
    public void LogEventsDropCarriageReturns() => Assert.Equal("id: 3\ndata: a\n\n", LogEvents.Next(Text(0, "a\r\n"), 0, 1024).Events);

    [Fact]
    public async Task ShellOutputIsEachCommandsWithoutBannerOrPrompts()
    {
        var shell = new FakeShell();
        var printed = new List<(int, string)>();
        await ShellCommands.RunAsync(shell, ["echo a", "", "echo b"], (command, text) =>
        {
            printed.Add((command, text));
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal([(0, "a\n"), (2, "b\n")], printed);
        shell.Writer.WriteLine("an app the session started, still printing");      // dropped, not thrown
    }

    [Fact]
    public async Task ShellOutputEndsWithASessionThatEndsEarly()
    {
        var printed = new List<string>();
        await ShellCommands.RunAsync(new FakeShell(), ["echo a", "exit", "echo b"], (_, text) =>
        {
            printed.Add(text);
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal(["a\n"], printed);
    }

    [Fact]
    public async Task AnInteractiveSessionHandsOnEverythingAndEndsWithItsLines()
    {
        var lines = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var printed = new System.Text.StringBuilder();
        var echoed = new TaskCompletionSource();
        Task session = ShellCommands.RunInteractiveAsync(new FakeShell(), lines.Reader, text =>
        {
            lock (printed)
            {
                printed.Append(text);
                if (printed.ToString().Contains("a\n"))
                    echoed.TrySetResult();
            }
            return Task.CompletedTask;
        }, CancellationToken.None);
        lines.Writer.TryWrite("echo a");
        await echoed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lines.Writer.TryComplete();                                         // the socket closed
        await session.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("os.net shell. Type 'help' for commands.\nos.net> a\nos.net> ", printed.ToString());
    }

    [Fact]
    public void StatusLinesLoseTheShellsIndent() => Assert.Equal(["gc: 3", "  gen0 1"], StatusReport.Lines("  gc: 3\n    gen0 1\n"));

    /// <summary>The host's session loop (3-system's ShellSession.Run) with <c>echo</c> and <c>exit</c>.</summary>
    private sealed class FakeShell : IShell
    {
        public TextWriter Writer { get; private set; }

        public Task RunSessionAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
        {
            Writer = output;
            return Task.Run(() =>
            {
                output.WriteLine("os.net shell. Type 'help' for commands.");
                while (!cancellationToken.IsCancellationRequested)
                {
                    output.Write(ShellCommands.Prompt);
                    string line = input.ReadLine();
                    if (line == null || line == "exit")
                        return;
                    if (line.StartsWith("echo ", StringComparison.Ordinal))
                        output.WriteLine(line[5..]);
                }
            }, CancellationToken.None);
        }
    }
}

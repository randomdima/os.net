using System.Net;
using Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OsNet.Apps.Logs;

namespace OsNet.Apps.Tests;

/// <summary>The admin service's errors (Remote-Diagnostics-Plan.md A2): which log lines are errors, as the live log, /log and /status see them.</summary>
public class AdminErrorsTests
{
    /// <summary>
    /// Lines as the host, the apps, the engine and the nucleus write them, and each one's severity (<c>-</c>, <c>w</c>,
    /// <c>f</c>, <c>c</c>), with <c>+</c> where it starts an entry.
    /// </summary>
    public static TheoryData<string[], string> Samples => new()
    {
        {
            ["info: OsNet.Host.NetworkService: eth0: 10.0.2.15", "warn: OsNet.Host.NetworkService: eth0: no link after 5 s; trying DHCP anyway", "admin: shell: status"],
            "- w+ -"
        },
        {
            // NucleusLogger: the message, then the exception's ToString() on the lines after it.
            ["fail: OsNet.Host.ShellSessions: A shell session failed", "System.InvalidOperationException: shell crash requested",
             "   at OsNet.Host.ShellSession.Execute(System.String, System.String)", "--- End of stack trace from previous location ---",
             "   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()", "info: OsNet.Host.ShellService: Shell ready"],
            "f+ f f f f -"
        },
        {
            // AppHost: an app's Main, and one of its threads, with an inner exception.
            ["Unhandled exception: System.InvalidOperationException: deliberate failure", "   at OsNet.Apps.Fault.Program.Fail(System.Int32)",
             "fault exited with 255", "Unhandled exception on thread 12 (doomed) of app fault: System.AggregateException: two (one)",
             " ---> System.Exception: one", "   --- End of inner exception stack trace ---", "System.Exception: not after an app's report"],
            "f+ f - f+ f f -"
        },
        {
            // The nucleus: a panic with its registers and stack, then what follows it.
            ["os.net: PANIC: unhandled page fault (vector 14, error 0x0000000000000002)", "  faulting address 0x0000000000000000",
             "  rip=0x1 rsp=0x2 rbp=0x3", "  stack:", "    in 0xffffffff80001234", "", "os.net: boot ok, 812 ms after kernel entry"],
            "c+ c c c c - -"
        },
        {
            ["os.net: unhandled kernel exception: NullReferenceException: x", "  inner: Exception: y", "os.net: app thread 7 ended by an unhandled exception",
             "os.net: NMI hang dump: cpu 0", "crit: OsNet.Host.ShellService: The shell failed 3 times"],
            "f+ f f+ c+ c+"
        },
        {
            // The kernel suites: assertions come before their test's verdict.
            ["[test] gc.basic ...", "    assertion failed: heap grew", "        expected 0x1, actual 0x2", "[test] gc.basic FAILED",
             "[test] gc.other ok (3 ms)", "[test] watchdog: smp.wake did not finish", "[test] summary: 1 passed, 1 failed", "os.net: kernel suites FAILED",
             "os.net: kernel suites PASSED"],
            "- f+ f f+ - c+ - f+ -"
        },
        {
            // An exception logged below warnings is no error, nor are its lines.
            ["info: OsNet.Host.X: retried", "System.IO.IOException: busy", "   at Y.Z()", "dbug: A: b\r"],
            "- - - -"
        },
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void LinesAreClassifiedInOrder(string[] lines, string expected)
    {
        var errors = new LogErrors();
        Assert.Equal(expected, string.Join(" ", lines.Select(line => Code(errors.Next(line)))));
    }

    private static string Code((LogSeverity Severity, bool Starts) line)
        => (line.Severity switch { LogSeverity.Warn => "w", LogSeverity.Fail => "f", LogSeverity.Crit => "c", _ => "-" }) + (line.Starts ? "+" : "");

    [Fact]
    public void ErrorsOfKeepsTheEntriesAndStopsAtTheLastNewline()
    {
        (string kept, int read) = LogEvents.ErrorsOf("info: a: b\nwarn: c: d\nfail: e: f\nSystem.Exception: g\n   at h\ninfo: i", new LogErrors());
        Assert.Equal("warn: c: d\nfail: e: f\nSystem.Exception: g\n   at h\n", kept);
        Assert.Equal(61, read);
    }

    [Fact]
    public void MarkedEventsNameTheErrorsEntries()
    {
        (string events, long cursor) = LogEvents.Next(Text(10, "info: a: b\nwarn: c: d\nwarn: e: f\n   at g\ninfo: h\n"), 10, 1024, LogFilter.Mark, new LogErrors());
        Assert.Equal("id: 21\ndata: info: a: b\n\nevent: warn\nid: 32\ndata: warn: c: d\n\nevent: warn\nid: 51\ndata: warn: e: f\ndata:    at g\n\n" +
            "id: 59\ndata: info: h\n\n", events);
        Assert.Equal(59, cursor);
    }

    [Fact]
    public void ErrorsOnlyEventsSkipTheRestButMoveTheCursor()
    {
        var errors = new LogErrors();
        Assert.Equal(("event: fail\nid: 21\ndata: fail: a: b\n\nid: 29\n\n", 29L), LogEvents.Next(Text(10, "fail: a: b\ninfo: c\n"), 10, 1024, LogFilter.Errors, errors));
        Assert.Equal(("id: 37\n\n", 37L), LogEvents.Next(Text(29, "info: d\n"), 29, 1024, LogFilter.Errors, errors));
    }

    [Fact]
    public void ErrorsOnlyEventsCarryAnEntryAcrossReads()
    {
        var errors = new LogErrors();
        Assert.Equal("event: fail\nid: 11\ndata: fail: a: b\n\n", LogEvents.Next(Text(0, "fail: a: b\nSystem.Exc"), 0, 1024, LogFilter.Errors, errors).Events);
        Assert.Equal("event: fail\nid: 39\ndata: System.Exception: c\ndata:    at d\n\n",
            LogEvents.Next(Text(11, "System.Exception: c\n   at d\n"), 11, 1024, LogFilter.Errors, errors).Events);
    }

    [Fact]
    public void CountsAreEntriesSinceTheOldestLineAndCatchUp()
    {
        var log = new FakeLog("warn: a: b\nfail: c: d\nSystem.Exception: e\n   at f\ninfo: g\nos.net: PANIC: h\n");
        var counts = new LogErrorCounts(log);
        Assert.Equal((log.End, 1, 1, 1), counts.Update());
        log.Append("warn: i: j\nwarn: k");
        Assert.Equal((log.End - "warn: k".Length, 2, 1, 1), counts.Update());
        log.Append(": l\n");
        Assert.Equal((log.End, 3, 1, 1), counts.Update());
    }

    /// <summary>The admin app's logging: an exception a request lets escape reaches the host's loggers as Kestrel reports it, with its stack.</summary>
    [Fact]
    public async Task ARequestsUnhandledExceptionReachesTheHostsLoggers()
    {
        var host = new RecordingLoggers();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        builder.Logging.AddHostLoggers(host);
        await using WebApplication app = builder.Build();
        app.MapGet("/fail", (HttpContext _) => Throw());
        await app.StartAsync();
        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.First();
        using var client = new HttpClient();
        using HttpResponseMessage response = await client.GetAsync(address + "/fail");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        await app.StopAsync();
        (LogLevel level, string category, string text) = Assert.Single(host.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Error, level);
        Assert.StartsWith("Microsoft.AspNetCore.Server.Kestrel", category);
        Assert.Contains("System.InvalidOperationException: a failing request", text);
        Assert.Contains(nameof(Throw), text);
        Assert.DoesNotContain(host.Entries, entry => entry.Level < LogLevel.Warning);
    }

    private static Task Throw() => throw new InvalidOperationException("a failing request");

    private static LogText Text(long start, string text) => new LogText { Start = start, Text = text };

    private sealed class FakeLog(string text) : ILogHistory
    {
        private string _text = text;

        public long End => _text.Length;

        public void Append(string text) => _text += text;

        public LogText Read(long position, int maxCharacters)
        {
            int from = (int)Math.Min(position, _text.Length);
            return new LogText { Start = from, Text = _text.Substring(from, Math.Min(maxCharacters, _text.Length - from)) };
        }
    }

    /// <summary>The host's loggers, as the entries NucleusLogger would write: the message and the exception.</summary>
    private sealed class RecordingLoggers : ILoggerFactory
    {
        public List<(LogLevel Level, string Category, string Text)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(RecordingLoggers loggers, string category) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                lock (loggers.Entries)
                    loggers.Entries.Add((logLevel, category, formatter(state, exception) + "\n" + exception));
            }
        }
    }
}

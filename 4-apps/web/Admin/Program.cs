using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Admin;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Apps.Logs;

// admin [PORT]: os.net's admin service (Remote-Diagnostics-Plan.md A1, A2), started at boot by Apps:Start. Plain HTTP for
// curl and a page for a browser; no authentication (the plan's U5): anyone who reaches the port may run any command. The
// routes are in Usage.
const int DefaultPort = 8081;
const string Usage = """
    os.net admin service (no authentication: trusted LAN only)
      GET  /                   the admin page, for a browser (Accept: text/html); these routes otherwise
      GET  /api                these routes
      GET  /health             "ok" and the boot ID: what the host's supervision checks
      GET  /status             the machine's state as JSON: boot ID, CPUs, memory, GC, uptime, devices, network, apps,
                               the log's errors so far, the image (golden or reloaded, its build ID, its trial)
      GET  /log?from=N       the log's history from position N (default: the oldest kept), as text; X-Log-Start,
                               X-Log-End (where to continue) and X-Log-Missed say what was read
      GET  /log/live?from=N    the log as Server-Sent Events from N (default: what comes next), whole lines; resumes at
                               Last-Event-ID; first an event "boot" (the boot ID), then "missed" (characters no longer
                               kept) and "reset" (N was another boot's, or &boot=ID named another) when they apply
           &errors             on both: only the errors' entries (warn:, fail:, crit:, unhandled exceptions, panics,
                               failed tests); on the live log each is an event named warn, fail or crit
           &errors=mark        on the live log: every line, the errors' entries as those events
      POST /shell              the body's command line (or lines) in a session of the host's shell; the output streams
      GET  /shell/ws           a WebSocket: one interactive session, a text message per line typed, its output back
      POST /input              the virtual keyboard and pointer: the body's lines, one event command each (key CHORD
                               [down|up], type TEXT, move X Y, move-by DX DY, click [X Y] [BUTTON], button BUTTON
                               down|up, wheel DY [DX], wait MS), injected in order as the shell's `input` does;
                               a line's answer streams; the log marks every event injected
      PUT  /files/PATH         the body written to /PATH, under /disk only; answers its bytes and SHA-256 as JSON
      GET  /files/PATH         the file /PATH;  DELETE /files/PATH  removes it, under /disk only
      GET  /screen?scale=N     what the display shows, as a PNG, read from the memory scanned out; scale 2 to 8 gives
                               each N×N block's mean; X-Screen says the size and what was shown, Server-Timing the
                               read and the encoding; 409 when what is shown cannot be read back
    Every answer carries X-Boot-Id.
    """;
// A read of the log: a chunk of the history (MiB-sized, 1-boot's Log) at a time.
const int LogChunk = 256 * 1024;
const int MaxCommandCharacters = 64 * 1024;

long startedAt = Environment.TickCount64;
int port = args.Length > 0 && int.TryParse(args[0], out int requested) ? requested : DefaultPort;
IServiceProvider os = OsNet.Runtime.App.Services;
var shell = (IShell)os.GetService(typeof(IShell));
var status = (ISystemStatus)os.GetService(typeof(ISystemStatus));
var apps = (IAppManager)os.GetService(typeof(IAppManager));
var log = (ILogHistory)os.GetService(typeof(ILogHistory));
var screen = (OsNet.Devices.IScreenCapture)os.GetService(typeof(OsNet.Devices.IScreenCapture));
var hostLoggers = (ILoggerFactory)os.GetService(typeof(ILoggerFactory));
var errorCounts = new LogErrorCounts(log);
byte[] page = ReadPage();
string bootId = status.Sample().BootId;
long appStartedAt = apps.Find(OsNet.Runtime.App.Current.Id.ToString())?.StartedAt ?? startedAt;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

// The empty builder: no configuration files (and their watchers), no logging; Kestrel, routing and the host's loggers
// are added explicitly.
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = args });
builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.ListenAnyIP(port));
builder.Services.AddRoutingCore();
builder.Logging.AddHostLoggers(hostLoggers);
var app = builder.Build();
OsNet.Runtime.App.Current.Stopping.Register(app.Lifetime.StopApplication);

app.Use((context, next) =>
{
    context.Response.Headers["X-Boot-Id"] = bootId;
    return next(context);
});
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

// The page for a browser, the routes for curl (whose Accept is */*).
app.MapGet("/", async context =>
{
    if (!context.Request.Headers.Accept.Any(accept => accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)))
    {
        await context.Response.WriteAsync(Usage);
        return;
    }
    context.Response.ContentType = "text/html; charset=utf-8";
    context.Response.Headers.CacheControl = "no-cache";
    await context.Response.Body.WriteAsync(page, context.RequestAborted);
});

app.MapGet("/api", () => Usage);

// The host's supervision asks here (Apps.Supervise=admin@8081/health): an answer means Kestrel and routing still serve.
app.MapGet("/health", () => $"ok {bootId}\n");

app.MapGet("/status", async context =>
{
    using CancellationTokenSource stopping = Stopping(context);
    object report = await StatusReport.SampleAsync(status, apps, shell, errorCounts, stopping.Token);
    context.Response.ContentType = "application/json; charset=utf-8";
    await context.Response.WriteAsync(JsonSerializer.Serialize(report, json) + "\n", stopping.Token);
});

app.MapGet("/log", async context =>
{
    string error = Position(context.Request.Query["from"], out long from);
    string filterError = Filter(context, out LogFilter filter);
    if ((error ?? filterError ?? (filter == LogFilter.Mark ? "errors=mark is for /log/live" : null)) is { } invalid)
    {
        await BadRequest(context, invalid);
        return;
    }
    LogErrors errors = filter == LogFilter.Errors ? new LogErrors() : null;
    var text = new StringBuilder();
    long start = -1, end = from;
    while (true)
    {
        LogText read = log.Read(end, LogChunk);
        if (start < 0)
            start = read.Start;
        if (errors == null)
        {
            text.Append(read.Text);
            end = read.End;
        }
        else
        {
            (string kept, int consumed) = LogEvents.ErrorsOf(read.Text, errors);
            text.Append(kept);
            end = consumed == 0 && read.Text.Length == LogChunk ? read.End : read.Start + consumed;    // a line longer than a read is skipped
        }
        if (read.Text.Length < LogChunk)
            break;
    }
    context.Response.ContentType = "text/plain; charset=utf-8";
    context.Response.Headers["X-Log-Start"] = start.ToString();
    context.Response.Headers["X-Log-End"] = end.ToString();
    context.Response.Headers["X-Log-Missed"] = Math.Max(0, start - from).ToString();
    await context.Response.WriteAsync(text.ToString(), context.RequestAborted);
});

app.MapGet("/log/live", async context =>
{
    string lastEventId = context.Request.Headers["Last-Event-ID"];
    string from = string.IsNullOrEmpty(lastEventId) ? context.Request.Query["from"] : lastEventId;
    string error = Position(from, out long cursor);
    string filterError = Filter(context, out LogFilter filter);
    if ((error ?? filterError) is { } invalid)
    {
        await BadRequest(context, invalid);
        return;
    }
    string boot = context.Request.Query["boot"];
    if (!string.IsNullOrEmpty(boot) && boot != bootId)
        cursor = long.MaxValue;                                                       // another boot's position: reset
    else if (string.IsNullOrEmpty(from))
        cursor = log.End;
    LogErrors errors = filter == LogFilter.All ? null : new LogErrors();
    using CancellationTokenSource stoppingSource = Stopping(context);
    CancellationToken stopping = stoppingSource.Token;
    context.Response.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    long quietSince = Environment.TickCount64;
    try
    {
        await context.Response.WriteAsync($"retry: 2000\nevent: boot\ndata: {bootId}\n\n", stopping);
        await context.Response.Body.FlushAsync(stopping);
        while (true)
        {
            LogText read = log.Read(cursor, LogChunk);
            (string events, long next) = LogEvents.Next(read, cursor, LogChunk, filter, errors);
            cursor = next;
            if (events.Length > 0)
            {
                await context.Response.WriteAsync(events, stopping);
                await context.Response.Body.FlushAsync(stopping);
                quietSince = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - quietSince > 15_000)
            {
                await context.Response.WriteAsync(": keep-alive\n\n", stopping);      // finds a client that left
                await context.Response.Body.FlushAsync(stopping);
                quietSince = Environment.TickCount64;
            }
            if (read.Text.Length < LogChunk)
                await Task.Delay(100, stopping);                                      // the terminal's own pace (OsNet.Platform.Terminal)
        }
    }
    catch (OperationCanceledException)
    {
    }
});

app.MapPost("/shell", async context =>
{
    string body;
    using (var reader = new StreamReader(context.Request.Body))
    {
        char[] buffer = new char[MaxCommandCharacters + 1];
        int length = await reader.ReadBlockAsync(buffer, context.RequestAborted);
        if (length > MaxCommandCharacters)
        {
            await BadRequest(context, $"at most {MaxCommandCharacters} characters of commands");
            return;
        }
        body = new string(buffer, 0, length);
    }
    string[] commands = body.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0).ToArray();
    if (commands.Length == 0)
    {
        await BadRequest(context, "the body is the command line: curl --data-binary status http://ADDRESS:PORT/shell");
        return;
    }
    foreach (string command in commands)
        Console.WriteLine($"admin: shell: {command}");
    using CancellationTokenSource stoppingSource = Stopping(context);
    CancellationToken stopping = stoppingSource.Token;
    context.Response.ContentType = "text/plain; charset=utf-8";
    try
    {
        await ShellCommands.RunAsync(shell, commands, async (_, text) =>
        {
            await context.Response.WriteAsync(text, stopping);
            await context.Response.Body.FlushAsync(stopping);
        }, stopping);
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception e) when (!stopping.IsCancellationRequested)
    {
        await context.Response.WriteAsync($"shell: {e.Message}\n", stopping);
    }
});

// The virtual HID (GPU-Device-Plan.md R12): each line is the shell's `input LINE`, all in one session so they keep their order.
app.MapPost("/input", async context =>
{
    string body = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
    string[] events = body.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0 && line[0] != '#').ToArray();
    if (body.Length > MaxCommandCharacters || events.Length == 0)
    {
        await BadRequest(context, $"the body is event lines (at most {MaxCommandCharacters} characters): curl --data-binary 'key ctrl+alt+backspace' http://ADDRESS:PORT/input");
        return;
    }
    Console.WriteLine($"admin: input: {events.Length} lines");
    using CancellationTokenSource stoppingSource = Stopping(context);
    CancellationToken stopping = stoppingSource.Token;
    context.Response.ContentType = "text/plain; charset=utf-8";
    try
    {
        await ShellCommands.RunAsync(shell, events.Select(line => "input " + line).ToArray(), async (_, text) =>
        {
            await context.Response.WriteAsync(text, stopping);
            await context.Response.Body.FlushAsync(stopping);
        }, stopping);
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception e) when (!stopping.IsCancellationRequested)
    {
        await context.Response.WriteAsync($"shell: {e.Message}\n", stopping);
    }
});

FileRoutes.Map(app);
ScreenRoute.Map(app, screen);

// One interactive session per socket: closing the socket ends the session, and the session's end closes the socket.
app.Map("/shell/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        await BadRequest(context, "a WebSocket: one shell session, a text message per command line, its output back");
        return;
    }
    using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
    using CancellationTokenSource stoppingSource = Stopping(context);
    CancellationToken stopping = stoppingSource.Token;
    var lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
    Task receiving = ReceiveLinesAsync(socket, lines.Writer, stopping);
    (WebSocketCloseStatus Status, string Reason) closing = (WebSocketCloseStatus.NormalClosure, "the session ended");
    try
    {
        await ShellCommands.RunInteractiveAsync(shell, lines.Reader,
            text => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, stopping), stopping);
    }
    catch (Exception e) when (e is OperationCanceledException or WebSocketException)
    {
    }
    catch (Exception e) when (!stopping.IsCancellationRequested)
    {
        closing = (WebSocketCloseStatus.InternalServerError, "the session failed");
        await socket.SendAsync(Encoding.UTF8.GetBytes($"\nshell: {e.Message}\n"), WebSocketMessageType.Text, true, stopping);
    }
    finally
    {
        lines.Writer.TryComplete();
    }
    try
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            await socket.CloseOutputAsync(closing.Status, closing.Reason, stopping);
        await receiving;
    }
    catch (Exception e) when (e is OperationCanceledException or WebSocketException)
    {
    }
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    SystemStatus sample = status.Sample();
    Console.WriteLine($"admin: listening on port {port} ({Environment.TickCount64 - appStartedAt} ms after its start, " +
        $"{sample.UptimeNanoseconds / 1_000_000} ms after boot; boot {bootId})");
    _ = AnnounceAddressAsync(app.Lifetime.ApplicationStopping);
});
app.Run();
return 0;

// Where to reach it, once DHCP has given the machine an address: the line the device's screen shows.
async Task AnnounceAddressAsync(CancellationToken stopping)
{
    try
    {
        string address;
        while ((address = status.Sample().NetworkAddress) == null)
            await Task.Delay(500, stopping);
        Console.WriteLine($"admin: http://{address}:{port}/");
    }
    catch (OperationCanceledException)
    {
    }
}

// admin.html, embedded by Admin.csproj.
static byte[] ReadPage()
{
    using Stream stream = typeof(Program).Assembly.GetManifestResourceStream("admin.html")
        ?? throw new InvalidOperationException("admin.html is not among admin.dll's manifest resources");
    var page = new byte[stream.Length];
    stream.ReadExactly(page);
    return page;
}

// The request's end or the app's, for a stream or a command to wait on. Disposed with the request: otherwise each one
// stays registered with the app's token.
CancellationTokenSource Stopping(HttpContext context)
    => CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping);

// The socket's text messages as command lines (a message may hold several), each logged as POST /shell's are; the lines
// end with the socket's close.
static async Task ReceiveLinesAsync(WebSocket socket, ChannelWriter<string> lines, CancellationToken stopping)
{
    var message = new MemoryStream();
    byte[] buffer = new byte[4096];
    try
    {
        while (true)
        {
            WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, stopping);
            if (received.MessageType == WebSocketMessageType.Close)
                return;
            message.Write(buffer, 0, received.Count);
            if (message.Length > MaxCommandCharacters)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, $"at most {MaxCommandCharacters} characters a message", stopping);
                return;
            }
            if (!received.EndOfMessage)
                continue;
            string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            foreach (string line in text.TrimEnd('\n').Split('\n'))
            {
                string command = line.Trim();
                if (command.Length != 0)
                    Console.WriteLine($"admin: shell: {command}");
                lines.TryWrite(command);
            }
        }
    }
    catch (Exception e) when (e is OperationCanceledException or WebSocketException)
    {
    }
    finally
    {
        lines.TryComplete();
    }
}

// errors= on /log and /log/live: absent, every line; present (empty, 1, only), the errors alone; mark, every line with the
// errors marked. Null, or why the value is none of these.
static string Filter(HttpContext context, out LogFilter filter)
{
    filter = LogFilter.All;
    if (!context.Request.Query.TryGetValue("errors", out var values))
        return null;
    string value = values.ToString();
    filter = value switch
    {
        "" or "1" or "only" => LogFilter.Errors,
        "mark" => LogFilter.Mark,
        _ => LogFilter.All,
    };
    return filter == LogFilter.All ? $"errors={value}: errors, errors=only or errors=mark" : null;
}

// A log position from a query or a header, 0 when absent; null, or why it is not one.
static string Position(string text, out long position)
{
    position = 0;
    return string.IsNullOrEmpty(text) || long.TryParse(text, out position) && position >= 0 ? null : $"{text}: not a log position (a number from 0)";
}

static Task BadRequest(HttpContext context, string message)
{
    context.Response.StatusCode = StatusCodes.Status400BadRequest;
    return context.Response.WriteAsync(message + "\n");
}

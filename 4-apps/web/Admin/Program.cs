using System.Text.Json;
using Admin;
using OsNet.Apps;

// admin [PORT]: os.net's admin service (Remote-Diagnostics-Plan.md A1), started at boot by Apps:Start. Plain HTTP for curl;
// no authentication (the plan's U5): anyone who reaches the port may run any command. The routes are in Usage.
const int DefaultPort = 8081;
const string Usage = """
    os.net admin service (no authentication: trusted LAN only)
      GET  /status             the machine's state as JSON: boot ID, CPUs, memory, GC, uptime, devices, network, apps
      GET  /log?from=N         the log's history from position N (default: the oldest kept), as text; X-Log-Start,
                               X-Log-End (where to continue) and X-Log-Missed say what was read
      GET  /log/live?from=N    the log as Server-Sent Events from N (default: what comes next), whole lines; resumes at
                               Last-Event-ID; events "missed" (characters no longer kept) and "reset" (N was another boot's)
      POST /shell              the body's command line (or lines) in a session of the host's shell; the output streams
      PUT  /files/PATH         the body written to /PATH, under /disk only; answers its bytes and SHA-256 as JSON
      GET  /files/PATH         the file /PATH;  DELETE /files/PATH  removes it, under /disk only
    Every answer carries X-Boot-Id.
    """;
// A read of the log: today's whole history (64 KiB) at once.
const int LogChunk = 64 * 1024;
const int MaxCommandCharacters = 64 * 1024;

long startedAt = Environment.TickCount64;
int port = args.Length > 0 && int.TryParse(args[0], out int requested) ? requested : DefaultPort;
IServiceProvider os = OsNet.Runtime.App.Services;
var shell = (IShell)os.GetService(typeof(IShell));
var status = (ISystemStatus)os.GetService(typeof(ISystemStatus));
var apps = (IAppManager)os.GetService(typeof(IAppManager));
var log = (ILogHistory)os.GetService(typeof(ILogHistory));
string bootId = status.Sample().BootId;
long appStartedAt = apps.Find(OsNet.Runtime.App.Current.Id.ToString())?.StartedAt ?? startedAt;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

// The empty builder: no configuration files (and their watchers), no logging; Kestrel and routing are added explicitly.
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = args });
builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.ListenAnyIP(port));
builder.Services.AddRoutingCore();
var app = builder.Build();
OsNet.Runtime.App.Current.Stopping.Register(app.Lifetime.StopApplication);

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Boot-Id"] = bootId;
    try
    {
        await next(context);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        Console.WriteLine($"admin: {context.Request.Method} {context.Request.Path} failed: {e}");     // the empty builder has no logging
        throw;
    }
});

app.MapGet("/", () => Usage);

app.MapGet("/status", async context =>
{
    using CancellationTokenSource stopping = Stopping(context);
    object report = await StatusReport.SampleAsync(status, apps, shell, stopping.Token);
    context.Response.ContentType = "application/json; charset=utf-8";
    await context.Response.WriteAsync(JsonSerializer.Serialize(report, json) + "\n", stopping.Token);
});

app.MapGet("/log", async context =>
{
    if (Position(context.Request.Query["from"], out long from) is { } error)
    {
        await BadRequest(context, error);
        return;
    }
    var text = new System.Text.StringBuilder();
    long start = -1, end = from;
    while (true)
    {
        LogText read = log.Read(end, LogChunk);
        if (start < 0)
            start = read.Start;
        text.Append(read.Text);
        end = read.End;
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
    if (Position(from, out long cursor) is { } error)
    {
        await BadRequest(context, error);
        return;
    }
    if (string.IsNullOrEmpty(from))
        cursor = log.End;
    using CancellationTokenSource stoppingSource = Stopping(context);
    CancellationToken stopping = stoppingSource.Token;
    context.Response.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    long quietSince = Environment.TickCount64;
    try
    {
        await context.Response.Body.FlushAsync(stopping);
        while (true)
        {
            LogText read = log.Read(cursor, LogChunk);
            (string events, long next) = LogEvents.Next(read, cursor, LogChunk);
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

FileRoutes.Map(app);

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

// The request's end or the app's, for a stream or a command to wait on. Disposed with the request: otherwise each one
// stays registered with the app's token.
CancellationTokenSource Stopping(HttpContext context)
    => CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping);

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

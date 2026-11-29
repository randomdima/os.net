// Serves until a request for /quit, or until the app manager stops it (its token). The empty builder skips configuration files (and their file watchers) and
// logging; Kestrel and routing are added explicitly.
var started = System.Diagnostics.Stopwatch.StartNew();
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = args });
builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.ListenAnyIP(8080));
builder.Services.AddRoutingCore();
var app = builder.Build();

int requests = 0;
app.Use(async (context, next) =>
{
    Interlocked.Increment(ref requests);
    try
    {
        await next(context);
    }
    catch (Exception e)
    {
        Console.WriteLine($"web: {context.Request.Path} failed: {e}");      // the empty builder has no logging
        throw;
    }
});
app.MapGet("/", () => $"Hello from ASP.NET Core on os.net (request {Volatile.Read(ref requests)}, {Environment.ProcessorCount} CPUs)");
app.MapGet("/json", () => new { Os = "os.net", Runtime = Environment.Version.ToString(), Requests = Volatile.Read(ref requests) });
app.MapGet("/quit", (IHostApplicationLifetime lifetime) =>
{
    lifetime.StopApplication();
    return "stopping";
});

OsNet.Runtime.App.Current?.Stopping.Register(app.Lifetime.StopApplication);
app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"web: listening on port 8080 (started in {started.ElapsedMilliseconds} ms)"));
app.Run();
Console.WriteLine($"web: stopped after {requests} requests");
return 0;

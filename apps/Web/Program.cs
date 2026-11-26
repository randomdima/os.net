// Serves until a request for /quit. The empty builder skips configuration files (and their file watchers) and
// logging; Kestrel and routing are added explicitly.
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = args });
builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.ListenAnyIP(8080));
builder.Services.AddRoutingCore();
var app = builder.Build();

int requests = 0;
app.MapGet("/", () => $"Hello from ASP.NET Core on os.net (request {Interlocked.Increment(ref requests)}, {Environment.ProcessorCount} CPUs)");
app.MapGet("/json", () => new { Os = "os.net", Runtime = Environment.Version.ToString(), Requests = requests });
app.MapGet("/quit", (IHostApplicationLifetime lifetime) =>
{
    lifetime.StopApplication();
    return "stopping";
});

Console.WriteLine("web: listening on port 8080");
app.Run();
Console.WriteLine($"web: stopped after {requests} requests");
return 0;

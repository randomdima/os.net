using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

// A Generic Host whose hosted service greets a configured number of times, then stops the host.
var started = Stopwatch.StartNew();
HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Greeter:Name"] = "os.net",
    ["Greeter:Count"] = "3",
});
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.ColorBehavior = LoggerColorBehavior.Disabled;
});
builder.Services.Configure<GreeterOptions>(builder.Configuration.GetSection("Greeter"));
builder.Services.AddSingleton<GreetingCounter>();
builder.Services.AddHostedService<Greeter>();

using IHost host = builder.Build();
GreetingCounter counter = host.Services.GetRequiredService<GreetingCounter>();       // RunAsync disposes the services
IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStarted.Register(() => Console.WriteLine($"generichost: started in {started.ElapsedMilliseconds} ms"));
if (AppContext.GetData("OsNet.System") != null)
    StopWithAppManager(lifetime);
lifetime.ApplicationStopped.Register(() => Console.WriteLine("generichost: stopped"));
await host.RunAsync();
int greetings = counter.Value;
Console.WriteLine($"generichost: {greetings} greetings in {started.ElapsedMilliseconds} ms");
return 0;

// os.net's stop request only there (OS-Plan.md §3.14): elsewhere OsNet.Runtime need not be beside the app.
[MethodImpl(MethodImplOptions.NoInlining)]
static void StopWithAppManager(IHostApplicationLifetime lifetime) => OsNet.Runtime.App.Current?.Stopping.Register(lifetime.StopApplication);

public sealed class GreeterOptions
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

public sealed class GreetingCounter
{
    private int _value;

    public int Value => Volatile.Read(ref _value);

    public void Increment() => Interlocked.Increment(ref _value);
}

public sealed class Greeter(IOptions<GreeterOptions> options, GreetingCounter counter, IHostApplicationLifetime lifetime, ILogger<Greeter> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (int i = 1; i <= options.Value.Count; i++)
        {
            logger.LogInformation("Hello, {Name} ({Number} of {Count})", options.Value.Name, i, options.Value.Count);
            counter.Increment();
            await Task.Delay(10, stoppingToken);
        }
        lifetime.StopApplication();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Stopping after {Greetings} greetings", counter.Value);
        await base.StopAsync(cancellationToken);
    }
}

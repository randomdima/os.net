using BlazorNative.Components;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using SystemMonitor;
using SystemMonitor.Components;

// system-monitor: the machine's state for people (Desktop-Plan.md §2, DT5), a stock Blazor app on Blazor Native's hosting
// model. Run alone it opens a window; as a view of the desktop it renders into the desktop's tab. Either way it reads the
// host's contracts from the os.net app it runs in: its own, or, as a view, the desktop's (§4.3).
IServiceProvider os = OsNet.Runtime.App.Services;
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
builder.RootComponents.AddDocument<App>();
foreach (Type contract in (Type[])[typeof(ISystemStatusHistory), typeof(IAppMetrics), typeof(IAppManager), typeof(ISystemInformation), typeof(ILogHistory)])
    builder.Services.AddSingleton(contract, os.GetService(contract) ?? throw new InvalidOperationException($"the host gives no {contract.Name}"));
builder.Services.AddSingleton(new MonitorHost((os.GetService(typeof(IAppEnvironment)) as IAppEnvironment)?.Id ?? 0))
    .AddSingleton<MonitorFeed>();
return builder.Build().Run();

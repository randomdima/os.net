using BlazorNative.Components;
using Desktop;
using Microsoft.Extensions.Configuration;
using OsNet.Apps;
using OsNet.Devices;

// desktop [SECONDS] [--Theme=dark|light] [--Sidebar=collapsed]: os.net's desktop (Desktop-Plan.md), a stock Blazor app on
// Blazor Native's hosting model: tabs of the home screen and the apps chosen there, beside a sidebar of system widgets.
// Ends after SECONDS when given.
IServiceProvider host = OsNet.Runtime.App.Services;
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
DesktopStartup.Configure(builder, (IAppManager)host.GetService(typeof(IAppManager)), (ISystemStatus)host.GetService(typeof(ISystemStatus)),
    host.GetService(typeof(IAppEnvironment)) as IAppEnvironment);
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : builder.Configuration.GetValue("Seconds", 0);
BlazorNativeHost desktop = builder.Build();
DesktopStartup.Report(desktop.Services);
return desktop.Run(seconds);

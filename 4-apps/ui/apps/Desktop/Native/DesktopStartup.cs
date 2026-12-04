using BlazorNative.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Devices;

namespace Desktop;

/// <summary>
/// The desktop's native startup (Blazor Native's hosting model): its document, the host's contracts it reads, and the
/// native side of its own interfaces. Configuration: <c>--Theme=dark|light</c>, <c>--Sidebar=collapsed</c>,
/// <c>--Manifests=DIR</c> (the apps' manifests, <c>/disk/apps/</c> by default).
/// </summary>
public static class DesktopStartup
{
    public const string Manifests = "/disk/apps/";

    public static void Configure(BlazorNativeHostBuilder builder, IAppManager apps, ISystemStatus status, IAppEnvironment self = null, TimeProvider time = null)
    {
        builder.AppName = "desktop";
        builder.RootComponents.AddDocument<DesktopPage>();
        IConfiguration configuration = builder.Configuration;
        builder.Services.AddSingleton(apps).AddSingleton(status).AddSingleton(time ?? TimeProvider.System)
            .AddSingleton(provider => new DesktopStatus(status, apps, provider.GetRequiredService<TimeProvider>(), self))
            .AddSingleton<IAppCatalog>(_ => new NativeAppCatalog(apps, configuration["Manifests"] ?? Manifests))
            .AddSingleton<NativeDesktopHost>()
            .AddSingleton<IDesktopHost>(provider => provider.GetRequiredService<NativeDesktopHost>())
            .AddSingleton(new DesktopOptions
            {
                Theme = ThemeSheet.Parse(configuration["Theme"]) ?? DesktopTheme.Dark,
                SidebarCollapsed = string.Equals(configuration["Sidebar"], "collapsed", StringComparison.OrdinalIgnoreCase),
            });
        if (self != null)
            builder.Services.AddSingleton(self);
    }

    /// <summary>What the desktop starts with, for the log: the apps it found and the clock's source (Desktop-Plan §6).</summary>
    public static void Report(IServiceProvider services)
    {
        var catalog = services.GetRequiredService<IAppCatalog>();
        Console.WriteLine($"desktop: {catalog.Apps.Count} apps installed, {catalog.Apps.Count(app => app.Listed)} with a manifest");
        WidgetReadings now = services.GetRequiredService<DesktopStatus>().Current;
        Console.WriteLine($"desktop: clock: {now.Now:yyyy-MM-dd HH:mm:ss} {now.Zone} (wall time the host's; time zone {TimeZoneInfo.Local.Id}, the runtime's)");
    }
}

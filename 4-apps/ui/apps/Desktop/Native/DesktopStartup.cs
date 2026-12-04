using System.Diagnostics.CodeAnalysis;
using System.Net;
using BlazorNative.Components;
using BlazorNative.WebMirror;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Devices;

namespace Desktop;

/// <summary>
/// The desktop's native startup (Blazor Native's hosting model): its document, the host's contracts it reads, the apps'
/// views, the web mirror by its mode, and the native side of its own interfaces. Configuration:
/// <list type="bullet">
/// <item><c>--Theme=dark|light</c>, <c>--Sidebar=collapsed</c>;</item>
/// <item><c>--Manifests=DIR</c>: the apps' folder, with their manifests and assemblies (<c>/disk/apps/</c> by default);</item>
/// <item><c>--Apps:NAME=PATH</c>: an app's main assembly elsewhere than that folder (the development host's);</item>
/// <item><c>--Mirror=off|on|PORT|ADDRESS:PORT</c>: the web mirror (Desktop-Plan §4.4, until the settings store holds the
/// mode, DT6); <c>on</c> serves on the loopback at a free port. Off by default.</item>
/// </list>
/// </summary>
public static class DesktopStartup
{
    public const string Manifests = "/disk/apps/";

    public static void Configure(BlazorNativeHostBuilder builder, IAppManager apps, ISystemStatus status, IAppEnvironment self = null, TimeProvider time = null)
    {
        builder.AppName = "desktop";
        builder.RootComponents.AddDocument<DesktopPage>();
        IConfiguration configuration = builder.Configuration;
        string folder = configuration["Manifests"] ?? Manifests;
        var catalog = new NativeAppCatalog(apps, folder);
        builder.Services.AddSingleton(apps).AddSingleton(status).AddSingleton(time ?? TimeProvider.System)
            .AddSingleton(provider => new DesktopStatus(status, apps, provider.GetRequiredService<TimeProvider>(), self))
            .AddSingleton<IAppCatalog>(catalog)
            .AddSingleton(AddViews(builder, catalog, folder))
            .AddSingleton<NativeDesktopViews>()
            .AddSingleton<IDesktopViews>(provider => provider.GetRequiredService<NativeDesktopViews>())
            .AddSingleton<NativeDesktopHost>()
            .AddSingleton<IDesktopHost>(provider => provider.GetRequiredService<NativeDesktopHost>())
            .AddSingleton(new DesktopOptions
            {
                Theme = ThemeSheet.Parse(configuration["Theme"]) ?? DesktopTheme.Dark,
                SidebarCollapsed = string.Equals(configuration["Sidebar"], "collapsed", StringComparison.OrdinalIgnoreCase),
            });
        if (self != null)
            builder.Services.AddSingleton(self);
        if (MirrorOf(configuration["Mirror"]) is { } mirror)
            builder.Services.AddWebMirror(options => (options.Address, options.Port) = mirror);
    }

    /// <summary>
    /// Every installed app whose manifest says it has a view, added to the host's views by its main assembly's path:
    /// <c>--Apps:NAME=PATH</c>, else <c>NAME.dll</c> in the apps' folder.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "the desktop is not trimmed; its apps are loaded by path as os.net loads apps")]
    public static ViewPaths AddViews(BlazorNativeHostBuilder builder, IAppCatalog catalog, string folder)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (AppEntry app in catalog.Apps.Where(app => app.HasView))
        {
            string path = Path.GetFullPath(builder.Configuration["Apps:" + app.Name] ?? Path.Combine(folder, app.Name + ".dll"));
            builder.Views.Add(app.Name, path);
            paths[app.Name] = path;
        }
        return new ViewPaths(paths);
    }

    /// <summary>The mirror's address and port for <c>--Mirror</c>; null for off.</summary>
    public static (IPAddress Address, int Port)? MirrorOf(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode) || mode.Trim().ToLowerInvariant() is "off" or "false" or "no" or "0")
            return null;
        mode = mode.Trim();
        if (mode.Equals("on", StringComparison.OrdinalIgnoreCase))
            return (IPAddress.Loopback, 0);
        if (int.TryParse(mode, out int port))
            return (IPAddress.Loopback, port);
        if (IPEndPoint.TryParse(mode, out IPEndPoint endpoint))
            return (endpoint.Address, endpoint.Port);
        Console.WriteLine($"desktop: --Mirror={mode} is neither off, on, a port nor ADDRESS:PORT: the mirror is off");
        return null;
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

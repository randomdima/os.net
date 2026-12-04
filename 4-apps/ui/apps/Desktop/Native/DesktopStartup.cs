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
/// views, the web mirror by its mode, and the native side of its own interfaces. The theme and the sidebar's state are the
/// settings store's (<see cref="DesktopSettings"/>). Configuration:
/// <list type="bullet">
/// <item><c>--Manifests=DIR</c>: the apps' folder, with their manifests and assemblies (<c>/disk/apps/</c> by default);</item>
/// <item><c>--Apps:NAME=PATH</c>: an app's main assembly elsewhere than that folder (the development host's);</item>
/// <item><c>--Mirror=off|on|PORT|ADDRESS:PORT</c>: the web mirror for this run, over the settings store's mode
/// (Desktop-Plan §4.4); <c>on</c> serves on the loopback at a free port.</item>
/// </list>
/// The remote mode is the settings store's <c>remote.mode</c> with <c>remote.mirror.address</c> and <c>.port</c> (their
/// defaults the image's <c>config</c>), read once at start: Blazor Native's mirror is a page companion registered before
/// the host is built, with no way to start or stop it on a running page, so a change applies at the desktop's next start
/// (Desktop-Plan §9, DT7).
/// </summary>
public static class DesktopStartup
{
    public const string Manifests = "/disk/apps/";

    public static void Configure(BlazorNativeHostBuilder builder, IAppManager apps, ISystemStatus status, ISettingsStore settings,
        IAppEnvironment self = null, TimeProvider time = null, IAppMetrics metrics = null)
    {
        builder.AppName = "desktop";
        builder.RootComponents.AddDocument<DesktopPage>();
        IConfiguration configuration = builder.Configuration;
        string folder = configuration["Manifests"] ?? Manifests;
        var catalog = new NativeAppCatalog(apps, folder);
        builder.Services.AddSingleton(apps).AddSingleton(status).AddSingleton(settings).AddSingleton(time ?? TimeProvider.System)
            .AddSingleton(provider => new DesktopStatus(status, apps, provider.GetRequiredService<TimeProvider>(), self, metrics))
            .AddSingleton<DesktopSettings>()
            .AddSingleton<IAppCatalog>(catalog)
            .AddSingleton(AddViews(builder, catalog, folder))
            .AddSingleton<NativeDesktopViews>()
            .AddSingleton<IDesktopViews>(provider => provider.GetRequiredService<NativeDesktopViews>())
            .AddSingleton<NativeDesktopHost>()
            .AddSingleton<IDesktopHost>(provider => provider.GetRequiredService<NativeDesktopHost>());
        if (self != null)
            builder.Services.AddSingleton(self);
        RemoteChoice remote = RemoteOf(configuration["Mirror"], settings);
        if (remote.Mirrors)
            builder.Services.AddWebMirror(options => (options.Address, options.Port) = (remote.Address, remote.Port));
        builder.Services.AddSingleton(remote)
            .AddSingleton(provider => new NativeDesktopRemote(remote, remote.Mirrors ? provider.GetRequiredService<WebMirrorService>() : null, settings,
                provider.GetRequiredService<DesktopStatus>()))
            .AddSingleton<IDesktopRemote>(provider => provider.GetRequiredService<NativeDesktopRemote>());
    }

    /// <summary>
    /// The remote mode for this start: <paramref name="mirror"/> (<c>--Mirror</c>) when given, for the mirror alone, else
    /// the settings store's <c>remote.mode</c> and the mirror's address and port; local without a store.
    /// </summary>
    public static RemoteChoice RemoteOf(string mirror, ISettingsStore settings)
    {
        string stored = settings?.Get(SettingKeys.RemoteMode) ?? "local";
        bool web = stored is "web" or "mirror+web";
        if (!string.IsNullOrWhiteSpace(mirror))
        {
            (IPAddress Address, int Port)? endpoint = MirrorOf(mirror);
            return new RemoteChoice(RemoteChoice.ModeOf(endpoint != null, web), endpoint?.Address, endpoint?.Port ?? 0, FromSettings: false);
        }
        if (stored is not ("mirror" or "mirror+web"))
            return new RemoteChoice(stored, null, 0, FromSettings: settings != null);
        IPAddress address = IPAddress.TryParse(settings.Get(SettingKeys.RemoteMirrorAddress), out IPAddress parsed) ? parsed : IPAddress.Any;
        int port = int.TryParse(settings.Get(SettingKeys.RemoteMirrorPort), out int number) ? number : DefaultMirrorPort;
        return new RemoteChoice(stored, address, port, FromSettings: true);
    }

    /// <summary>The mirror's port when the store gives none: its built-in default (Desktop-Plan §9, DT6).</summary>
    public const int DefaultMirrorPort = 8082;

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
        Console.WriteLine($"desktop: remote: {services.GetRequiredService<RemoteChoice>()}");
        Console.WriteLine($"desktop: clock: {now.Now:yyyy-MM-dd HH:mm:ss} {now.Zone} (wall time the host's; time zone {TimeZoneInfo.Local.Id}, the runtime's)");
    }
}

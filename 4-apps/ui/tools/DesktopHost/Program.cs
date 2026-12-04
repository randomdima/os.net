using BlazorNative.App;
using BlazorNative.Components;
using Desktop;
using Desktop.Development;
using Microsoft.Extensions.Configuration;

// desktop-host [--Mirror=on|PORT|ADDRESS:PORT] [--Seconds=N] [--Settings=FILE] [--Apps:NAME=PATH ...] [the desktop's
// options]: os.net's desktop on the development machine (Desktop-Plan.md §3.6), through its own native startup over fake
// system services, with Calculator, System Monitor, Settings and UI demo as views by path from this build. --Settings
// keeps the settings store's values in FILE across runs (memory only without). In a Wayland session (or under X) it opens a window;
// elsewhere it runs headless, as BLAZOR_NATIVE_PLATFORM=Headless does. --Mirror=on serves it to browsers on this machine.
if (UiHost.PlatformName == null)
    Environment.SetEnvironmentVariable("BLAZOR_NATIVE_PLATFORM", "Headless");
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
string manifests = builder.Configuration["Manifests"] ??= Path.Combine(AppContext.BaseDirectory, "manifests");
foreach ((string name, string path) in BuiltApps.Paths())
    builder.Configuration["Apps:" + name] ??= path;
string[] installed = [.. Directory.EnumerateFiles(manifests, "*" + AppManifest.Suffix).Select(file => Path.GetFileName(file)[..^AppManifest.Suffix.Length])
    .Union(builder.Configuration.GetSection("Apps").GetChildren().Select(app => app.Key)).Order()];
using var system = new FakeSystem(new FakeApps(installed), new FakeStatus { Live = true }, new FakeSettings(builder.Configuration["Settings"]));
system.Apps.Start("admin");
system.History.StartSampling(system.Status);
system.Log.Append($"desktop-host: started {DateTime.UtcNow:O}\nwarn: Desktop.Development[0] a warning, as the host's loggers write one\n");
// The fakes are the app the desktop runs as: its views' guests, started from this flow, find them as os.net's guests find the host's.
using var app = OsNet.Runtime.App.Enter(system);
DesktopStartup.Configure(builder, system.Apps, system.Status, system.Settings, system, metrics: system.Metrics);
int seconds = builder.Configuration.GetValue("Seconds", 0);
BlazorNativeHost desktop = builder.Build();
DesktopStartup.Report(desktop.Services);
return desktop.Run(seconds);

/// <summary>The apps this build shows as views, in the repository's build output beside the host's (build/bin, build/host).</summary>
internal static class BuiltApps
{
    public static IEnumerable<(string Name, string Path)> Paths()
    {
        // build/host/DesktopHost/{Configuration}/{TargetFramework}/
        string here = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string framework = Path.GetFileName(here), configuration = Path.GetFileName(Path.GetDirectoryName(here));
        string bin = Path.GetFullPath(Path.Combine(here, "..", "..", "..", "..", "bin"));
        yield return ("calculator", Path.Combine(bin, "Calculator", configuration, framework, "calculator.dll"));
        yield return ("system-monitor", Path.Combine(bin, "SystemMonitor", configuration, framework, "system-monitor.dll"));
        yield return ("system-settings", Path.Combine(bin, "Settings", configuration, framework, "system-settings.dll"));
        yield return ("uidemo", Path.Combine(bin, "Samples", configuration, framework, "apps", "UiDemo", "uidemo.dll"));
    }
}

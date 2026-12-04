using BlazorNative.App;
using BlazorNative.Components;
using Desktop;
using Desktop.Development;
using Microsoft.Extensions.Configuration;

// desktop-host [--Mirror=on|PORT|ADDRESS:PORT] [--Seconds=N] [--Apps:NAME=PATH ...] [the desktop's options]: os.net's
// desktop on the development machine (Desktop-Plan.md §3.6), through its own native startup over fake system services,
// with Calculator and UI demo as views by path from this build. In a Wayland session (or under X) it opens a window;
// elsewhere it runs headless, as BLAZOR_NATIVE_PLATFORM=Headless does. --Mirror=on serves it to browsers on this machine.
if (UiHost.PlatformName == null)
    Environment.SetEnvironmentVariable("BLAZOR_NATIVE_PLATFORM", "Headless");
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
string manifests = builder.Configuration["Manifests"] ??= Path.Combine(AppContext.BaseDirectory, "manifests");
foreach ((string name, string path) in BuiltApps.Paths())
    builder.Configuration["Apps:" + name] ??= path;
string[] installed = [.. Directory.EnumerateFiles(manifests, "*" + AppManifest.Suffix).Select(file => Path.GetFileName(file)[..^AppManifest.Suffix.Length])
    .Union(builder.Configuration.GetSection("Apps").GetChildren().Select(app => app.Key)).Order()];
DesktopStartup.Configure(builder, new FakeApps(installed), new FakeStatus { Live = true });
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
        yield return ("uidemo", Path.Combine(bin, "Samples", configuration, framework, "apps", "UiDemo", "uidemo.dll"));
    }
}

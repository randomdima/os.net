using BlazorNative.Components;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Devices;
using SystemSettings;
using SystemSettings.Components;

// system-settings: the system's settings for people (Desktop-Plan.md §2, DT6), a stock Blazor app on Blazor Native's
// hosting model over the host's settings store. Run alone it opens a window; as a view of the desktop it renders into the
// desktop's tab. Either way it reads the host's contracts from the os.net app it runs in (§4.3).
IServiceProvider os = OsNet.Runtime.App.Services;
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
builder.RootComponents.AddDocument<App>();
foreach (Type contract in (Type[])[typeof(ISettingsStore), typeof(ISystemInformation)])
    builder.Services.AddSingleton(contract, os.GetService(contract) ?? throw new InvalidOperationException($"the host gives no {contract.Name}"));
builder.Services.AddSingleton(new KeyboardLayouts((os.GetService(typeof(IInput)) as IInput)?.Layouts ?? ["us"]))
    .AddSingleton<SettingsFollower>();
return builder.Build().Run();

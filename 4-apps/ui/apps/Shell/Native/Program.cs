using BlazorNative.Components;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using Shell.Components;

// shell: a session of os.net's shell in a page (Desktop-Plan.md DT4). As a view of the desktop it runs in the desktop's
// os.net app, whose host services it takes IShell from; each tab is a guest of its own, so a session of its own.
IShell shell = OsNet.Runtime.App.Services.GetService(typeof(IShell)) as IShell
    ?? throw new InvalidOperationException("shell runs inside an os.net app with the host's IShell");
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
builder.RootComponents.AddDocument<App>();
builder.Services.AddSingleton(shell);
return builder.Build().Run();

using BlazorNative.Components;
using Calculator.Components;

// calculator: the Web App template's native startup (Blazor Native's Hosting-Model-Plan HM2). Run alone it opens a window;
// started as a view of the desktop, the same startup renders into the desktop's tab instead.
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
builder.RootComponents.AddDocument<App>();
return builder.Build().Run();

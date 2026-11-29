# uidemo: an os.net UI example (preview)

Build desktop apps from Razor components that run on os.net's own HTML and CSS engine. There is no browser, WebView or JavaScript: the engine lays out and draws everything itself through Vulkan. The same build runs on Linux (Wayland or X11) and on Windows.

This folder is a complete .NET project. It shows what the engine can do: dashboards, forms, a data grid, widgets, events and scrolling. It does not need the os.net sources.

## What is in this folder

- `UiDemo.csproj` and the `.cs` and `.razor` files: the example app.
- `lib/`: the os.net UI assemblies with their XML docs, `Vortice.Vulkan.dll`, the fonts, and `OsNet.Ui.targets`. The project file imports `OsNet.Ui.targets`, and that is all it needs to use the assemblies.
- `Directory.Build.props` and `Directory.Build.targets`: empty. They keep the build settings of any folder above this one out of this project.

## Requirements

- **The .NET 11 SDK.** Run `dotnet --list-sdks` to check: it should list `11.0.x`.
- **A GPU driver with Vulkan.** Current AMD, NVIDIA and Intel drivers include it.
- **Windows:** Windows 10 or 11, x64.
- **Linux:** a desktop session, either Wayland (GNOME, KDE) or X11 (Xfce, MATE, Cinnamon).

## Running the example

In a terminal in this folder:

```sh
dotnet run
```

`dotnet run -- 10` closes the app after 10 seconds. To stop it earlier, close the window or press Ctrl+C.

If something the app needs is missing, the app says what is missing and how to install it, then stops. To list everything it found, set `OSNET_UI_CHECK=1` before starting it (`OSNET_UI_CHECK=1 dotnet run` on Linux; `set OSNET_UI_CHECK=1` first on Windows).

## Starting your own app

The quickest way is to copy this folder and change it: rename `UiDemo.csproj` and its `AssemblyName`, and replace the `.cs` and `.razor` files with your own. Keep `lib/`.

From scratch, an app needs three files, plus the `lib/` folder from here.

`MyApp.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <Import Project="lib/OsNet.Ui.targets" />
</Project>
```

The import references the UI assemblies and the ASP.NET Core shared framework, and copies the fonts next to your app. Do not add a `FrameworkReference` to `Microsoft.AspNetCore.App` yourself: the import already does, and a second one is an error.

`Program.cs`, with the page the app renders into:

```csharp
using OsNet.Ui.Components;

const string Shell = """
    <!DOCTYPE html>
    <html><head><style>
    body { margin: 0; font-family: sans-serif; }
    .box { margin: 40px; padding: 20px; border-radius: 8px; background: #eef2ff; }
    </style></head>
    <body><div id="app"></div></body></html>
    """;

return RazorHost.Run<MyApp.Counter>("myapp", Shell, seconds: 0);
```

`Counter.razor`, the root component:

```razor
@using Microsoft.AspNetCore.Components.Web
<div class="box">
    <p>Clicked @count times</p>
    <button @onclick="() => count++">Click</button>
</div>
@code {
    int count;
}
```

`RazorHost.Run` renders the component into the element with id `app` (change it with `containerId`) and runs until the window closes, or for `seconds` when that is above 0. Its `configureServices` argument registers the services your components `@inject`. It prints startup and frame timings to the console.

## What works, and what does not

Components work as in Blazor: parameters, child content, `@bind`, `EventCallback`, cascading values, `@key`, lifecycle methods, and async handlers. These events are raised: `onclick`, `oninput`, `onchange`, `onfocus`, `onblur`, `onkeydown`, `onkeyup`, `onwheel`, and the `onmouse…` and `onpointer…` families. `:preventDefault` and `:stopPropagation` work.

The engine supports a large part of CSS, including flexbox, transitions, animations, transforms, `position`, `overflow` scrolling, `:hover`, `:focus-visible` and `:target`. UiDemo is the best guide to what renders well: if something you need is not in it, try it in a small page first.

Not available:

- JavaScript and JS interop (`IJSRuntime`): there is no script engine.
- `NavigationManager` and routing, and `HeadOutlet`.
- Images other than PNG.

Style sheets (`<link rel="stylesheet" href="app.css">` in the page's `<head>`) and images (`<img src="logo.png">`) load from files next to the app. Add them to your project with `CopyToOutputDirectory="PreserveNewest"` so that they land there.

Known limitations:

- **Windows:** the window's content does not update while you drag or resize it.
- **High-DPI screens (scaling above 100 %):** text is not sharp.
- **Copy and paste** works only inside the app.
- **Typing:** dead keys, compose sequences and input methods are not supported.

## Shipping your app

```sh
dotnet publish -c Release -o out
```

The `out` folder holds everything your app needs except the .NET 11 runtime and the ASP.NET Core 11 runtime, which your users install from Microsoft's .NET download page. Users start the app with `dotnet MyApp.dll`. Keep the `fonts` folder next to the app.

The same folder, zipped, also runs on Android 11 or later in the os.net runner APK, if you have it: open the zip with the runner.

## Licences

The fonts in `lib/fonts/` are the Liberation fonts, under the SIL Open Font License (`lib/fonts/LICENSE`). `Vortice.Vulkan.dll` is under the MIT licence.

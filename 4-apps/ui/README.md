# 4-apps/ui: os.net's UI on Native Blazor

The UI engine is **Native Blazor**, a project of its own: HTML and CSS parsed, styled, laid out and drawn through Vulkan by managed code, with Razor components on top, on any .NET runtime. It started here (UI-Plan.md, phases U1–U4) and moved out on 2026-11-29. os.net is one of its runtimes and consumes it as NuGet packages; nothing in Native Blazor references os.net.

| Folder | Holds | Docs |
|---|---|---|
| `apps/Desktop` | The system UI (`desktop`): launcher, running apps, terminal, status, settings, on `NativeBlazor.Components` | [System-UI-Plan.md](System-UI-Plan.md), [Panels-Plan.md](Panels-Plan.md) |
| `platforms/NativeBlazor.Platform.OsNet` | Native Blazor's os.net platform: the GPU's display full screen, the input service's queue, the app's stop request. Native Blazor's UI host finds it by name (`NativeBlazor.Platform.OsNet.OsNetPlatform`) where os.net's AppContext data `OsNet.System` is set; it lies beside the apps in `/disk/apps` | |
| `samples` | Native Blazor's sample apps (htmlview, uidemo, settings, razorsettings, tasklist, razortasks) and reference pages, unpacked from its `NativeBlazor.Samples` package for the data disk and the GPU harness | |
| `tests/unit` | The desktop's page over fake system services, in `4-apps/common/tests` | |

## Getting the packages

Native Blazor's checkout sits beside this one (`../native-blazor`). `make -C ../native-blazor pack` writes its packages to `../native-blazor/build/packages`, which `NuGet.config` names as the source of `NativeBlazor*` packages. `Directory.Build.props` pins the version (`NativeBlazorVersion`).

Packing a version again replaces it: native-blazor's `make pack` drops that version from the NuGet cache, and this Makefile rebuilds what uses a package whose file changed (in `NATIVE_BLAZOR_PACKAGES`, `../native-blazor/build/packages` by default). A new version is pinned here by hand.

## On the data disk

`/disk/apps` holds the sample apps, the engine's assemblies (one copy, shared by every UI app), `NativeBlazor.Platform.OsNet.dll`, the desktop and the fonts (`/disk/apps/fonts`, where the UI host looks beside the app). `/disk/pages` holds the reference and motion pages.

## Where the engine's work is tracked

Native Blazor's plans (UI-Engine-Plan, Interaction-Plan, Components-Plan, Cross-Platform-Plan) and its Tech-Debt (S42, S43, S50, S51, W1–W22, IDs kept) are in its `docs/`. What os.net's runtime and drivers owe the UI stays here: Tech-Debt S44, S48, S49.

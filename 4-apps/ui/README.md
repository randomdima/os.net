# 4-apps/ui: os.net's UI on Blazor Native

The UI engine is **Blazor Native**, a project of its own: HTML and CSS parsed, styled, laid out and drawn through Vulkan by managed code, with Razor components on top, on any .NET runtime. It started here (UI-Plan.md, phases U1–U4) and moved out on 2026-11-29. os.net is one of its runtimes and consumes it as NuGet packages; nothing in Blazor Native references os.net.

| Folder | Holds | Docs |
|---|---|---|
| `apps/Desktop` | The system UI (`desktop`): tabs of the home screen and the apps chosen there, beside a sidebar of system widgets; a stock Blazor app on Blazor Native's hosting model, whose `Components/` and `Model/` use Blazor's API and the desktop's own interfaces and whose `Native/` startup implements them | [Desktop-Plan.md](Desktop-Plan.md) (the plan now); [System-UI-Plan.md](System-UI-Plan.md) and [Panels-Plan.md](Panels-Plan.md) (the first desktop, superseded in part) |
| `apps/Calculator` | Calculator (`calculator`): a small stock Blazor app with its sheet and icon in `wwwroot`, the template for os.net's apps; shown by the desktop as a view (DT2) | [Desktop-Plan.md](Desktop-Plan.md) |
| `tools/DesktopHost` | The desktop's development host (`desktop-host`): the desktop on the development machine over fake system services, Calculator and UI demo as views by path, the web mirror by `--Mirror=on`; its fakes are also the unit tests' | Engineering-Notes, "The desktop" |
| `platforms/BlazorNative.Platform.OsNet` | Blazor Native's os.net platform: the GPU's display full screen, the input service's queue, the app's stop request. Blazor Native's UI host finds it by name (`BlazorNative.Platform.OsNet.OsNetPlatform`) where os.net's AppContext data `OsNet.System` is set; it lies beside the apps in `/disk/apps` | |
| `samples` | Blazor Native's sample apps (htmlview, uidemo, settings, razorsettings, tasklist, razortasks) and reference pages, unpacked from its `BlazorNative.Samples` package for the data disk and the GPU harness | |
| `tests/unit` | The desktop off screen over fake system services, through its own native startup, in `4-apps/common/tests` | |

## Getting the packages

Blazor Native's checkout sits beside this one (`../blazor-native`). `make -C ../blazor-native pack` writes its packages to `../blazor-native/build/packages`, which `NuGet.config` names as the source of `BlazorNative*` packages. `Directory.Packages.props` pins the version (`BlazorNativeVersion`).

Packing a version again replaces it: blazor-native's `make pack` drops that version from the NuGet cache, so the next build restores it afresh and MSBuild rebuilds what uses its changed files. A new version is pinned here by hand.

## On the data disk

`/disk/apps` holds the sample apps, the engine's assemblies (one copy, shared by every UI app), `BlazorNative.Platform.OsNet.dll`, the desktop and the fonts (`/disk/apps/fonts`, where the UI host looks beside the app), the apps' manifests for the desktop's home screen (`NAME.app.json`) and their static web assets (`NAME.staticwebassets.endpoints.json` and one shared `wwwroot/`; Engineering-Notes, "The desktop"). `/disk/pages` holds the reference and motion pages.

## Where the engine's work is tracked

Blazor Native's design (Design.md: the engine's options, rules and licences, formerly UI-Plan §3–§4), its plans (UI-Engine-Plan, Interaction-Plan, Components-Plan, Cross-Platform-Plan, and Mirror-Plan for the panels' engine half, U5.8–U5.9) and its Tech-Debt (S42, S43, S50, S51, W1–W22, IDs kept) are in its `docs/`. What os.net's runtime and drivers owe the UI stays here: Tech-Debt S44, S48, S49.

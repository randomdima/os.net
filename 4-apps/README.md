# 4-apps: apps and portable libraries

Everything an app sees: the app API, the UI engine and its platforms, the apps and the SDK. Portable by default: no `osnet` P/Invoke, no host assembly, no hard-coded os.net path (OS-Plan.md §3.14); os.net system apps say so in their project.

| Slice | Holds | Docs |
|---|---|---|
| `common/` | The app API, the proxy generator, the Vulkan glue the samples and the UI share | |
| `ui/` | The engine (markup, CSS, layout, text, paint, Vulkan renderer), components and hosting, platforms (os.net, Wayland, X11, Win32, Android), the desktop and samples, the SDK | [UI-Plan.md](ui/UI-Plan.md) and the U-plans beside it |
| `graphics/` | Vulkan samples (compute and raster) and the GPU harness's references | |
| `web/` | ASP.NET Core and Generic Host apps, a small HTTP server | |
| `ipc/` | Services shared between apps through revocable proxies | |
| `dev/` | Roslyn on os.net: `csc`, `csi`, the data disk's sample sources | |

Code still lives in `apps/`, `ui/` and `framework/` until stage 2 of [Restructure-Plan.md](../common/Restructure-Plan.md).

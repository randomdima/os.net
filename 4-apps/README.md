# 4-apps: apps and portable libraries

Everything an app sees: the app API, the UI engine and its platforms, the apps and the SDK. Portable by default: no `osnet` P/Invoke, no host assembly, no hard-coded os.net path (OS-Plan.md §3.14); os.net system apps say so in their project.

| Slice | Holds | Docs |
|---|---|---|
| `common/` | `OsNet.Generators` (revocable and copying proxies), `Vulkan` (the glue the samples and the UI's renderer share, and its shader build) | |
| `ui/` | `engine/` (markup, CSS, style, layout, paint, view; text; the Vulkan renderer; fonts and generators), `framework/` (components, hosting, the SDK), `platforms/` (the seam, os.net, Wayland, X11, Win32, Android), `apps/` (desktop, demo, settings, tasks, viewer), `tests/` | [UI-Plan.md](ui/UI-Plan.md) and the U-plans beside it |
| `graphics/` | Vulkan samples: `compute/` (VulkanCompute, Mandelbrot, Text3D) and `raster/` (Triangle, Cubes, Textures); `tests/` the GPU harness, its references and baseline | |
| `web/` | ASP.NET Core and Generic Host apps, a small HTTP server | |
| `ipc/` | A service one app exports and others import through revocable proxies; `tests/` an untrusted app run isolated | |
| `dev/` | Roslyn on os.net: `csc`, `csi`; `disk/`, the data disk's files | |

The app API (`OsNet.Runtime`) and the contracts (`OsNet.Abstractions`) live in `3-system/common`, the app API with the engine bindings in one assembly; separating them is Tech-Debt L1 and L6 (`3-system/Tech-Debt.md`).

Open defects and cleanups of this layer: [Tech-Debt.md](Tech-Debt.md).

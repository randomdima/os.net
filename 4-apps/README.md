# 4-apps: apps and portable libraries

Everything an app sees: the app API, the system UI and the apps. The UI engine is Native Blazor, a project of its own consumed as packages ([ui/README.md](ui/README.md)). Portable by default: no `osnet` P/Invoke, no host assembly, no hard-coded os.net path (OS-Plan.md §3.14); os.net system apps say so in their project.

| Slice | Holds | Docs |
|---|---|---|
| `common/` | `OsNet.Generators` (revocable and copying proxies), `Vulkan` (the samples' glue and shader build; Native Blazor keeps its own copy) | |
| `ui/` | `apps/Desktop` (the system UI), `platforms/NativeBlazor.Platform.OsNet` (Native Blazor's os.net platform), `samples/` (Native Blazor's sample apps and pages, unpacked for the disk and the GPU harness), `tests/unit` | [UI-Plan.md](ui/UI-Plan.md), [System-UI-Plan.md](ui/System-UI-Plan.md), [Panels-Plan.md](ui/Panels-Plan.md) |
| `graphics/` | Vulkan samples: `compute/` (VulkanCompute, Mandelbrot, Text3D) and `raster/` (Triangle, Cubes, Textures); `tests/` the GPU harness, its references and baseline | |
| `web/` | ASP.NET Core and Generic Host apps, a small HTTP server | |
| `ipc/` | A service one app exports and others import through revocable proxies; `tests/` an untrusted app run isolated | |
| `dev/` | Roslyn on os.net: `csc`, `csi`; `disk/`, the data disk's files | |

The app API (`OsNet.Runtime`) and the contracts (`OsNet.Abstractions`) live in `3-system/common`, the app API with the engine bindings in one assembly; separating them is Tech-Debt L1 and L6 (`3-system/Tech-Debt.md`).

Open defects and cleanups of this layer: [Tech-Debt.md](Tech-Debt.md).

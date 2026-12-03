# os.net

A minimal x86_64 operating system where .NET is the native platform: the kernel is C#, IL is the executable format, and the kernel hosts the runtime.

- [common/](common/README.md): cross-layer docs: [OS-Plan.md](common/OS-Plan.md) (principles, architecture, decisions, phases), [Status.md](common/Status.md) (what each phase delivered), [Tech-Debt.md](common/Tech-Debt.md), [OS-Research.md](common/OS-Research.md), [Restructure-Plan.md](common/Restructure-Plan.md), [Build-Plan.md](common/Build-Plan.md), [Hardware-Plan.md](common/Hardware-Plan.md) (the first real machine), [Remote-Diagnostics-Plan.md](common/Remote-Diagnostics-Plan.md) (the admin service and remote reload), [Engineering-Notes.md](common/Engineering-Notes.md), [Build-And-Run.md](common/Build-And-Run.md) (building and running). How to work here: [CLAUDE.md](CLAUDE.md).

## Direction

The target is an OS built like a clean ASP.NET Core application:
- A small ahead-of-time compiled **nucleus** hosts the runtime and JIT. It covers memory, the GC, traps, CPUs, the scheduler core and the execution engine.
- Everything else is JIT-compiled .NET, composed by dependency injection in a Generic Host. Drivers are services that receive hardware capabilities. File systems, networking and the terminal are services over drivers. Apps are hosted components, each in its own scope.
- Official dotnet/runtime components wherever they fit: RyuJIT (the official .NET JIT) and upstream's standalone GC (OS-Plan.md §3.13). We write only the glue.
- Async where it pays, blocking where simpler: device interrupts are ordinary .NET waits, usually a driver thread blocked on its line. Apps share one runtime and can pass managed objects to each other.

Boot hands over to the system host, a JIT-compiled Generic Host that runs the shell (P2). Storage, its driver and the terminal are host services over hardware capabilities (P3). The scheduler has per-CPU run queues, and the thread pool learns from the kernel when its workers block (P4). The network and its driver are host services too, and sockets are descriptors of the host's table (P5). Apps run as scoped components: each in a load context of its own, stopped by cancellation, unloaded when nothing references it, and sharing services with other apps through revocable proxies (P6). The collector is upstream's generational, compacting GC over all memory but a fixed reserve (P7). JIT-compiled code is cached: the boot set ships compiled in the ramdisk, and the host keeps the rest on the disk (P8). An opt-in isolated mode, reserved for later use with untrusted code, runs an app in a type universe of its own, reaching shared services through the same contracts by copy; apps stay trusted and share objects by default (P9).

## Layers

The repository is four layers, each depending only on the ones below it, plus `common/` for what spans them ([Restructure-Plan.md](common/Restructure-Plan.md), OS-Plan.md §3.14). Each layer is split into vertical slices; a feature keeps its slice name in every layer it reaches, so its path can be followed down or up. Each folder holds at most six subfolders, and a folder with subfolders holds only its index (`README.md`, build manifests) and docs of its own level (`common/build/tools/tree-check.cs`).

| Layer | Holds | Compiled |
|---|---|---|
| [1-boot](1-boot/README.md) | Boot, CPU, memory and GC heap, the runtime contract the nucleus itself needs, threads and scheduler, early devices and console | AOT (the nucleus) |
| [2-runtime](2-runtime/README.md) | Type system, JIT, code cache, load contexts, isolation, app threads, the BCL ABI the nucleus serves | AOT, in the same image |
| [3-system](3-system/README.md) | The system host, its services and drivers, the platform ABI adapters, the contracts | JIT |
| [4-apps](4-apps/README.md) | The app API, the system UI on Blazor Native, apps | JIT, or stock .NET elsewhere |
| [common](common/README.md) | Build, cross-layer tools and docs, shared third-party data | |

## Prerequisites

- .NET SDK 11.0.100 (pinned in `global.json`).
- Fedora packages, for the build and the test tiers:

  ```
  qemu-system-x86-core edk2-ovmf xorriso clang lld llvm mtools dosfstools glslc git tar xz
  ```

  For the UI in QEMU (`--gpu=venus`, `--image=uidemo`) and the GPU tiers: KVM, a host GPU, and QEMU's display modules, which `qemu-system-x86-core` does not pull in: `qemu-device-display-virtio-gpu-gl qemu-device-display-virtio-vga qemu-ui-gtk qemu-ui-opengl qemu-ui-egl-headless`.

  Optional: `gdb`, the kernel debugger; `python3`, only to regenerate the Venus encoder and its reference streams (`dotnet build -t:VenusProtocol`, `VenusVectors`); `qemu-img`, for the Venus reference guest; `gcc gcc-c++ ninja-build glslang vulkan-loader` and `python3`, only to recompile the AMD backend's pipelines with a pinned Mesa (`dotnet build -t:AmdPipelines`). Every program the build and the tiers run outside .NET, with its role and packages, is in [common/build/prerequisites.targets](common/build/prerequisites.targets); the build checks for them before it starts and names what is missing.
- Blazor Native's packages (the UI engine): a checkout of blazor-native beside this one, packed once with `make -C ../blazor-native pack` (needs `make`; version pinned in `Directory.Packages.props`; source in `NuGet.config`; [4-apps/ui/README.md](4-apps/ui/README.md)).
- Fetched automatically on first build:
  - the ILCompiler and NativeAOT runtime packages, from NuGet at the SDK's runtime version;
  - dotnet/runtime sources `v11.0.0`, pinned by commit (`OsNetRuntimeCommit` in `2-runtime/layer.targets`). RyuJIT, the type system and the metadata generator are built from them;
  - musl 1.2.5 (libm), pinned with SHA-256 in `2-runtime/layer.targets`;
  - Limine 12.11.1, pinned with SHA-256 in `1-boot/layer.targets`.

  The fetches are MSBuild targets ([common/build/fetch.targets](common/build/fetch.targets)), into `build/deps`.

## Build and run

```
dotnet build                                               # everything: the kernel, the apps, the data disk, the run and test images
dotnet run --project common/tools/qemu                     # boot the run image in QEMU, its shell on this terminal
dotnet run --project common/tools/qemu -- --image=uidemo   # build and boot the UI demo's image, under Venus
dotnet build -t:CheckFast                                  # unit tests and the kernel suites; -t:Check is the full gate
```

Each image is a JSON file in [common/images](common/images/image.schema.json): its kernel command lines, what it carries and the machine it is meant for; `dotnet build -p:Image=NAME` builds one. How to build, boot, run the UI demo, use the device and make an image of your own, with every other command: [common/Build-And-Run.md](common/Build-And-Run.md).

## License

os.net is under the [MIT License](LICENSE). The third-party components it builds on are listed with their licenses in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

# os.net

A minimal x86_64 operating system where .NET is the native platform: the kernel is C#, IL is the executable format, and the kernel hosts the runtime.

- [common/](common/README.md): cross-layer docs: [OS-Plan.md](common/OS-Plan.md) (principles, architecture, decisions, phases), [Status.md](common/Status.md) (what each phase delivered), [Tech-Debt.md](common/Tech-Debt.md), [OS-Research.md](common/OS-Research.md), [Restructure-Plan.md](common/Restructure-Plan.md), [Build-Plan.md](common/Build-Plan.md), [Hardware-Plan.md](common/Hardware-Plan.md) (the first real machine), [Remote-Diagnostics-Plan.md](common/Remote-Diagnostics-Plan.md) (the admin service and remote reload), [Engineering-Notes.md](common/Engineering-Notes.md). How to work here: [CLAUDE.md](CLAUDE.md).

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

  Optional: `gdb`, the kernel debugger; `python3`, only to regenerate the Venus encoder and its reference streams (`dotnet build -t:VenusProtocol`, `VenusVectors`); `qemu-img`, for the Venus reference guest; `gcc gcc-c++ ninja-build glslang vulkan-loader` and `python3`, only to recompile the AMD backend's pipelines with a pinned Mesa (`dotnet build -t:AmdPipelines`). Every program the build and the tiers run outside .NET, with its role and packages, is in [common/build/prerequisites.targets](common/build/prerequisites.targets); the build checks for them before it starts and names what is missing.
- Blazor Native's packages (the UI engine): a checkout of blazor-native beside this one, packed once with `make -C ../blazor-native pack` (needs `make`; version pinned in `Directory.Build.props`; source in `NuGet.config`; [4-apps/ui/README.md](4-apps/ui/README.md)).
- Fetched automatically on first build:
  - the ILCompiler and NativeAOT runtime packages, from NuGet at the SDK's runtime version;
  - dotnet/runtime sources `v11.0.0`, pinned by commit (`OsNetRuntimeCommit` in `2-runtime/layer.targets`). RyuJIT, the type system and the metadata generator are built from them;
  - musl 1.2.5 (libm), pinned with SHA-256 in `2-runtime/layer.targets`;
  - Limine 12.11.1, pinned with SHA-256 in `1-boot/layer.targets`.

  The fetches are MSBuild targets ([common/build/fetch.targets](common/build/fetch.targets)), into `build/deps`.

## Build and run

The build is MSBuild ([common/Build-Plan.md](common/Build-Plan.md)): `dotnet build` at the root builds everything, and the test tiers are its targets (`-t:`). Options are properties (`-p:Smp=8`); MSBuild splits `-p:` values at commas, so write them `%2C` (`-p:Tests=runtime.%2Cgc.`). Booting interactively is `dotnet run --project common/tools/qemu`, which boots what the last build built.

| Command | Effect |
|---|---|
| `dotnet build` | Build everything (`OsNet.proj`): the kernel, `build/osnet-run.iso`, the test image and the data disk; on the way, one headless boot of the image (`jitcache.train`) compiles the boot set for `/system/osnet.jitcache` |
| `dotnet run --project common/tools/qemu` / `dotnet run --project common/tools/qemu -- --uefi` | Boot the built image (`build/osnet-run.iso`, with `build/osnet-disk.img`) in QEMU through the runner (`common/tools/qemu`; `-- --help` for its options); serial on the terminal. `--smp=N` for other CPU counts |
| `build/host/OsNet.Remote/Release/net11.0/osnet-remote status` | Drive a running os.net through its admin service (port 8081; QEMU forwards it to 127.0.0.1:8081): `status`, `log --follow`, `exec "CMD"`, `put`/`get`, `run APP.dll` (an app built here, run with no reboot), `wait`; `--device=HOST` for the device. Engineering-Notes.md, "osnet-remote" |
| `dotnet build -t:Kernel` / `dotnet build -t:KernelUefi` | Headless boot of the test image (kernel command line `test`): runs the in-kernel suites and exits 0 iff all pass. On failure, panic stacks are symbolised. `-p:Tests=<prefix>` runs only the tests whose names start with the prefix, e.g. `dotnet build -t:Kernel -p:Tests=ee.run_bcl`. |
| `dotnet build -t:HostTest` | Host-side unit tests for hardware-independent kernel and host logic, one runner per layer (`<layer>/common/tests`) over each slice's `tests/unit`; FAT over images mkfs.fat builds |
| `dotnet build -t:SystemTest` / `dotnet build -t:SystemTestUefi` | Boots the normal image and drives the host's shell and the recovery shell over serial (`common/tests/system`) |
| `dotnet build -t:Check` | The full gate: host tests, plus kernel and shell tests under BIOS and UEFI, and the virtio-gpu test. Smaller tiers (OS-Plan.md §7): `dotnet build -t:Unit`, `dotnet build -t:Kernel`, `dotnet build -t:E2e`, `dotnet build -t:CheckFast` (unit + kernel), `dotnet build -t:Matrix` (UEFI, SMP, GC stress); `-p:Only="run text3d"` limits the system tests to matching shell steps |
| `dotnet build -t:GpuTest` | Boots the normal image with virtio-vga and checks the virtio-gpu driver (`system-test --gpu` (`common/tests/system`)): the console and colour bars through QEMU's `screendump`, the cursor, a mode change asked for through QEMU's VNC server, the recovery shell back on VGA, and present timings (`gpu bench`) |
| `dotnet run --project common/tools/qemu -- --gpu=2d` | Boot with virtio-vga instead of the standard VGA: the host's virtio-gpu driver shows the console in QEMU's window, and resizing the window changes the mode |
| `dotnet run --project common/tools/qemu -- --gpu=venus` | Boot with virtio-gpu-gl, Venus and a 1 GiB host-visible region in a GTK window with GL (`dotnet run --project common/tools/qemu -- --gpu=venus [--hostmem=SIZE]`); no VGA, so boot is on serial until the host shows the console. Needs KVM and a host GPU |
| `dotnet build -t:VenusTest` | Opt-in, the GPU harness: the shell's `gpu` 3D commands, the Vulkan samples, the presented triangle (read back through QEMU's VNC server), a window resize under a swapchain, every scene compared with its reference image off screen, from the swapchain and from the scanout (mismatches and difference maps in `build/gpu-harness`), and the submission, copy, pacing and present timings judged against `4-apps/graphics/tests/harness/gpu-baseline.json` (`system-test --venus`, `common/tests/system`; the harness, `4-apps/graphics/tests/harness`); then the kernel and host self-tests (`host.virtio_gpu_*`: capsets, contexts, a Venus round trip, blobs, fence order, errors; `host.vulkan_*`: the compute samples, an app stopped with GPU work in flight or with a live swapchain, device loss), on virtio-gpu-gl with egl-headless. Needs KVM, a host GPU's render node and QEMU with Venus; skips without |
| `dotnet build -t:GpuReference` | Renders the harness's reference images (`4-apps/graphics/tests/reference`) with the sample apps on stock .NET and the host's own Vulkan driver; `-p:Scenes=cubes` for some. Run on purpose, and look at the images before committing them |
| `dotnet build -t:GpuBaseline` | Makes the last Venus run's measurements (`build/gpu-harness/measured.json`) the baseline (`4-apps/graphics/tests/harness/gpu-baseline.json`); refuses an incomplete run or one measured on a busy host unless `-p:Force=1` |
| `dotnet build -t:VenusProtocol` | Regenerates the Vulkan types and Venus encoder (`3-system/graphics/OsNet.Vulkan/Generated`) from `3-system/graphics/tools/venus-protocol` and `3-system/graphics/tools/gen-venus/venus-subset.txt` (`3-system/graphics/tools/gen-venus/gen-venus.py`); `dotnet build -t:HostTest` fails when they are stale |
| `dotnet build -t:AmdDefinitions` | Regenerates the AMD driver's registers, PM4 and SDMA packets and queue descriptors (`3-system/common/OsNet.Drivers.Amd/Generated`) from the Linux and Mesa files pinned in `3-system/graphics/tools/AmdGen/upstream.txt` (fetched into `build/deps/amd`) and the names in `selection.txt`; `dotnet build -t:HostTest` fails when they are stale |
| `dotnet build -t:VenusVectors -p:VenusProtocolSrc=DIR` | Regenerates the encoder tests' reference streams (`3-system/graphics/tests/unit/VenusReferenceStreams.g.cs`) from venus-protocol's C encoder, given a venus-protocol checkout |
| `dotnet build -t:Regen` | Regenerates the sources fed by the pinned dotnet/runtime (the JIT-EE callback table, the type system's file list); run it after `OsNetRuntimeVersion` moves |
| `dotnet clean` | Deletes the projects' outputs, the images and the logs; the fetched sources and native libraries stay (delete `build/` for everything) |
| `dotnet build -t:Kernel -p:Smp=8` / `dotnet build -t:KernelSmp` | The in-kernel suites on 8 CPUs; on 1, 2, 4 and 8 CPUs one after another (logs `build/serial-bios-smpN.log`). `Smp` applies to the system tests too. |
| `dotnet build -t:GcStress` | The runtime, GC, threading, exception and type suites, the engine's apps and unloading with a collection every `GcStress` allocations (2000; generations 0, 1 and 2 in turn) and the GC's heap verification after each (`gcstress=N gc.HeapVerify=1` on the kernel command line). `Tests` takes comma-separated prefixes. |
| `dotnet build -t:Kernel -p:Tests=bench -p:Smp=4` | Scheduling benchmarks (`bench.*`, `2-runtime/threading/tests/apps/SchedBench`): prime counting on `Parallel.For` and on plain threads, parallel allocation, queued work behind blocked pool workers, bytes per blocked thread, memset/memmove. The plain suites skip them. |
| `dotnet build -t:NetBench` | Boot time to the host's shell, `net bench` (TCP throughput through the host's echo server and over loopback, round trips) and 4-apps/web/Web's HTTP latency and throughput through the port forward |
| `dotnet build -p:Cmdline=jitcache=off && dotnet run --project common/tools/qemu` | Boot without linking cached code (`jitcache-trace` logs what a cache image refuses and what cannot be cached) |
| `dotnet build -t:Kernel -p:Profile=1` | Also samples every CPU at each timer tick (instruction address and two callers) and reports at the end; `common/tools/profile-report/profile-report.cs build/serial-bios.log build/kernel/osnet-kernel.elf` sums the samples per function. |
| `dotnet build -p:Cmdline=crash && dotnet run --project common/tools/qemu` | Boot with a kernel command line. `crash` triggers a deliberate page fault to show the panic path. |
| `dotnet run --project common/tools/qemu -- --gdb` | Boot paused, with the GDB stub on `:1234` (`gdb build/kernel/osnet-kernel.elf -ex 'target remote :1234'`) |
| `3-system/graphics/tools/venus-guest/venus-guest.cs` | The Venus reference (GPU-Plan.md V0): a Fedora Cloud guest (downloaded into `.tmp/venus/`) with QEMU's Venus device prints `vulkaninfo --summary` and checks host-visible memory, then powers off |

KVM is used when `/dev/kvm` is accessible; otherwise QEMU falls back to TCG.

## License

os.net is under the [MIT License](LICENSE). The third-party components it builds on are listed with their licenses in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

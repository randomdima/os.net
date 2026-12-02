# Restructure plan: four layers, vertical slices

## 1. Problem

Code, tests, build and docs are grouped by history and language, not by layer. Surveyed 2026-11-29 (project references, namespaces, cross-folder references, doc references).

**Code**

- Top-level roots (`boot/`, `native/`, `src/`, `framework/`, `host/`, `ui/`, `apps/`, `tools/`) cut across OS-Plan.md §3.14's layers instead of following them.
- `src/Kernel` is one assembly holding the bootstrap (`Arch`, `Boot`, `Memory`, `Threading`, `Time`, `Console`) and the engine (`Execution`, 48 files; `Runtime/Jit`). Upward references from bootstrap to engine are few, ten files:
  - `KernelMain.cs`;
  - `Console/KernelShell.cs`;
  - `Diagnostics/Panic.cs`;
  - `Threading/{PoolScheduling,Synchronization,ThreadControlBlock}.cs`;
  - `Runtime/GcEnvironment.cs`, `Runtime/Jit/NativeSupport.cs`, `Runtime/Unwinding/CallFrameInfo.cs`;
  - `Arch/X64/ExtendedState.cs`.
- `framework/` mixes layers:
  - `OsNet.Abstractions` holds both driver ports and app contracts (Tech-Debt L6).
  - `OsNet.Runtime` holds both the app API and the engine bindings (Tech-Debt L1).
  - `System.Private.StackTraceMetadata` is a runtime substitute.
  - `OsNet.Generators` is an app build-time tool.
- Drivers live in two places: the nucleus's own (`src/Kernel/Drivers`: PCI, PS/2, serial) and the host's (`host/OsNet.Drivers`). There are two `PsfFont.cs` files.
- One reference points up: `ui/OsNet.Ui.Vulkan` compiles `apps/Vulkan/{Gpu,Presentation,GraphicsPipelines}.cs`, so a library depends on an app folder.
- `apps/` mixes four kinds of project:
  - portable demos;
  - os.net system apps (`Desktop`);
  - test fixtures (`Smoke`, `Fault`, `Leaky`, `Churn`, `Missing`, `Hostile`, `Objects`/`Derived`);
  - benchmarks.
- Many folders are wide, or mix files with subfolders:
  - `apps/` has 41 subfolders.
  - `ui/OsNet.Ui` has 9 subfolders and 7 loose `.cs` files.
  - `src/Kernel/Execution` holds 41 files next to `Caching/`.

**Tests**

- `tests/HostTests` is one project that spans four layers:
  - it compiles kernel sources by path (`FrameBitmap`, `CallFrameInfo`, `AddressMap`, `Digests`);
  - it compiles host sources by path (`KernelCommandLine`, `RestartPolicy`, `InputService`);
  - it references Storage, Network, Drivers, Vulkan, Platform and the `Greeting` app.
- In-image tests (`src/Kernel/Testing`, 20 files) cover the bootstrap and the engine together.
- `tools/system-test.py` (1,628 lines) holds the cases for every layer.
- Reference images sit in the `tests/` root, away from the code they verify.

**Build**

- One 672-line `Makefile`. `CS_SOURCES` is `find src`.
- No project states its layer, and nothing enforces §3.14 (Tech-Debt L8).
- 38 tools of every layer share one flat `tools/` folder.

**Docs**

- 20 plans and notes sit at the root, named by era rather than layer.
- `OS-Plan.md` (855 lines) spans every layer. `Tech-Debt.md` is split by concern. UI alone has seven plans.
- About 1,100 references point at doc file names, from more than 300 files. For example, `OS-Plan` has 279 references in 140 files, and `Tech-Debt` has 238 references in 69 files.

## 2. Goal and success criteria

- **Four horizontal layers as top-level folders.** Each one has its own code, tests, build rules and docs, and is checked to depend only downwards.
- **Vertical slices inside each layer.** The same slice name is reused in every layer that touches a feature, so a feature's path can be followed through the layers.
- **The structure rules in Section 4.1 hold at every level.** They are checked by a script.
- **Behaviour does not change.** At every stage, `dotnet build -t:Check` (BIOS and UEFI), host tests, `ui-test` and `gpu-test`/`venus-test` pass the same set as the baseline. The ramdisk and disk images hold the same files.
- **Docs live with their layer and slice.** Doc names stay unique and stable, so the ~1,100 references by name stay valid; a link check finds no dangling links.
- **The layer check works.** A build or test fails when a project references a layer above it.

## 3. Layers

Mapped onto OS-Plan.md §3.14 (L0–L5):

| # | Folder | §3.14 | Holds | Compiled |
|---|---|---|---|---|
| 1 | `1-boot/` | L0, less the engine | Boot shim, Limine, CPU, memory, threads and scheduler, time, ACPI/PCI window, early console, panic/log. Also **the runtime the nucleus itself needs**: Rh* contract, MethodTable, GC heap and `native/gc`, finalization, unwinding, hardware exceptions. | AOT |
| 2 | `2-runtime/` | L0's engine, the engine side of L1 | Type system (upstream ILC pieces), type loader, reflection metadata, JIT and `native/jit`, code cache, load contexts and unloading, isolation, app threads and async, the BCL ABI the nucleus serves, the engine bindings (`osnet` P/Invokes) | AOT, plus one small JIT-world binding assembly |
| 3 | `3-system/` | L1 host, L2, L3 | System host (composition root), the platform ABI adapters, drivers, OS services, and the contracts (the layer's upward API) | JIT |
| 4 | `4-apps/` | L4, L5 | App API, portable libraries (UI), apps, SDK, Android host | JIT / stock .NET |

The root `common/` holds what spans layers:

- the build system;
- cross-layer tools;
- cross-layer docs (principles, decisions, roadmap, feature paths);
- shared third-party data.

**Decision: the GC and the Rh* contract belong to layer 1.**

- **Why:** the AOT nucleus allocates on the same heap from `KernelMain`'s first steps (`GcHeap.Initialize()`). If the GC sat in layer 2, layer 1 would depend upwards.
- **What goes in layer 2:** only what the JIT world adds on top: root reporting from JIT frames, keepers for unloading, and the GC-Roots-Plan work.
- **Alternative rejected:** making layer 1 "pre-managed only". It is not real, because all of layer 1 is C# that needs the heap.

**Decision: the AOT image's composition root moves up.**

- `KernelMain` references both layers, so it moves to `2-runtime/common/image/`.
- The image project (`OsNet.Kernel.csproj`) sits at the root of `2-runtime/` and produces `OsNet.Kernel.o`: it references 1-boot's assembly and the engine assemblies.
- This mirrors `OsNet.Host` as layer 3's composition root.
- Layer 1 then builds alone, and can boot its own test image without the engine. That second step is optional.

## 4. Structure

### 4.1 Rules

These hold at every level, from the repo root to the inside of a project.

1. **At most 6 subfolders per folder.** Dot-folders (`.git`, `.github`, `.vscode`, `.claude`, `.tmp`) and gitignored output (`build/`) do not count.
2. **A folder with subfolders holds only index files and docs for its own level.** Code, scripts and data go into a subfolder.
   - **Index files:**
     - `README.md`;
     - build manifests that compose the subfolders: `*.csproj`, `*.proj`, `*.targets`, `Directory.Build.props`/`.targets`, solution filters.
   - **Docs for the level:** `*.md` describing that folder's scope, such as plans, results and code-flow walkthroughs. This replaces a separate `docs/` folder and saves a slot.
   - **Tool-required files at the repo root only:** `global.json`, `LICENSE`, `THIRD_PARTY_NOTICES.md`, `.gitignore`.
3. **A leaf folder** (one with no subfolders) may hold any number of files.
4. **Within a layer**, a slice may depend on the layer's `common/` and on lower layers.
   - A slice never references a sibling slice. When two slices need the same thing, that thing moves to `common/`.
5. **Tests live in the highest layer they depend on.** That way, building layer N never needs layer N+1.
   - **Exception:** IL fixtures that reference only the BCL are layer-neutral, so they live with the slice they verify.
6. **Vendored data and tools live next to their single consumer.** When they have several, they go to the nearest common ancestor's `common/`.
7. **Host code is apart from image code** (Build-Plan.md M11, OS-Plan D68). What runs on the development machine (build tools, generators, scripts, development programs, test runners and harnesses) is under a `tools/` or `tests/` folder; `tests/apps/` holds the image's IL fixtures and is image code. Host projects build into `build/host/`, which the image targets never take from; `common/build` is the build's own and counts as host. `TreeCheck` fails on a script or file-based program elsewhere, and on an image project that references a host project other than as an analyzer.

Some consequences:

- When a slice has `tests/`, its code moves into named subfolders as well (the project's name, or its role). There is no generic `src/`.
- Projects that today mix loose files with subfolders regroup internally. For example, `OsNet.Ui` today has nine subfolders and seven loose files. It could become about six: markup (Parsing, Dom, atoms), style (Css, Style), layout (Layout, scroll state), paint (Paint, Images, Animation), interaction (Interaction, DocumentView, Diagnostics) and generated. The exact grouping is the implementer's call.
- Partial classes split across folders (`JitHost.*`) stay legal within one assembly.

### 4.2 Shared slice vocabulary

The same name is used in each layer that a feature touches. A blank cell means the feature has no part in that layer.

| Feature | 1-boot | 2-runtime | 3-system | 4-apps |
| --- | --- | --- | --- | --- |
| machine bring-up | `machine/` | | `host/` | |
| memory, GC | `memory/` | `code/frames` (JIT roots), `contexts/unloading` (keepers) | | |
| runtime contract | `runtime/` | | | |
| threading | `threading/` | `threading/` | | |
| devices, console | `devices/` | | `common/hardware`, `common/virtio`, `host/shell` | |
| types, code | | `types/`, `code/` | | |
| code cache | | `code/codecache` | `apps/codecache` | |
| app lifecycle | | `contexts/` | `apps/` | `common/app`, `ipc/` |
| BCL ABI | | `abi/` | `apps/platform` | |
| storage, network | | | `io/` | `web/` |
| input | `devices/` (PS/2 IRQ) | | `input/` | `ui/platforms` |
| graphics | `devices/console` (framebuffer) | | `graphics/` | `graphics/`, `ui/engine` (render) |
| UI | | | | `ui/` |
| dev tools | | | | `dev/` |

### 4.3 Slice template

```text
<slice>/
  README.md        what it is, entry points, links up and down the feature path
  *.md             plans, results, flows for this slice
  <code>/          one or more projects or AOT source folders, each named for what it is
  tests/           unit/, image/ (in-kernel), apps/ (IL fixtures, image code), reference data, host harnesses
  tools/           generators, scripts, vendored generator input, spikes (host code, rule 7)
```

Small slices leave out what they do not need. A slice with only code and no tests may be a leaf, with its files at its root.

## 5. Target tree and mapping

The tree is abridged and shows where each piece comes from; `[n]` is the folder's number of subfolders. File-level placement inside a leaf is the implementer's call.

```text
/  [5]                     README.md (index), LICENSE, THIRD_PARTY_NOTICES.md, global.json, Directory.Build.props/.targets, Directory.Packages.props,
                           OsNet.proj (the build's root: imports each layer's layer.targets and common/build/*.targets)
common/  [5]               README.md, OS-Plan.md (whole), Status.md (README's status log), OS-Research.md,
                           Tech-Debt.md (ID index once split), Restructure-Plan.md
  build/                   the image's and the tests' targets, layer and structure checks
                           ← qemu.sh, fetch-runtime-sources.sh
  tools/                   symbolize.sh, profile-report.cs, qemu-monitor.cs
  tests/                   system-test runner; cases are registered per slice   ← system/ (OsNet.SystemTest, C# since Build-Plan M6)
  paths/                   feature-path walkthroughs across layers (input, storage, network, graphics, app lifecycle)
  third_party/             fonts/terminus (used by the 1-boot console and the 3-system display)

1-boot/  [6]               README.md, Tech-Debt.md (its layer's rows), layer.targets, Directory.Build.props, OsNet.Nucleus.csproj (stage 5)
  common/  [3]             diagnostics/ (Log, Panic, CrashDiagnostics, Profiler, ThreadDump), security/ (Digests),
                           testing/ (in-image harness: KernelTest, KernelTests, TestWatchdog)
  machine/  [5]            boot/ (entry.S, linker.ld, limine.conf, Boot/*.cs, fetch-limine.sh), x64/ (Arch/X64),
                           acpi/, time/ (TSC, PIT, RTC, timer), tests/ (SmpTests)   Interrupt-Path-Plan.md
  memory/  [4]             physical/ (frames, page tables, address space, TLB, NativeHeap), gc/ (GcHeap, GcEnvironment,
                           GcStatistics, Finalization), gc-native/ (native/gc, build-native-gc.sh),
                           tests/ (FrameBitmapTests, GcTests)
  runtime/  [3]            contract/ (RuntimeContract, RuntimeServices, ClasslibFunctions, MethodTable, Modules,
                           StringData), exceptions/ (HardwareExceptions, Unwinding/*), tests/ (ExceptionTests,
                           CallFrameInfoTests)
  threading/  [3]          scheduler/, sync/ (locks, events, spin lock, interrupt guard, TLS),
                           tests/ (ThreadingTests)   Scheduling-Plan.md
  devices/  [5]            pci/ (PciBus, PciDevice, MsiX), capabilities/ (Capabilities, HandleTable, Machine,
                           QemuDebugExit), legacy/ (Ps2Keyboard, Serial16550), console/ (framebuffer console, PSF,
                           line editor, KernelShell), tests/ (DeviceTests)   Keyboard-Input-Path.md, Keyboard-Code-Flow.md

2-runtime/  [6]            README.md, Tech-Debt.md (its layer's rows), layer.targets, OsNet.Kernel.csproj (the image)
  common/  [4]             engine/ (ExecutionEngine, SystemHost, Statics, NativeList, CoreLib), image/ (KernelMain),
                           bindings/ (engine half of OsNet.Runtime: ThreadRoles, TypeServices; Tech-Debt L1),
                           tests/ (RuntimeTests, ExecutionTests, BenchTests; apps Smoke, Hello, Primes, RuntimeBench)
                           Runtime-Perf-Plan.md
  types/  [5]              upstream/ (TypeSystem, Compiler, MetadataTransform), loader/ (AppTypeSystemContext,
                           AppTypeLoader, RuntimeTypes, TypeHeap), reflection/ (AppReflection), tools/ (MetadataGen,
                           gen-typesystem-sources.cs), tests/ (TypeSystemTests, BindingTests)
  code/  [6]               jit/ (Runtime/Jit, JitHost.*, MethodEntryPoints, VirtualInvokeStub, RetiredCode),
                           jit-native/ (native/jit), codecache/ (Execution/Caching), frames/ (JitFrames,
                           StackTraceNames, JitFailure, System.Private.StackTraceMetadata, JIT-frame GC roots),
                           tools/ (build-native-jit.sh, build-libm.sh, fetch-musl.sh, gen-jit-callbacks.cs, jit-layout,
                           spikes/s1-clrjit), tests/ (CodeGenerationTests, CodeCacheTests, VectorRegisters;
                           apps Objects, Derived, Fault)   GC-Roots-Plan.md
  contexts/  [4]           loading/ (LoadContext*, AssemblyRequests, AppClassLibrary, AddressMap), isolation/
                           (Isolation, CrossCalls, AppObjects), unloading/ (ContextCollector, keepers),
                           tests/ (UnloadTests, IsolationTests, AddressMapTests; apps Missing, Leaky, Churn)
  threading/  [2]          app-threads/ (AppThreads, SchedulingRedirects, ContinuationLayout),
                           tests/ (apps Threads, Tasks, SchedBench)
  abi/  [3]                system-native/ (SystemNative*, CryptoNative, Errno), exports/ (KernelExports,
                           LoadContextExports, NativeBinding, gen-export-table.sh), tests/ (SystemHostTests)

3-system/  [6]             README.md, Tech-Debt.md (its layer's rows), layer.targets, OsNet.Host.csproj (composition root)
  common/  [4]             contracts/ (OsNet.Abstractions; split ports from app contracts in stage 5, Tech-Debt L6),
                           hardware/ (InterruptLine, PciFunction, Nucleus, PCI enumerator and drivers),
                           virtio/ (transport, Virtqueue, RangeAllocator), tests/ (the layer's unit-test runner)
  host/  [3]               core/ (Program, Nucleus*, lifetimes, RestartPolicy, KernelCommandLine*, PowerControl,
                           SystemStatusService, logger, SelfTestService core), shell/ (ShellService, sessions,
                           ShellOptions, TerminalService), tests/ (RestartPolicyTests, KernelCommandLineTests)
  apps/  [4]               manager/ (Apps/*), codecache/ (CodeCacheService), platform/ (OsNet.Platform),
                           tests/ (CrossCallTests, CompressionTests)
  io/  [2]                 storage/ [4] (OsNet.Storage, virtio-blk, service, tests: FatTests, apps DiskHello,
                           DiskBench, Bcl), network/ [5] (OsNet.Network, virtio-net, service, tools: echo server,
                           HttpLoad, tests: NetworkTests, app Net)
  input/  [5]              virtio-input/, ps2/ (Ps2KeyboardService), service/ (InputService, InputDevices,
                           PointerCursorService), layouts/ (*.kbd), tests/ (InputServiceTests, app InputEcho)
                           Input-Plan.md
  graphics/  [5]           display/ (Edid, FirmwareFramebuffer, TextScreen, PsfFont, ScreenService), virtio-gpu/
                           (VirtioGpu*, Venus.cs), vulkan/ (OsNet.Vulkan, VulkanService, GpuCommands,
                           SelfTestService.Gpu*/Vulkan), tools/ (gen-venus.py, venus-subset.txt, venus-vectors,
                           venus-guest*, venus-protocol, AmdGen), tests/ (DisplayTests, VirtioGpuTests,
                           VenusEncoderTests, VenusReferenceStreams, VulkanFrontEndTests, Amd*Tests)   GPU-Plan.md (V0–V4)

4-apps/  [6]               README.md, Tech-Debt.md (its layer's rows), layer.targets
  common/  [3]             app/ (portable OsNet.Runtime: App, AppHost, Cross, Revocable, Isolated), generators/
                           (OsNet.Generators), vulkan/ (apps/Vulkan: fixes the upward reference)
  ui/  [5]                 UI-Plan, UI-Engine-Plan, Interaction-Plan, Components-Plan, System-UI-Plan, Panels-Plan,
                           Cross-Platform-Plan (.md)
    engine/  [5]           OsNet.Ui, OsNet.Ui.Text, OsNet.Ui.Vulkan, fonts/ (liberation), tools/ (gen-css-*,
                           gen-entities, gen-unicode)
    framework/  [3]        OsNet.Ui.Components, OsNet.Ui.App, sdk/
    platforms/  [6]        common/ (OsNet.Ui.Platform), osnet/, wayland/, x11/, win32/, android/ (platform + AndroidHost)
    apps/  [5]             desktop/, uidemo/, settings/ (dom: Settings, razor: RazorSettings),
                           tasks/ (dom: TaskList, razor: RazorTasks), htmlview/
    tests/  [5]            UiTests/, reference/ (ui-reference, page-*.png), motion/, tools/ (ui_reference,
                           text_reference, ui-test-images), spikes/ (u1-html)
  graphics/  [3]           compute/ (VulkanCompute, Mandelbrot, Text3D), raster/ (Triangle, Cubes, Textures),
                           tests/ (harness: OsNet.GpuHarness, gpu-reference, gpu-baseline.json)   GPU-Plan.md V5 part
  web/  [3]                Web, GenericHost, Httpd
  ipc/  [4]                Greeting, GreetServer, GreetClient, tests/ (app Hostile: it references Greeting)
  dev/  [3]                Csc, Csi, disk/ (data-disk sample sources demo.cs, greet.cs)
```

Tech-Debt.md splits by layer once the code has moved, when the paths its rows cite place them. IDs (C28, R29, L1, …) stay stable, and `common/Tech-Debt.md` indexes them.

## 6. Build

- **Root build.** It becomes thin and includes each layer's build rules and `common/build`'s (since Build-Plan.md M2: `OsNet.proj` importing `layer.targets` and `common/build/*.targets`).
  - Each layer gets its own targets, for example one to build it and one to test it.
  - Existing target names (`run`, `check`, `test`, `gpu-test`, `ui-test`, `window`, `sdk`, `android`, …) stay as aliases.
- **Output paths.** `Directory.Build.props` names output by project name, so moving projects does not change `build/bin/...` paths. The image's lists of assemblies survive the moves.
- **Layer property.** Each layer gets a `Directory.Build.props` that sets the layer (Tech-Debt L8). A check fails the build when a project references a project of a higher layer, or when a portable project references an `osnet` P/Invoke.
- **Structure check.** A check in `common/build` enforces Section 4.1's rules 1–2: count the subfolders, and list the non-index files in each folder that has subfolders. It runs in `dotnet build -t:Check` and in CI.
- **Kernel image.**
  - **Stages 1–4:** `2-runtime/OsNet.Kernel.csproj` globs sources from both 1-boot and 2-runtime, so the move is folder-only and no seams are needed.
  - **Stage 5:** 1-boot becomes `OsNet.Nucleus`. ILC already links several assemblies into one `.o`. The ten upward references become registration seams that the composition root wires at start.
- **`OsNet.Host.csproj` at `3-system/`'s root** globs the service files from the slices: the host, apps, input, graphics and io services. It stays one assembly until Open decision 2 is settled.
- **System tests.** `system-test.py` becomes a runner in `common/tests`. Each slice registers its own cases (Open decision 6).

## 7. Tests

| Kind | Today | Target |
|---|---|---|
| Unit, stock .NET | `tests/HostTests` (4 layers), `tests/UiTests` | Sources in `<slice>/tests`. One runner project per layer in `<layer>/common/tests` globs them. UI keeps its own project. |
| In-image | `src/Kernel/Testing` | `<slice>/tests`, compiled into the test image as today; the harness lives in `1-boot/common/testing` |
| IL fixtures | `apps/*` | `<slice>/tests` (rule 5) |
| System | `tools/system-test.py` | Runner in `common/tests`, cases per slice |
| Reference images | `tests/gpu-reference`, `tests/ui-reference` | `4-apps/graphics/tests`, `4-apps/ui/tests/reference` |

## 8. Stages

Each stage moves code, its tests, its docs and its build rules together, then runs the full baseline and commits.

0. **Baseline.**
   - Commit or stash the work in flight. Today that is `Makefile`, the `.kbd` layouts, `InputServiceTests`, `ui/sdk` and `Interrupt-Path-Plan.md`.
   - Record results:
     - `dotnet build -t:Check`, host tests, `ui-test`, `gpu-test` and `venus-test`;
     - the ramdisk and disk file lists;
     - the image size.
   - Add, in report-only mode:
     - the doc link check;
     - the layer property and its check;
     - the structure check.
1. **Skeleton and docs.**
   - Create the layer folders and their `README.md` indexes.
   - Move every plan to its layer or slice under its own name (decided: names are unique and stable, so references by name need no rewrite); fix relative links; run the link check.
   - `OS-Plan.md` stays whole in `common/` (cross-layer). The README's status log moves to `common/Status.md`, its nucleus rules to `1-boot/README.md`.
2. **Layer 4.** Move `apps/`, `ui/`, `ui/sdk` and `AndroidHost`. Move `apps/Vulkan` to `4-apps/common/vulkan`. Move test fixtures to their slices. Regroup inside `OsNet.Ui`.
3. **Layer 3.**
   - Move `host/*` and `framework/OsNet.Abstractions` into slices. Folders only: the assemblies stay as they are.
   - Split `HostTests` by layer.
4. **Layers 1 and 2, folders only.** Split `src/Kernel`, `native/`, `boot/`, `src/TypeSystem|Compiler|MetadataTransform` and `framework/System.Private.StackTraceMetadata` into slices. Keep one kernel csproj.
5. **Seams and splits.**
   - Split the kernel image into assemblies (`OsNet.Nucleus`).
   - Split `OsNet.Runtime` into the app API and the bindings (Tech-Debt L1).
   - Split `OsNet.Abstractions` into ports and contracts (Tech-Debt L6).
   - Decide the driver and service assembly granularity (Open decision 2).
   - Switch the layer and structure checks to enforcing.
6. **Build split.** Move to per-layer `.mk` files and the per-slice system-test cases.

Stages 1–4 are pure moves plus path fixes. All risk of changed behaviour sits in stage 5.

## 9. Risks and failure modes

- **Path coupling.** Paths are hard-coded in:
  - about 63 build files (Makefile, csproj, props/targets, Python and shell);
  - `.vscode`, CI and `.claude`;
  - the agent memory files.

  Mitigation: `git grep` for every old root after each stage, so that none remain.
- **Doc references.** Around 1,100 references, many as "OS-Plan.md D64" inside code comments. A rewrite by hand would drift. Script it, and keep the IDs stable.
- **History.** `git mv` keeps blame, and `git log --follow` works file by file. Moves and content edits go in separate commits, so rename detection holds.
- **Image content.** The ramdisk layout (`/system`, `/apps`) comes from the build's lists. A move must not change it. Compare file lists against the baseline.
- **Globbing across slices.** `OsNet.Host.csproj` and, until stage 5, the kernel csproj glob files from slices. A file that lands in the wrong folder silently joins or leaves an assembly. Compare the compiled file lists against the baseline.
- **Assembly splits change boot.** More assemblies mean more code-cache units (P8) and more metadata to load (`osnet.metadata`). Measure boot time and image size in stage 5 before accepting.
- **Seams in the nucleus.** Upward calls turned into registered function pointers must be set before first use. Panic and crash paths need them most: a panic before registration must still print something.
- **The 6-folder limit forces groupings.** Some names become broader (`io/`, `devices/`, `code/`), so a feature sits one level deeper. The slice vocabulary table in Section 4.2 and the walkthroughs in `common/paths/` keep features findable.
- **Deep paths.** Example: `4-apps/ui/platforms/android/...`. This is harmless on Linux. Check Win32 platform builds against MAX_PATH.
- **Folder names that start with a digit.** C# namespaces are not tied to folders, so `RootNamespace` and namespaces do not change.

## 10. Test intentions

- After every stage, the baseline suites pass the same set.
- The ramdisk and disk file lists equal the baseline, and so do the source lists compiled into each assembly.
- Each layer builds on its own:
  - 4-apps portable projects build without layers 1–3, apart from the contracts;
  - 3-system builds without 4-apps;
  - after stage 5, 1-boot builds without 2-runtime.
- Both checks are proven to work:
  - the layer check fails on an injected upward reference;
  - the structure check fails on a seventh subfolder, and on a code file next to subfolders.
- The link check finds zero dangling links.

## 11. Open decisions

1. **Folder names.** Decided: numbered (`1-boot/`), so they sort in layer order.
2. **Driver and service assembly granularity.**
   - Option one: one assembly per slice (for example, virtio-net beside `OsNet.Network`).
   - Option two: keep the grouped `OsNet.Drivers` and `OsNet.Host`, which glob from the slices.
   - Decide by measuring boot time and code-cache size.
   - Decided for now: grouped (option two), the assemblies whole in `3-system/common` and `3-system/host`, grouped by slice inside. A split adds assemblies to `/system` that every boot loads, links from the code cache and describes in `osnet.metadata`; take it only with a measurement: boot to the host's shell cold and warm (`dotnet build -t:NetBench`, `jitcache=off`), and the boot image's code-cache and metadata sizes, before and after.
3. **Placing the GC.** Decided: the GC and its EE glue in `1-boot/memory/gc`; the load-context side (`ContextCollector`, keepers) in `2-runtime/contexts/unloading`, reached through `UnloadingHooks`.
4. **Citation format in comments.** Decided: doc name + ID, unchanged; doc names are unique and stable.
5. **Splitting UiTests.** Decided: one project, grouped by area inside (engine, interaction, components, hosting).
6. **System-test case registration.** Decided: neither. The system test boots the whole stack and drives apps of every layer, so by rule 5 it is a cross-layer suite and stays whole in `common/tests`; its steps run in order in one boot, and each names the plan stage it checks.
7. **Fixtures that reference upper layers.** Decided: rule 5; `Hostile` is in `4-apps/ipc/tests` beside `Greeting`, and `CrossCallTests` in `4-apps/ipc/tests/unit`.
8. **Index files.** Decided: build manifests (`*.csproj`, `*.mk`, `Directory.Build.*`) count as index files; `common/build/check-structure.py` (since Build-Plan M4 a C# program, since M9 `common/build/tools/tree-check.cs`) allows them.

## 12. Progress

As of 2026-11-29, on master. Each stage was checked with `dotnet build -t:Check` (and `venus-test` where the host GPU was quiet enough).

- **Stage 0, done.** Baseline recorded; in-flight work committed; `common/build/check-structure.py`, `check-layers.py` and `check-links.py` (one C# file since Build-Plan M4, `tree-check.cs`); tools find the root by `global.json`.
- **Stage 1, done.** Plans moved under their own names (decided: names are unique and stable, so references by name need no rewrite). `OS-Plan.md` stays whole in `common/`; the README became the index, its status log `common/Status.md`, its nucleus rules `1-boot/README.md`.
- **Stages 2–4, done.** Every layer moved; each move is a renames-only commit followed by the path fixes, so history follows the files. The tree meets §4.1 everywhere (`dotnet build -t:TreeCheck`, in the unit tier, enforcing).
  - Deviations from §5: projects keep their names as folder names; `OsNet.Drivers`, `OsNet.Runtime` and `OsNet.Abstractions` sit whole in `3-system/common`, `OsNet.Host` in `3-system/host` (grouped by slice inside); the reference pages sit beside their images (`/disk/pages/*.png`, the HTML changed accordingly); `KernelTests.cs` (the in-image runner, with the M1 suites) sits in `2-runtime/common/image`.
  - Host-side unit tests run as one project per layer (`<layer>/common/tests`) over each slice's `tests/unit`.
- **Stage 5, in part.** The nucleus is its own assembly, `1-boot/OsNet.Nucleus.csproj`; its three upward calls became `UnloadingHooks`, `Panic.CheckedCodeName` and the recovery shell's move to `2-runtime/common/image`. Not part of the restructure after all: the `OsNet.Runtime` split (Tech-Debt L1) and the `OsNet.Abstractions` split (L6) change what apps reference, and the register leaves both to a decision on the portability review's recommendations (2026-11-30, in their rows); the assemblies sit in `3-system/common` until then. The driver and service assemblies stay grouped (open decision 2).
- **Stage 6, in part.** The Makefile is split by layer (`<layer>/layer.mk`, `common/build/image.mk`, `common/build/tests.mk`); every target's dry run matched the single Makefile's. `Tech-Debt.md` is split by layer with an ID index in `common/`. The system test stays whole (open decision 6).
- **Found on the way.** Tech-Debt C34 (the GC faulting on an unloaded context's freed MethodTables) recurred once in a Venus run; recorded with its evidence in `2-runtime/Tech-Debt.md`.

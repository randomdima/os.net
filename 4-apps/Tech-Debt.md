# 4-apps: apps and portable libraries — Tech debt

This layer's open items. The columns, the phases and the rules (remove an item when it is fixed) are the register's: [common/Tech-Debt.md](../common/Tech-Debt.md), which also indexes every ID. Sections keep the register's numbers.

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E28 | `4-apps/common/tools/OsNet.Generators/CopyingProxyGenerator.cs`, `3-system/common/OsNet.Runtime/Cross.cs` | Copying proxies (D44) are synchronous: a Task-returning member runs a blocking call on the caller's pool and blocks a host pool thread until the callee's task completes; a cancellation token does not cross (the callee gets none); a large buffer is copied twice through the kernel, never transferred. Members with types the generator cannot copy (dictionaries, ref parameters, generic methods) throw `NotSupportedException` when called isolated. | An asynchronous transport (a reply that completes a task), cancellation as a cross-universe call, buffers transferred by remapping, dictionaries in the codec. | M | Later |

## 4. Services: platform ABI, storage, network, drivers

No open items.

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T17 | `4-apps/graphics/tests/harness/Baselines.cs` (`JudgeRun`), `4-apps/graphics/tests/harness/gpu-baseline.json` | The GPU baselines (GPU-Plan V5, OS-Plan D54) judge latencies only when the host's GPU and CPUs were quiet before the step: on a host that is always busy (the RX 9070 also drives the desktop and other workloads) they are only reported, and a regression there goes unnoticed until a quiet run. | Calibrate each run against the host's own driver measured just before (an empty submission natively, as `dotnet build -t:GpuReference` runs the samples) and judge the guest's cost above it, which load moves far less. Quiet before is not quiet during: on 2026-12-01 a run judged quiet (GPU 6%, CPUs up to 54% a step earlier) failed three latencies at about twice their baseline (`fence_round_trip_ms` 0.153 against 0.07), and the rerun passed; the calibration would catch that too. | S | Any |
| T25 | `common/tests/system`, `4-apps/graphics/tests/harness`, `Directory.Packages.props` (`BlazorNativeVersion`) | The UI engine's GPU time per frame is not measured in the Venus guest, and its continuous motion does not pace on present waits. The pinned Blazor Native package predates htmlview's GPU report (`--frames N`, Blazor Native 5df0417) and the pacing (its Tech-Debt S64). GPU-Perf-Plan.md F0 had the step and its metric ready, but removed them; the Blazor Native checkout had uncommitted work, so it was not repacked. | Once Blazor Native is committed: `make -C ../blazor-native pack`, pin the version. Then add `run htmlview /disk/pages/08-states.html 1 --offscreen --frames 120` to the Venus suite, expecting "GPU per frame: median", and the metric `gpu_frame_ui_ms` (lower, 1.5× + 0.05 ms, quiet GPU). Once S64 is in, also measure htmlview's motion page paced (present to shown). | S | Any |

## 8. Layering and portability

Found in a survey of project references and os.net-specific code on 2026-11-29, against OS-Plan.md §3.14 (D64): apps and their libraries must run unchanged on any .NET runtime. **X0** is Cross-Platform-Plan.md's stage of that name.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| L5 | `4-apps/ui/apps/Desktop/DesktopRoot.razor:73` (`/disk/config/desktop.conf`), `4-apps/dev/Csc` (`/system`, `/disk/apps`), `4-apps/dev/disk/demo.cs:57` (`/disk/demo-output.txt`) | Hard-coded os.net paths in code that is, or should be, portable. | Locations from the app's base directory, configuration or the environment, with os.net's paths as defaults supplied by its platform. `Desktop` is an os.net system app, so for it marking is enough; `Csc` decides by whether it is meant to run elsewhere. | S | Any |
| L12 | `4-apps/ipc` (`GreetClient`, `GreetServer`, `Greeting`), `4-apps/dev/Csi` | Not marked as os.net system apps, and undefined off os.net: `GreetClient` throws from `App.Services` instead of turning the feature off (§3.14); `GreetServer` runs only under the app manager (`[AppStartup]`); `Csi` needs `IAppManager.RunImage` (it no longer ships its own copy of `OsNet.Runtime`: `Private="false" PrivateAssets="all"`, 2026-11-30). L7's review classes them, with `Desktop`, `Hostile`, the Vulkan samples and `Csc` (while L5 stands), as system apps; `Httpd`, `Web` and `GenericHost` as portable. | Mark them (L8's marker), add the IPC trio to §3.14's list. | S | Any |

## 9. Cross-platform UI

Moved with the UI engine to Blazor Native (2026-11-29), IDs kept: S42, S43, S50, S51 and W1–W22 are in its `docs/Tech-Debt.md` ([ui/README.md](ui/README.md)).

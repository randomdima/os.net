# 4-apps: apps and portable libraries — Tech debt

This layer's open items. The columns, the phases and the rules (remove an item when it is fixed) are the register's: [common/Tech-Debt.md](../common/Tech-Debt.md), which also indexes every ID. Sections keep the register's numbers.

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E28 | `4-apps/common/OsNet.Generators/CopyingProxyGenerator.cs`, `3-system/common/OsNet.Runtime/Cross.cs` | Copying proxies (D44) are synchronous: a Task-returning member runs a blocking call on the caller's pool and blocks a host pool thread until the callee's task completes; a cancellation token does not cross (the callee gets none); a large buffer is copied twice through the kernel, never transferred. Members with types the generator cannot copy (dictionaries, ref parameters, generic methods) throw `NotSupportedException` when called isolated. | An asynchronous transport (a reply that completes a task), cancellation as a cross-universe call, buffers transferred by remapping, dictionaries in the codec. | M | Later |

## 4. Services: platform ABI, storage, network, drivers

No open items.

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T17 | `4-apps/graphics/tests/harness/gpu_harness.py` (`judge_run`), `4-apps/graphics/tests/harness/gpu-baseline.json` | The GPU baselines (GPU-Plan V5, OS-Plan D54) judge latencies only when the host's GPU and CPUs were quiet before the step: on a host that is always busy (the RX 9070 also drives the desktop and other workloads) they are only reported, and a regression there goes unnoticed until a quiet run. | Calibrate each run against the host's own driver measured just before (an empty submission natively, as `make gpu-reference` runs the samples) and judge the guest's cost above it, which load moves far less. | S | Any |

## 8. Layering and portability

Found in a survey of project references and os.net-specific code on 2026-11-29, against OS-Plan.md §3.14 (D64): apps and their libraries must run unchanged on any .NET runtime. **X0** is Cross-Platform-Plan.md's stage of that name.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| L5 | `4-apps/ui/apps/Desktop/DesktopRoot.razor:73` (`/disk/config/desktop.conf`), `4-apps/dev/Csc` (`/system`, `/disk/apps`), `4-apps/dev/disk/demo.cs:57` (`/disk/demo-output.txt`) | Hard-coded os.net paths in code that is, or should be, portable. | Locations from the app's base directory, configuration or the environment, with os.net's paths as defaults supplied by its platform. `Desktop` is an os.net system app, so for it marking is enough; `Csc` decides by whether it is meant to run elsewhere. | S | Any |
| L11 | `4-apps/web/Web/Program.cs:31`, `4-apps/web/GenericHost/Program.cs:30` | Both read `App.Current` straight in `Main`. `OsNet.Runtime` is referenced with `Private="false"`, so off os.net the DLL is missing and compiling `Main` throws `FileNotFoundException`. (`SampleRun` guards the same call with an `OsNet.System` check in a `NoInlining` method.) | Raise SIGTERM per app (S32), so Generic Host's own lifetime stops them with no os.net code, and drop the reference; meanwhile SampleRun's guard. | S | Any |
| L12 | `4-apps/ipc` (`GreetClient`, `GreetServer`, `Greeting`), `4-apps/dev/Csi` | Not marked as os.net system apps, and undefined off os.net: `GreetClient` throws from `App.Services` instead of turning the feature off (§3.14); `GreetServer` runs only under the app manager (`[AppStartup]`); `Csi` needs `IAppManager.RunImage` and ships its own copy of `OsNet.Runtime` (no `Private="false"`). L7's review classes them, with `Desktop`, `Hostile`, the Vulkan samples and `Csc` (while L5 stands), as system apps; `Httpd`, `Web` and `GenericHost` (after L11) as portable. | Mark them (L8's marker), add the IPC trio to §3.14's list; `Csi` references `OsNet.Runtime` with `Private="false" PrivateAssets="all"`. | S | Any |
| L13 | `4-apps/common/Vulkan/Presentation.cs:228`, `Gpu.cs:40-45` | The Vulkan samples require `VK_KHR_display` and enable it unchecked, so where the loader lacks it (Windows) `vkCreateInstance` fails and the sample exits 3 instead of going off screen, though `SampleRun` is written to run elsewhere. | Enable only the instance extensions `vkEnumerateInstanceExtensionProperties` reports; without the display extension, run `--offscreen`. | S | Any |
| L14 | `4-apps/web/Httpd/Program.cs:20`, `4-apps/web/GenericHost/Program.cs:35`, `4-apps/dev/Csi/Program.cs:23` | Counts returned as exit codes (requests served, greetings, failures): elsewhere non-zero means failure, and Linux keeps 8 bits, so 256 failures in csi exit 0. | Exit 0 or 1 and print the count; update the system test's expectations. | S | Any |

## 9. Cross-platform UI

Moved with the UI engine to Blazor Native (2026-11-29), IDs kept: S42, S43, S50, S51 and W1–W22 are in its `docs/Tech-Debt.md` ([ui/README.md](ui/README.md)).

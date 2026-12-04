# 4-apps: apps and portable libraries — Tech debt

This layer's open items. The columns, the phases and the rules (remove an item when it is fixed) are the register's: [common/Tech-Debt.md](../common/Tech-Debt.md), which also indexes every ID. Sections keep the register's numbers.

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E28 | `4-apps/common/tools/OsNet.Generators/CopyingProxyGenerator.cs`, `3-system/common/OsNet.Runtime/Cross.cs` | Copying proxies (D44) are synchronous: a Task-returning member runs a blocking call on the caller's pool and blocks a host pool thread until the callee's task completes; a cancellation token does not cross (the callee gets none); a large buffer is copied twice through the kernel, never transferred. Members with types the generator cannot copy (dictionaries, ref parameters, generic methods) throw `NotSupportedException` when called isolated. | An asynchronous transport (a reply that completes a task), cancellation as a cross-universe call, buffers transferred by remapping, dictionaries in the codec. | M | Later |

## 4. Services: platform ABI, storage, network, drivers

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| S93 | `4-apps/web/Admin` (its page `admin.html` included), `3-system/host/OsNet.Host/core/LogHistoryService.cs`, `1-boot/common/diagnostics/Log.cs` (the 4 MiB history), the device image's `Apps.Start=admin`, `common/tools/remote` | What [Remote-Diagnostics-Plan.md](../common/Remote-Diagnostics-Plan.md) A1's admin service, A2's admin page and A3's client still owe on real hardware. On the Ryzen 7 255 mini PC (2026-12-02, that plan's §9 "A1–A5 on the device") the service started from the stick's RAM disk and listened 0.9 s after boot, and `osnet-remote` drove it over the LAN: `status`, `exec`, `log`, `log --follow` seeing a line `exec` provoked, `put` of 16 MiB (94 MiB/s, checked), `run` of two builds of one app on one boot, `reboot`, `reload` and `test`; the page's HTML came back from `curl`. Never seen: the page in a browser on the development machine (the live log, the errors view, the WebSocket shell, the state panels). `GET /screen` with `osnet-remote screen` ([GPU-Device-Plan.md](../3-system/graphics/GPU-Device-Plan.md) R0) has run on the device since 2026-12-02 (R1's session, that plan's §10): the console on six reloaded boots, read in 9.5 ms to 1.8 s (the slow calls were Tech-Debt S104, fixed on 2026-12-02: 14.5 to 34 ms since), encoded in 10 to 142 ms. Checked instead of the page: the device-like machine's host run (`dotnet build -t:KernelDevice`), which calls every route through a forwarded port, follows the live log across a reconnect, compares `status` run remotely with the console's, fetches the page, finds a provoked warning and three provoked exceptions with their stacks in the errors-only log and runs a session of the WebSocket shell, then drives the machine with the client (`RemoteCheck`: status, exec, put/get/rm, log --follow, two builds of one app swapped in on one boot); unit tests of the live log's events, the shell output's framing, the errors' classification, a failing request's log entry and the file routes' paths. | Open `http://ADDRESS:8081/` in a browser on the development machine and go through the page's checks in Engineering-Notes.md ("The admin service"), the WebSocket shell included; record the result in the plan's §9. | S | Later |

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T17 | `4-apps/graphics/tests/harness/Baselines.cs` (`JudgeRun`), `4-apps/graphics/tests/harness/gpu-baseline.json` | The GPU baselines (GPU-Plan V5, OS-Plan D54) judge latencies only when the host's GPU and CPUs were quiet before the step: on a host that is always busy (the RX 9070 also drives the desktop and other workloads) they are only reported, and a regression there goes unnoticed until a quiet run. | Calibrate each run against the host's own driver measured just before (an empty submission natively, as `dotnet build -t:GpuReference` runs the samples) and judge the guest's cost above it, which load moves far less. Quiet before is not quiet during: on 2026-12-01 a run judged quiet (GPU 6%, CPUs up to 54% a step earlier) failed three latencies at about twice their baseline (`fence_round_trip_ms` 0.153 against 0.07), and the rerun passed; the calibration would catch that too. | S | Any |

## 8. Layering and portability

Found in a survey of project references and os.net-specific code on 2026-11-29, against OS-Plan.md §3.14 (D64): apps and their libraries must run unchanged on any .NET runtime. **X0** is Cross-Platform-Plan.md's stage of that name.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| L5 | `4-apps/ui/apps/Desktop/Native/DesktopStartup.cs` (`/disk/apps/`, the manifests' default, in the native startup and `--Manifests=` overrides it; the settings file went with the old page, Desktop-Plan DT1), `4-apps/dev/Csc` (`/system`, `/disk/apps`), `4-apps/dev/disk/demo.cs:57` (`/disk/demo-output.txt`) | Hard-coded os.net paths in code that is, or should be, portable. | Locations from the app's base directory, configuration or the environment, with os.net's paths as defaults supplied by its platform. `Desktop` is an os.net system app, so for it marking is enough; `Csc` decides by whether it is meant to run elsewhere. | S | Any |
| L12 | `4-apps/ipc` (`GreetClient`, `GreetServer`, `Greeting`), `4-apps/dev/Csi` | Not marked as os.net system apps, and undefined off os.net: `GreetClient` throws from `App.Services` instead of turning the feature off (§3.14); `GreetServer` runs only under the app manager (`[AppStartup]`); `Csi` needs `IAppManager.RunImage` (it no longer ships its own copy of `OsNet.Runtime`: `Private="false" PrivateAssets="all"`, 2026-11-30). L7's review classes them, with `Desktop`, `Hostile`, the Vulkan samples and `Csc` (while L5 stands), as system apps; `Httpd`, `Web` and `GenericHost` as portable. | Mark them (L8's marker), add the IPC trio to §3.14's list. | S | Any |

## 9. Cross-platform UI

Moved with the UI engine to Blazor Native (2026-11-29), IDs kept: S42, S43, S50, S51 and W1–W22 are in its `docs/Tech-Debt.md` ([ui/README.md](ui/README.md)). What os.net's platform needs of the engine is kept here until Blazor Native takes it.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| S131 | `4-apps/ui/platforms/BlazorNative.Platform.OsNet/OsNetPlatform.cs` (`DeviceScale`), Blazor Native's `UiHost` (`FollowRatio`, `PassWait`) | A change of the system's display scale (`display scale`, the desktop's settings) reaches a running UI only at its next pass: the engine reads `UiPlatform.DeviceScale` every pass, but an idle page waits up to 250 ms (`IdleWaitMilliseconds`) in the platform's `Wait`, and the platform has no way to end that wait but an input event. Seen on the device (GPU-Device-Plan.md §10, "R12's follow-up"): the restyle follows within a quarter of a second. | Blazor Native: a platform call that wakes the loop (or a ratio-changed notification Wayland's scale events could use too); os.net's platform calls it from `IDisplaySettings.WaitForChangeAsync`. An engine change, not made here. | S | Any |

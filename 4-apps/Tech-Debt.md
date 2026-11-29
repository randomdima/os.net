# 4-apps: apps and portable libraries — Tech debt

This layer's open items. The columns, the phases and the rules (remove an item when it is fixed) are the register's: [common/Tech-Debt.md](../common/Tech-Debt.md), which also indexes every ID. Sections keep the register's numbers.

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E28 | `4-apps/common/OsNet.Generators/CopyingProxyGenerator.cs`, `3-system/common/OsNet.Runtime/Cross.cs` | Copying proxies (D44) are synchronous: a Task-returning member runs a blocking call on the caller's pool and blocks a host pool thread until the callee's task completes; a cancellation token does not cross (the callee gets none); a large buffer is copied twice through the kernel, never transferred. Members with types the generator cannot copy (dictionaries, ref parameters, generic methods) throw `NotSupportedException` when called isolated. | An asynchronous transport (a reply that completes a task), cancellation as a cross-universe call, buffers transferred by remapping, dictionaries in the codec. | M | Later |

## 4. Services: platform ABI, storage, network, drivers

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| S47 | `4-apps/graphics/compute/VulkanCompute` (`bench`), the Venus suite | Once in a full Venus run (2026-11-29), `vkQueueSubmit call (empty command buffer)` reported 120 B allocated over 1000 calls, so the step failed; it passed alone right after (0 B). Something on the app thread allocates once in a while: a tier-up, a lazily made object in the binding, or a one-off in the runtime. | Run the bench with an allocation trace when it recurs, and find the allocation's stack; until then, a rerun of the step decides. | S | Any |

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T17 | `4-apps/graphics/tests/harness/gpu_harness.py` (`judge_run`), `4-apps/graphics/tests/harness/gpu-baseline.json` | The GPU baselines (GPU-Plan V5, OS-Plan D54) judge latencies only when the host's GPU and CPUs were quiet before the step: on a host that is always busy (the RX 9070 also drives the desktop and other workloads) they are only reported, and a regression there goes unnoticed until a quiet run. | Calibrate each run against the host's own driver measured just before (an empty submission natively, as `make gpu-reference` runs the samples) and judge the guest's cost above it, which load moves far less. | S | Any |

## 8. Layering and portability

Found in a survey of project references and os.net-specific code on 2026-11-29, against OS-Plan.md §3.14 (D64): apps and their libraries must run unchanged on any .NET runtime. **X0** is Cross-Platform-Plan.md's stage of that name.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| L4 | `4-apps/common/Vulkan/SampleRun.cs`, `Presentation.cs`, the samples (`Cubes`, `Mandelbrot`, `Text3D`, `Textures`, `Triangle`) | The samples present only through `VK_KHR_display`, so off os.net they run off screen. Their stop request is os.net's, read only where `OsNet.System` is set, through a `NoInlining` method. | Present through Blazor Native's platform seam (`BlazorNative.Platform`, a package dependency of the samples), or a samples' equivalent, and stop through it; then they run in a window anywhere. Decide with L10. | S | Any |
| L5 | `4-apps/ui/apps/Desktop/DesktopRoot.razor:73` (`/disk/config/desktop.conf`), `4-apps/dev/Csc` (`/system`, `/disk/apps`) | Hard-coded os.net paths in code that is, or should be, portable. | Locations from the app's base directory, configuration or the environment, with os.net's paths as defaults supplied by its platform. `Desktop` is an os.net system app, so for it marking is enough; `Csc` decides by whether it is meant to run elsewhere. | S | Any |
| L10 | `4-apps/common/Vulkan/{Gpu,Presentation,GraphicsPipelines}.cs`, `Shaders.targets`, `spirv-cs.py` | Blazor Native took a copy of this glue at the split (2026-11-29; its `engine/BlazorNative.Vulkan/Glue/`, `engine/tools/`) so it depends on nothing of os.net, and the samples here keep the original. The two drift: a fix in one is not in the other (S48 names this `Presentation.cs`, but htmlview runs Blazor Native's). Blazor Native's register has the same item. | One copy: the samples take the glue from Blazor Native's packages (with L4's seam), or the copy there is cut down to what its renderer uses and each side owns its own. | S | Any |

## 9. Cross-platform UI

Moved with the UI engine to Blazor Native (2026-11-29), IDs kept: S42, S43, S50, S51 and W1–W22 are in its `docs/Tech-Debt.md` ([ui/README.md](ui/README.md)).

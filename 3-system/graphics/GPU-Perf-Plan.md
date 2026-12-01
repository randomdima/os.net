# GPU performance plan: front end and presentation

How the parts of the GPU stack that every backend shares can do less work per frame, show frames sooner and be measured. Those parts are the Vulkan front end (`3-system/graphics/OsNet.Vulkan/FrontEnd`, `Abi`), the backend interface (`Backend/IGpuBackend.cs`) and the presentation port (`3-system/common/OsNet.Abstractions/IPresentationPort.cs`).

The Venus encoder and the virtio-gpu driver are out of scope, except where a change to the interface reaches them. GPU-Plan.md §4.5a's rules apply throughout: no device-visible memory on the GC heap, nothing allocated per frame or per submission, and ordinary code rather than workarounds for the JIT.

**Status:** done (2026-11-30): F0–F4 built, F5 and F6 measured and not built, F7's free items built. Results in §9.

## 1. Problem

The steady-state CPU cost is already small, and this plan does not chase it. The app's thread spends about 0.1 ms per frame recording, submitting and presenting (`frame_app_thread_ms` 0.102 in `4-apps/graphics/tests/harness/gpu-baseline.json`), and allocates nothing. The costs that remain are in latency, in robustness, and in what cannot be measured. Each was read in the tree on 2026-11-30.

- **The presenter depends on the thread pool.**
  - Each swapchain's presenter is an async loop started with `Task.Run` (`FrontEnd/Presentation.cs`, `PresentLoop`), plus a `Pacer` thread of its own that sets an `AsyncSignal`.
  - Each frame's waits complete on the thread pool: the rendering fence (`IGpuFence.WaitAsync`), the pacing signal, and the port's `ShowAsync`. A frame therefore takes up to three hops through the pool.
  - GPU-Plan V5 saw the triangle block for good in `vkAcquireNextImageKHR`, with no pool worker left to run its presenter's continuation. Tech-Debt T13's timer fix closed that case, but the dependence remains: a busy pool delays or stalls every app's frames.
- **Continuous motion is either late or wasteful.**
  - FIFO with three images keeps two frames queued, so a frame is shown 33 ms after its present (`present_to_shown_ms` 32.99).
  - MAILBOX shows the newest frame about 2 ms after the refresh, but never paces the app. In UI-Engine-Plan.md §11's run, 36,042 frames were presented and 35,861 replaced, so 181 were shown. Every replaced frame was rendered by the host GPU for nothing.
  - Neither mode lets an app render just in time for the next refresh.
- **The GPU's time cannot be measured in the guest.**
  - The front end has no query pools (Tech-Debt S38), so Blazor Native's `Timestamps.cs` turns itself off on os.net.
  - Every baseline in §4.5a measures the CPU side or a round trip. How long the GPU spends on a frame, and so the effect of where an image lives (below), is unknown.
- **The refresh clock belongs to each swapchain.**
  - The presenter builds its own timeline from `IPresentationPort.RefreshMillihertz`. A new swapchain starts a new timeline (`_nextDue` begins at 0), so recreating a swapchain on resize moves the phase.
  - GPU-Plan G9's vertical-blank interrupts, and the refresh rate from EDID (S41), have no single place to go.
- **Presents carry no damage.**
  - The copy path copies every row of the frame, then transfers and flushes the whole screen (`Swapchain.Copy`; `copy_path_rows_ms` 0.24 plus a 4 MiB transfer).
  - On hardware, GPU-Plan G8's interim display is exactly this path, so every frame of a UI that changed one caret would cost a full-screen copy.
  - Blob scanout flushes the whole resource too (`show_ms` 1.88 under egl-headless, 0.8 in the GTK window).
  - The UI engine already knows what changed: it rewrites only changed partitions (UI-Engine-Plan.md §4.9).
- **Each present is a second submission.**
  - `vkQueuePresentKHR` resets the image's fence and submits an empty batch that waits on the present's semaphores (`Abi/VulkanAbi.Wsi.cs`, `SubmitPresent`). For Venus, that is one more virtio-gpu command and one more host `vkQueueSubmit` per frame.
  - In the usual frame, the present's semaphores were signalled by the submission just before it on the same queue, whose completion is already a point on that queue's timeline.
- **Swapchain images live where scanout needs them, not where rendering is fastest.**
  - Every swapchain image is linear, with memory of its own (`CreateImages`).
  - On the copy path that memory is host-cached system memory, so the GPU renders and blends across the bus into guest RAM.
  - The front end hard-codes linear tiling. A display engine (G9) may scan out tiled images, and the copy path needs no particular layout at all.
- **Smaller items.**
  - The swapchain's lock is warmed up by a thread spawned to contend it (`PrepareWaitEvent`), so that `System.Threading.Lock` makes its wait event before an allocation-free frame is counted. That is a workaround of the kind §4.5a rules out.
  - Every `vkCmd*` call asks the session whether it is lost, through an interface call (`Recording`).
  - `vkQueueSubmit` looks each command buffer up twice.
  - Waiting for any of several fences polls in 1 ms slices (S38).
  - `vkAllocateDescriptorSets` allocates three arrays per call.

Outside this plan's scope, and recorded for completeness: Venus sends a submission inline only up to 2016 bytes (`VenusConnection.Fence`). A longer recording is first sent on ring 0, and the app's thread waits a round trip. A recording past 48 KiB waits part-way through recording too. That belongs in the backend's Tech-Debt item, not here (§8).

## 2. Goal and success criteria

- **Just-in-time frames.** An app that waits for its previous frame to be shown before it renders the next one is shown within one refresh plus its render time plus the show: about 19 ms on the V5 host, against FIFO's 33 ms. It renders no frame that is never shown.
- **The presenter does not depend on the thread pool.** With every pool worker blocked, a swapchain keeps its pace.
- **The GPU's time per frame is measurable in the guest,** and the harness records it as a baseline beside the CPU-side ones, for the samples and the UI engine.
- **A present's cost on the copy path follows its damage,** and so does the flush on blob scanout wherever QEMU's display honours a partial flush (to be measured).
- **No regression.** Every metric in `gpu-baseline.json` stays within its bounds, 0 B are allocated per frame, the harness's captures stay bit-identical to the references, and `dotnet build -t:Check` and `dotnet build -t:VenusTest` pass.
- **Every interface change suits a native backend.** Anything added to `IGpuBackend` or `IPresentationPort` is something G6–G9 can implement directly (GPU-Plan §4.0), not a Venus shortcut.

## 3. Options considered

### 3.1 How the presenter runs

- **An async loop on the thread pool (today).** It needs no thread of its own, but each wait costs a hop, and the pool's health becomes the display's.
- **A dedicated thread per swapchain with blocking waits. Recommended.** It waits on the rendering fence (the timeline's blocking wait allocates nothing since T21), sleeps until the refresh is due, then waits for the show. It replaces both the loop and the `Pacer` thread, so the thread count does not grow, and it fits "blocking where it is simpler". The cost is a thread per live swapchain, which is one or two today.
- **One display thread for every swapchain on a screen.** This only pays once several surfaces share a screen (a compositor; UI-Plan's subject). Leave it until then; the port-owned clock (§3.3) keeps the door open.

### 3.2 Latency for continuous motion

- **A shallower FIFO by default** (acquire blocks while one frame is queued). It halves the latency without any change to apps, but it gives up CPU and GPU overlap for apps that rely on depth, and it bends what `minImageCount` promises. Not by default.
- **`VK_KHR_present_id` with `VK_KHR_present_wait` (or the `*2` revisions). Recommended.** The app says which frame it waits for, and the front end already knows when each frame was shown (`Swapchain.Shown`). This is standard, so Blazor Native's loop uses the same code on every platform that offers it.
- **`VK_EXT_present_mode_fifo_latest_ready`.** FIFO pacing in which a newer ready frame replaces older queued ones. It is cheap to add beside MAILBOX, since the replacement logic exists. It complements present wait, but on its own does not stop the app rendering ahead.
- **Leave it to MAILBOX.** That is today's state, with its waste (§1).

### 3.3 Where the refresh clock lives

- **In each swapchain (today).**
- **In the port. Recommended.** One timeline per screen, which swapchains read and wait on. On virtio-gpu it is a timer, at EDID's rate when there is one (S41). On G9 it is the vertical-blank interrupt. A recreated swapchain keeps the screen's phase.

### 3.4 Damage

- **`VK_KHR_incremental_present`. Recommended.** It is standard, its regions are relative to the previous present, and the port gets the rectangles with each show or present.
- **An os.net-specific damage call.** Rejected: apps and the UI engine stay portable (OS-Plan D64).

### 3.5 The present's submission

- **An empty batch per present (today).** Always correct, at a submission per frame.
- **Fold it into the queue's timeline. Recommended where it applies.**
  - When every semaphore a present waits on was signalled by a submission on the presenting queue, the image is ready once that submission's point on the queue's timeline retires.
  - The host semaphore must still be unsignalled. That wait can join the queue's next submission with no stage, so it costs the GPU nothing; anything else falls back to the empty batch.
  - This needs the backend's queues to expose submission points. Venus has them as ring fences, and a native backend as end-of-pipe fence writes. Timeline semaphores (S38) would rest on the same thing.
- **Track binary semaphores in the front end only.** Not possible for Venus: a wait on the same queue is an execution dependency that the host must see.

### 3.6 Where swapchain images live

- **Always linear, scanned out or copied (today).**
- **The port states what it can scan out; the swapchain renders where rendering is fastest and copies on present only when the two differ. Recommended, but only if F0's timestamps show a cost.**
  - Venus keeps rendering directly into linear host-visible memory, because QEMU's blob scanout needs linear.
  - The copy path would render into device-local, optimally tiled images and copy into host-cached memory at present. This is how Mesa's WSI handles a present on another GPU.
  - G9 would scan out whatever the display engine accepts.

## 4. Key design decisions and constraints

- **The front end owns the semantics; backends and ports gain only primitives.** The front end tracks state: semaphore payloads, present ids, damage, image states. A backend gains queue submission points, query pools, and a copy at present. A port gains a refresh timeline, damage, a blocking show and its scanout constraints. No Vulkan concept leaks into the port.
- **Vulkan's rules hold.** A refused call changes nothing (as `SubmissionBuilder.Undo` does today). Extensions are offered only when implemented whole. Valid usage beyond protecting the host stays the host driver's or the debug build's (GPU-Plan §4.0).
- **"Shown" has one meaning.** On virtio-gpu, "shown" is when the device acknowledged the scanout's flush. There is no photon-accurate time without a vertical blank. Present wait, the baselines and the latency targets all use that one definition, and the plan states it once rather than implying more.
- **Apps change only through standard Vulkan.** Using present wait and incremental present is Blazor Native's work, under its own instructions, in its glue (`engine/BlazorNative.Vulkan/Glue/Presentation.cs`). The samples' copy (`4-apps/common/Vulkan/Presentation.cs`, OS-Plan D65) follows where a sample shows the feature.
- **Each stage is gated on the V5 harness:** `dotnet build -t:VenusTest` with its baselines, and `dotnet build -t:Check`. A stage that adds a measurement adds it to `gpu-baseline.json` through `dotnet build -t:GpuBaseline`, as a reviewed change.

## 5. Stages

| | Stage | Shows | Gate |
|---|---|---|---|
| F0 | GPU timestamps | query pools with timestamps in the front end, the backend interface and Venus; GPU frame time for the samples and the UI engine as a baseline | V5 harness |
| F1 | Presenter thread | one blocking thread per swapchain in place of the loop and the pacer; a blocking show on the port; the swapchain keeps its pace with the pool saturated | F0 |
| F2 | Refresh clock in the port | the port's refresh timeline; EDID's rate where offered; a recreated swapchain keeps the phase | F1 |
| F3 | Present wait | `VK_KHR_present_id`, `VK_KHR_present_wait`, possibly `VK_EXT_present_mode_fifo_latest_ready`; a sample and the UI engine pacing on it; the latency target in §2 | F2 |
| F4 | Damage | `VK_KHR_incremental_present`; damage through the port; the copy path's cost following damage; the blob flush measured | F1 |
| F5 | Present without a submission | queue submission points in the backend interface; a present folded into its queue's timeline when the semaphores allow, with the empty batch as fallback | F1 |
| F6 | Image placement | the port's scanout constraints; optimal images with a copy at present where they differ, if F0 shows it pays | F0, F4 |
| F7 | Small items | the lock warm-up removed, the per-call checks trimmed, wait-any without polling, descriptor sets allocated from scratch, each where measured or free | any |

The order is measurement first (F0), so that every later stage reports GPU time as well as CPU time. Robustness comes next (F1), because F2–F5 all build on the presenter. Latency follows (F2, F3), since it is what users of the desktop see. F4 must land before G8. F5 and F6 are worth doing only once measured, and F7 is opportunistic.

**F0, GPU timestamps.**
- Timestamp query pools: create, reset (on the host and in a command buffer), write, read results, and the device's timestamp period. The front end checks query indices against their pool, as it checks copies against their buffers.
- Occlusion and pipeline-statistics queries are left out unless an app needs them (S38 narrows).
- The harness records the GPU time of the samples' frames and of a UI engine page, and judges them like the other GPU metrics.

**F1, presenter thread.**
- The swapchain's presenter becomes a thread that blocks on, in turn: a present being queued, the refresh being due, the image's rendering, and the show.
- The port gains a show that blocks, beside `ShowAsync`, allocation-free.
- Stopping and losing a swapchain keep their present behaviour: a stop wakes the thread, a lost device ends it, and an app's stop releases the screen before its context goes.
- `Pacer` and `AsyncSignal` go if nothing else uses them.
- F7's lock item may fall out of this stage, since only two threads then meet on the lock, at well-defined points.

**F2, refresh clock in the port.**
- The port publishes when its next refresh is due and lets a presenter wait for it.
- virtio-gpu implements it with a timer at the EDID rate when one is given (60 Hz otherwise); G9 implements it with vertical-blank interrupts.
- The swapchain stops keeping a timeline of its own.

**F3, present wait.**
- The front end records each present's id and completes waits when that present is shown, or when a newer present replaced it in MAILBOX: the spec's rule.
- A present that is never shown (the swapchain is retired or lost) releases its waiters with the result the spec gives.
- Blazor Native's loop and one sample use it; the baselines gain present-to-shown for a paced continuous app.

**F4, damage.**
- The front end accepts present regions and hands the port their union, clipped to the image.
- For MAILBOX, the union includes the regions of the presents a newer one replaced, since the port never saw them.
- The copy path copies and transfers only that union; blob scanout flushes only that union, and the stage records whether QEMU's displays (egl-headless, GTK) do less work for it.

**F5, present without a submission.**
- Queues report the point each submission reaches on their timeline.
- The front end remembers, for each pending semaphore, the queue and point that signal it.
- When a present's semaphores were all signalled on its own queue, the image waits for the latest of those points, and the host semaphores' unsignalling joins the queue's next submission. Anything else takes today's empty batch.

**F6, image placement.**
- The port says whether it scans out and under what constraints (tiling, alignment, memory).
- The swapchain renders into images that suit rendering, and adds a copy into scanout or copy memory to the present's work only when the two differ.
- Built only if F0 shows that rendering into linear or host-cached memory costs a measurable share of a frame.

**F7, small items.**
- The swapchain lock's warm-up goes. Either F1 removes the contention, or the allocation checks count from warm-up onwards; the runtime is not worked around.
- A lost device is checked at begin, end and submit rather than on every `vkCmd*` call.
- `vkQueueSubmit` keeps the command buffers it validated.
- Waiting for any of several fences registers one waiter on all of them, through the fence timeline layer.
- `vkAllocateDescriptorSets` uses scratch arrays like the other calls.
- Each item lands only with a measurement that shows it, or when it costs nothing.

## 6. Risks and failure modes

- **A presenter thread that blocks can block for good.** QEMU's GTK display stalls the whole control queue while a scanned-out window does not draw (S41). A blocking show must stay bounded by the driver's timeout and wake on stop, as the awaited one does today.
- **Folding presents into the timeline (F5) has edge cases:**
  - a semaphore destroyed, waited on by another queue, or signalled again before the queue's next submission;
  - a queue that never submits again, which leaves the host semaphore signalled;
  - `vkQueueWaitIdle` and `vkDeviceWaitIdle`, which must still cover the deferred wait.
  
  Each of these falls back to submitting the deferred wait at once.
- **Damage is only as good as the app's regions.** A wrong region shows stale pixels. The harness's on-screen captures must cover a partial present, and a debug switch should treat every present as full-screen, to tell a damage bug from a rendering one.
- **Present wait without a vertical blank is approximate.** Timer pacing has an interval standard deviation of 0.4–2.4 ms (S41), so a just-in-time app may sometimes miss a refresh. The targets in §2 are means with bounds, and they are judged on a quiet host only, as V5's are.
- **Copying at present (F6) costs GPU time and memory** for every frame, to save time in rendering. It pays only where rendering is fill-heavy; F0's numbers decide.
- **Interfaces designed before the native backend exists may not fit it.** Each addition stays minimal, and matches something amdgpu and RADV already do: sequence-number fences, timestamp writes, display-engine flips with damage.

## 7. Test intentions

- **On stock .NET (`VulkanFrontEndTests`, fake backend and port):**
  - query indices checked against their pools;
  - the presenter keeps pace while every pool worker is blocked;
  - a recreated swapchain keeps the port's phase;
  - present ids complete in order, on show or on replacement, and are released on retirement and loss;
  - damage is united across replaced presents and clipped;
  - a folded present waits for the right point, and every edge case in §6 falls back;
  - nothing allocated per frame on either thread.
- **In `dotnet build -t:VenusTest`:**
  - GPU frame time recorded and judged;
  - a paced continuous app meets §2's latency, with no frame rendered and not shown;
  - a sample presenting partial damage, captured off screen, from the swapchain and from the scanout, still identical to its reference;
  - the copy path's time following the damaged area;
  - presents without a host submission counted, from the driver's counters;
  - the thread-pool saturation case live, in the guest;
  - every existing baseline within bounds.
- **In Blazor Native's own tests:** its loop uses present wait where offered and falls back where not (its platforms other than os.net); timestamps are on in the os.net guest.

## 8. Open decisions

- **The stage letter and placement.** These are proposed as GPU-Plan's own follow-on (F0–F7), running before or beside G0. They could instead become stages of GPU-Plan itself.
- **Present wait or present wait 2.** Which revision to implement first follows Vortice.Vulkan's bindings and Blazor Native's other platforms.
- **Whether `VK_EXT_present_mode_fifo_latest_ready` is worth offering** beside present wait, or MAILBOX covers its users.
- **How a port reports a partial flush's benefit.** Whether blob scanout keeps full flushes where QEMU gains nothing from a partial one is decided by F4's measurement.
- **What "the latest point" means across batches** of one submission (F5), and whether a present after several submissions waits for their latest or only the one named by its semaphores.
- **F6's scope.** Whether to do it at all, and for which ports, is decided by F0's numbers.
- **Venus's inline submission limit** (§1, outside scope): a Tech-Debt item for the backend, to send long recordings from a DMA buffer without waiting. To be filed when this plan is adopted, or folded into S39's.

## 9. Results

**F0 result (done, 2026-11-30).** The GPU's time per frame is measured in the guest.

- **Front end.** Timestamp query pools: `vkCreateQueryPool`, `vkDestroyQueryPool`, `vkGetQueryPoolResults`, `vkCmdResetQueryPool` and `vkCmdWriteTimestamp` (`Abi/VulkanAbi.Queries.cs`).
  - Only timestamp pools are made; occlusion and pipeline-statistics pools are refused (S38).
  - Query ranges are checked against their pool, a reset is refused inside rendering, and a timestamp needs one stage bit and a queue family whose timestamps are valid.
  - Results are checked to fit the app's buffer (stride, width, availability) before the backend writes them. `VK_QUERY_RESULT_PARTIAL_BIT` is refused, as timestamps do not allow it.
- **Backend interface.** A device creates query pools and reads their results; a command buffer resets queries and writes timestamps.
- **Venus.** The five commands joined the encoder manifest, and their streams match venus-protocol's C encoder (`VenusEncoderTests.TimestampQueries`).
  - Results are read as Mesa's Venus driver reads them. The reply carries the whole array, so availability is asked for unless the app waits, and only available results are copied out. Unavailable results stay unwritten, as the specification says.
  - Reading results is one ring-0 round trip on the app's thread. The samples read the previous use of a frame slot right after waiting for its fence, outside every timed section, so `frame_app_thread_ms` did not move (0.098 ms against 0.102). The unpaced MAILBOX triangle now runs at about 9,000 frames a second, against 12,000–16,000 before, because of that round trip.
- **A lock's wait event, found on the way.** With a round trip per frame, the unpaced MAILBOX triangle once counted 64 B over its steady frames. `alloc-trace=WaitableObject` named it: the app's thread made the wait event of the driver's command-slot lock (`VirtioGpu.Begin`), contended with the completion thread and the presenter, which is Tech-Debt T21's pattern on another lock.
  - The free command slots are now bits taken and given back without a lock, so every command skips a lock and a `SemaphoreSlim`.
  - The control queue's lock and the submission lock, which apps' submissions, presenters' shows and the completion thread share, make their wait events when the driver starts (`OsNet.Drivers.Hardware.LockWaitEvents`; a stock test checks that the event exists afterwards).
- **Samples.** The presenter in `4-apps/common/Vulkan` writes timestamps at the top and bottom of each frame's commands. Each report line ends with the GPU's mean time (`…, gpu 0.989 ms`). `Timestamps.cs` is Blazor Native's glue, copied, with reading split from resetting.
- **GPU time per frame** (KVM, egl-headless, RX 9070 XT behind RADV, 1280×800, host GPU 7–8% busy):

  | Scene | GPU per frame |
  |---|---|
  | text3d (ray-marched compute, 2×2 samples) | 0.99 ms |
  | mandelbrot (compute) | 0.39–0.73 ms |
  | cubes (depth, instancing, blending) | 0.07 ms |
  | textures | 0.035 ms |
  | triangle | 0.03 ms |

  The baseline gained `gpu_frame_cubes_ms` and `gpu_frame_text3d_ms`.
- **UI engine (2026-12-01, with the Blazor Native package of its commit c114cce).** `run htmlview /disk/pages/08-states.html 1 --offscreen --frames 120` prints the engine's GPU time per frame: median 0.013 ms (p90 0.017, of which the clear 0.004) at 640×400, fills 0.010, borders 0.009, glyphs 0.006 ms drawn alone; the app thread 0.227 ms per frame, 0 B allocated. The baseline gained `gpu_frame_ui_ms`.

**F1 result (done, 2026-11-30).** A swapchain's presenter is a thread of its own that blocks; no frame waits for a thread-pool worker.

- **Front end.** The presenter loop that `Task.Run` started, its `Pacer` thread and the `AsyncSignal` both used are gone. One thread per swapchain waits on the swapchain's monitor for a present, waits there with a timeout until the refresh is due, takes the image, waits for its rendering fence in 100 ms slices (so a stop is seen), then shows it. A stop pulses the monitor; `Close` joins the thread. The thread count per swapchain is unchanged (the pacer's thread became the presenter).
- **Presentation port.** `IPresentationPort.ShowAsync` became `Show`, which returns once the device has taken the buffer, at most until the driver's timeout. The lease sends the show under its lock and waits outside it, so presents and mode changes never wait for the device's answer. The driver's `SetScanoutBlob` returns a `VirtioGpuShow` (the display timeline and the flush's fence) to wait on; nothing in the show path is asynchronous any more.
- **Measured** (`dotnet build -t:VenusTest`, same host and setup as F0): every baseline within bounds; FIFO interval 16.66 ms (sd 0.51), present to shown 32.98 ms, show 1.87 ms; a frame on an idle swapchain shown 2.1 ms after its present; MAILBOX's newest shown 1.75 ms after its present (1.84 ms before), 0 errors, 0 B per frame.
- **Tests.** `VulkanFrontEndTests` checks that every show comes from a thread outside the pool. Saturating the pool on purpose was not added to the guest suite: xunit and the host need the pool themselves, and the unit check pins the property that mattered.

**F2 result (done, 2026-11-30).** The refresh clock belongs to the display, and its rate is the EDID's.

- **Port and screen.** `IPresentationPort.NextRefresh(timestamp)` gives the display's first refresh at or after a time; `IScreen.RefreshMillihertz` gives its rate. The screen service keeps one grid of refreshes from its start, so every presenter on the screen, and a swapchain that replaced another, share its phase.
- **Rate.** The preferred mode's rate is read from the EDID (`Edid.TryRefreshMillihertz`: the first detailed timing's pixel clock over its total pixels per frame), else 60 Hz. Under egl-headless QEMU 11.1.3's EDID says 74.99 Hz. What its GTK window's EDID says (whether it follows the monitor) is not checked yet. `gpu` prints it (`edid: preferred 1280x800 at 74.99 Hz`), and `VK_KHR_display` reports it as the mode's refresh rate.
- **Presenter.** A show counts for the port's refresh nearest to it, and the next show may come at the refresh after that, a millisecond early at most. A show a little late for its refresh keeps the cadence rather than skipping one.
- **Measured** under egl-headless (75 Hz): FIFO interval 13.31 ms (sd 0.59), present to shown 26.39 ms (two frames queued, 32.99 ms at 60 Hz), MAILBOX interval 13.31 ms with its newest shown 1.77 ms after its present, a frame on an idle swapchain shown 2.2 ms after its present. The motion page's step no longer names 60 Hz figures. The baseline was recorded again from this run (21 metrics; the S39 allocation costs, MAILBOX's and the idle swapchain's are judged for the first time).

**F3 result (done, 2026-11-30).** An app can render each frame just in time: `VK_KHR_present_id` and `VK_KHR_present_wait`.

- **Front end.** Both extensions are offered, their features reported in `vkGetPhysicalDeviceFeatures2` and remembered when a device enables them; they are the front end's own and never reach the host. A present may carry an id per swapchain (`VkPresentIdKHR`), which must be above every id presented on that swapchain before. `vkWaitForPresentKHR` waits until a present with at least that id was shown; a newer present shown covers older ids, as MAILBOX replaces. A wait ends with the swapchain's or the port's state when the swapchain can present no more. "Shown" is when the device took the frame, as everywhere on virtio-gpu.
- **Not chosen yet:** `VK_EXT_present_mode_fifo_latest_ready` (§8). Present wait covers the apps measured here; MAILBOX covers the rest.
- **Samples.** `--paced`: before each frame the presenter waits until the frame before it was shown, then acquires, records and presents. The samples' device enables both extensions where offered (on a device without them, `--paced` is plain FIFO).
- **Measured** (`run triangle 3 --paced`, 75 Hz under egl-headless): present to shown 13.22 ms at the full 75 frames a second (interval 13.31 ms, sd 0.57), against 26.39 ms for plain FIFO with two frames queued and 1.78 ms for MAILBOX, which renders about 9,600 frames a second to show 75. The baseline gained `present_to_shown_paced_ms`.
- **The UI engine (2026-12-01).** Blazor Native's host draws each frame once the one before it is shown where the device offers present wait and the platform has no signal of its own (its Tech-Debt S64), so on os.net with the package of its commit c114cce. The motion page (`run htmlview /disk/pages/motion.html 4`, FIFO) shows 302 frames in 4 s, interval 13.33 ms (sd 0.51), present to shown 13.15 ms against FIFO's 26.39 ms; the app thread's frame 0.097 ms (median). This is the first platform that ran S64's pacing. The baseline gained `present_to_shown_ui_ms`.
- **Next on latency.** A paced frame is drawn right after the previous one is shown and then waits most of a refresh to be shown. Drawing it later, a few milliseconds before the refresh it is meant for, would bring present to shown down to about the draw plus the show (2–3 ms here); that needs the app to know when the next refresh is (`VK_GOOGLE_display_timing`'s or present timing's job), and is not started.

**F4 result (done, 2026-11-30).** Presents can say what changed, and the port copies and flushes only that; on the virtual track it saves nothing measurable yet.

- **Front end.** `VK_KHR_incremental_present` is offered (the front end's own). A present's regions become one rectangle bounding them, clipped to the image; a region without rectangles is the whole image. In MAILBOX a present that replaces a queued one takes on that one's rectangle too, since the display never saw it. The first frame a swapchain shows is whole, whatever the app said.
- **Port.** `IPresentationPort.Show` takes the changed rectangle. The screen lease flushes only that rectangle after `SET_SCANOUT_BLOB`, but the whole blob after its own surface was shown (copied presents) or when the rectangle is empty. The copy path copies only the rectangle's rows and columns into the lease's surface, which holds the frame shown before, and transfers and flushes only that.
- **Samples.** `--damage` presents the scene's changing rectangle where the device offers the extension; the triangle's is the square its turning corners stay in (54% of a 1280×800 screen, 92% of its rows).
- **Measured** (75 Hz, egl-headless): the screen read through VNC is still the triangle's, on both paths. Blob scanout: show 1.86 ms with the square against 1.86–1.88 ms whole; QEMU's display reads back or redraws the whole dma-buf whatever the flush covers. Copy path: copying rows 0.21–0.23 ms for 54% of the pixels against 0.19–0.25 ms for all of them, and the show 2.81–2.89 ms either way; columns aligned to 64-byte lines changed nothing. The copy costs per row rather than per byte (a row of either image is 5120 bytes, so each row touches new 4 KiB pages on both sides), and the square spans 92% of the rows. A change of a few rows, as a caret or a line of text, should gain as V1's text row did (16 rows transferred and flushed in 0.044 ms against 0.105 ms for the screen); no sample presents one yet. Presenting the UI engine's damage waits for a host where it pays (Blazor Native's Tech-Debt S66).
- **Baseline:** `show_damage_ms` and `copy_path_damage_rows_ms` were added from a quiet run.
- **For G8.** The interim copy on hardware will go through the same rectangle; whether its cost follows rows or bytes there is for G8 to measure.

**F5 result (measured, not built, 2026-11-30).** A present's own submission costs the app's thread 0.024–0.043 ms of its 0.086 ms per frame (the `present` column of the samples' reports), at 13.3 ms between frames: a quarter to a half of a cost that is itself under 1% of the frame. Folding presents into the queue's timeline would save that and one host submission per frame, at the price of the edge cases in §6 (a deferred unsignal across semaphore destruction, another queue's wait, an idle queue, the wait-idles). Not worth it on the virtual track; the native backend (G6–G8) designs its presents without an empty submission from the start, and this stage's design stays here for it.

**F6 result (measured, not built, 2026-11-30).** F0's timestamps put the raster scenes' GPU time per frame at 0.03 ms (triangle), 0.035 ms (textures) and 0.07 ms (cubes) at 1280×800, rendering straight into linear host-visible swapchain images; the compute scenes (text3d 1 ms, mandelbrot 0.4–0.7 ms) spend theirs writing a storage buffer, which image tiling does not touch. Nothing measured here would gain from optimally tiled images and a copy at present. Revisit with the UI engine's GPU time (its next package) or on hardware, where the copy path renders into host-cached memory across the bus (G8).

**F7 result (done, 2026-11-30).** The free items:

- `vkQueueSubmit` keeps the command buffers it validated in the queue's scratch and marks one-time ones spent from there, instead of looking each up a second time.
- `vkCmd*` calls no longer ask the session whether the device is lost (an interface call per command). Recording into a lost device fails in the backend, inside each call's existing `try`, which fails the recording; `vkEndCommandBuffer` and submission still report the loss.
- The swapchain's lock warm-up stays, now as the shared `LockWaitEvents` (F0): the app and the presenter still take that lock at a high rate, so F1 did not remove the contention.
- Not done, each with its reason: waiting for any of several fences still polls in 1 ms slices (no app waits for any; Tech-Debt S38); `vkAllocateDescriptorSets` still allocates its arrays (it allocates the sets' objects anyway, and no app allocates sets per frame).


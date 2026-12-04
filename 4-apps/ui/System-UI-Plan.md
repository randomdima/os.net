# os.net — System UI plan (UI-Plan U5)

UI-Plan.md's U5: os.net boots into a graphical interface that starts and stops apps, shows what runs, hosts a terminal and shows system status, with the text console kept for recovery. This plan follows U4 (Components-Plan.md, closed): apps already build HTML UIs in C#, directly or as Razor components, and run full screen on `UiHost`.

**The desktop moved on (2026-12-04):** [Desktop-Plan.md](Desktop-Plan.md) replaces this plan's page (U5.2–U5.5: launcher, running apps, terminal, status and inline settings) and Panels-Plan's U5.10–U5.12 with a tabbed desktop of app views, local and remote. This plan's host contracts (U5.1) and screen hand-off (U5.3) stay; its results below are the record of the first desktop.

## 1. Problem: what exists, and what U5 lacks

Verified against the code on 2026-11-29 (line numbers drift).

- **Apps:**
  - **`IAppManager`** (`3-system/common/OsNet.Abstractions/IAppManager.cs`) lists installed apps, starts, runs and finds them, and returns `IRunningApp` (id, name, command line, state, start time, open descriptors, `Completion`, `StopAsync`).
  - **No lifecycle events.** A UI would have to poll `Running`.
- **App output is not the app's:** every app's fds 0–2 are one global console descriptor (`3-system/host/OsNet.Platform/Descriptors.cs`). What an app prints goes to the serial log and the text screen, mixed with everyone else's. A UI cannot show one app's output or feed it input.
- **The shell is bound to the console:**
  - `ShellSession` (`3-system/host/OsNet.Host/shell/ShellSession.cs`) uses `System.Console`;
  - `Terminal.ReadLine` reads the nucleus's console input directly;
  - commands are one hard-coded switch.

  A second shell, in a UI terminal, cannot be opened.
- **Screen and input:**
  - One screen lease at a time (`ScreenService`). The console is shown again when the lease ends, and `Revoke()` exists but nothing calls it.
  - While the screen is lent, input goes to the newest open queue, not to the lease holder; Input-Plan.md left that tie to U5.
  - A UI app that loses its device twice returns; the console shows again, and the text shell runs underneath all along.
- **Status is host-internal.** CPU times, GC statistics, physical memory and the network stack's state exist inside the host and nucleus but are not given to apps. Apps get `IAppEnvironment`, `IAppManager`, `IServiceExports`, configuration, logging, `IScreen` and `IInput`.
- **Boot:**
  - The host starts what `Apps:Start` lists (from the kernel command line).
  - A dead host leaves the nucleus's recovery shell.
  - There are no app manifests, names or icons: the catalogue is the ramdisk's `/apps` and `/disk/apps/*.dll`.
- **Fixed before this plan (U5.0, below):** an app run twice in one boot was served the first run's types by reflection (Tech-Debt S33, C34), so a launcher relaunching apps crashed the system. Razor apps also stayed loaded after they ended.

## 2. Goal and success criteria

- **Boots into the system UI** when a Vulkan device works: one full-screen document showing a launcher, running apps, a terminal and system status. Without Vulkan, or with `recovery`, the text console is the interface, as now.
- **Starts and stops apps:**
  - a click or Enter on an installed app starts it;
  - the running list follows starts and ends as they happen, with each app's state and exit;
  - Stop ends an app.
- **Hands the screen over and back:** an app that takes the screen (a Vulkan sample, `settings`) gets it and the input, and the system UI returns when it ends, as it was.
- **A terminal** in the UI runs a shell session of its own, with the text console's commands. One app's output can be shown on its own.
- **Status:** uptime, CPU use, memory (physical and GC heap), and the network's address and state, updated about once a second at paint-only cost.
- **Recovery:** a key chord returns the screen and keyboard to the text console from any app, the system UI included. A system UI that fails leaves the console, not a black screen.
- **Costs within the U3 and U4 budgets:**
  - no work when nothing changes, apart from status ticks;
  - status ticks are paint-only frames within the adopted hover budget (≤ 2 ms);
  - a terminal line, which is a layout change, within ≤ 8 ms;
  - boot to the first frame of the system UI measured and stated.

**Not goals:**
- a window system or compositor (one document, one lease);
- apps drawing into the system UI's document. That comes in the last stage, and only as a decision (§8);
- isolated apps' UIs;
- a file manager, editor or browser (U6).

## 3. Options and recommendations

### 3.1 Where the system UI runs

- **A. As an app** started at boot (`Apps:Start`), on `UiHost` and the app-facing services. It is restartable, unloadable and measured like any app, and a crash in it is an app crash.
- **B. Inside the host** as a hosted service. It has direct access to status and the app manager, but `UiHost`, `UiInput` and the stop token assume an app (`App.Services`, `App.Current`), Vulkan ownership is per app, and a UI fault would take the host down.
- **Recommendation: A.** UI-Plan.md §5 says so, and what it needs from the host becomes app-facing contracts that other apps can use too. The host keeps the lease and input policy.

### 3.2 Authoring

- The user's U4 decision: Razor layered on the direct API. **Recommendation:** the system UI is Razor components, with direct-API code where a control needs it (the terminal's grid). It is the first real-sized Razor app, and its costs are measured against U4's.

### 3.3 Host contracts for the UI

- **App lifecycle:** events on `IAppManager` (started, state changed, ended with exit code), raised off the app's thread; the UI marshals them through its dispatcher.
- **App output:** each app started with an output sink gets its own stdout and stderr descriptors (and optionally stdin). The host keeps a bounded ring of recent output per app, readable while it runs and briefly after. Apps started from the console keep the console.
- **Shell sessions:** `ShellSession` reads and writes through a reader and writer, not `System.Console`. The host offers a service to open a session over a pair of streams, and the text console's session uses the same code. Commands stay as they are; their registry is a cleanup, not a U5 requirement.
- **Status:** a read-only `ISystemStatus` contract giving a snapshot (uptime, CPU busy share, memory, GC heap, network). It is sampled by the caller, so the host keeps no per-subscriber state.
- **Screen hand-off:** the lease holder can yield the screen to an app it starts and take it back when that app ends. Input follows the lease holder (Input-Plan's open point), so a background UI gets no keys. Who may yield to whom is the system UI's policy, enforced by the host: only the holder can yield.
- **Return to console:** a host-level chord revokes any lease (`ScreenService.Revoke`) and gives the keyboard back to the console. It works even if the holder hangs.

### 3.4 The terminal control

- **A. DOM lines:** one element per line in an `overflow: auto` box, appended as output arrives, with a bounded scrollback. It uses the engine as it is, including selection and scrolling. But a line is a layout change, and layout is from scratch (Tech-Debt S51), so its cost grows with the page.
- **B. A grid control** painted directly: a character grid drawn into the display list as glyph runs, with no DOM per cell. It is fast and fixed-cost, but it is a new kind of element (a custom-painted replaced box) and its own selection.
- **Recommendation: A first, measured.** Output is coalesced to one update per frame, and the scrollback is capped (a few hundred lines). If a burst misses the 8 ms layout budget on the full page, then either S51 (the box tree kept, per dirty subtree) or B comes next, decided from the numbers.

### 3.5 Boot default

- **Recommendation:** the system UI starts at boot by default when the image has a Vulkan device (Venus now). The kernel command line can turn it off (`Apps:Start` empty, or an explicit flag), and `recovery` stays as it is. The suites' text-console steps keep running against the console underneath, or opt out by flag.

## 4. Key design decisions and constraints

- **One document, one lease, one input owner at a time.** The system UI is just the default holder.
- **The text shell keeps running** under the UI, as now: recovery needs nothing to start.
- **App-facing contracts are additive** in `OsNet.Abstractions`, available to any app. Trust is P9's: trusted apps get them, isolated apps get what their universe allows.
- **No polling loops.** Lifecycle comes by events. Status is sampled on a timer only while the status view is visible. Output arrives through the sink and is coalesced per frame.
- **The system UI holds no host state:** restarting it, or a different system UI app, loses nothing but its view.
- **Costs:** U3's and U4's budgets as stated in §2, and allocation per frame zero when idle (S49's proxy cost is the known exception).

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| U5.0 | Done: reruns served their own types by reflection (S33, C34); Razor apps unload; `unload-check` diagnostics | `dotnet build -t:Kernel`; repeated runs of `bcl` and the Razor samples in one boot, all unloaded |
| U5.1 | Host contracts: lifecycle events, per-app output sinks and rings, shell sessions over streams, `ISystemStatus` | host and kernel tests on stock .NET and in the guest; the text console unchanged |
| U5.2 | The system UI app: launcher (installed apps), running apps with Stop, live from events; boots by default with Venus | Venus step: boot shows the UI (VNC), an app started and stopped by keys and clicks, the list following |
| U5.3 | Screen hand-off and input to the lease holder; the return-to-console chord; console on the UI's failure | Venus step: a Vulkan sample started from the UI takes the screen and gives it back; the chord shows the console from the UI and from an app |
| U5.4 | The terminal: a shell session in the UI, typed into and scrolled; an app's output view | Venus step: commands typed into the UI's terminal, their output read back; costs of a burst measured |
| U5.5 | Status and settings: live status at ~1 Hz; a settings page (keyboard layout, theme) applied through the host | paint-only status frames measured; a setting changed and shown to take effect |
| U5.6 | Measurements and result: boot to first UI frame, start-to-screen latency, idle cost, allocation, terminal bursts | budgets met or revised with the user; U5's result section |
| U5.7 | Decision with the user: apps contributing UI to the system document (§8), planned separately if taken | the decision recorded |
| U5.8–U5.9 | App panels' engine half, as Panels-Plan.md planned it: a DOM mutation feed and scoped sheets, the mirror and applier; done in Blazor Native as its Mirror-Plan N1–N6 | Panels-Plan.md §5 |
| U5.10–U5.12 | Superseded by [Desktop-Plan.md](Desktop-Plan.md) (2026-12-04): a tabbed desktop of app views, local and remote, replacing this plan's page (U5.2–U5.5) and the panels' desktop half; U5 closes after its last stage, DT9 | Desktop-Plan.md §5 |

## 6. Risks and failure modes

- **Layout from scratch (S51)** makes the terminal's and lists' changes cost the whole page. Mitigation: coalescing, capped scrollback, measuring in U5.4. S51 or a grid control if numbers ask.
- **Hand-off races:** an app that starts and ends quickly, ends before it takes the screen, or never takes it. Mitigation: the hand-off is a host state machine (yielded, taken, returned), with timeouts back to the holder, tested with each order.
- **Input during hand-off** reaching the wrong owner (a key pressed in the UI, released in the app). Mitigation: Input-Plan's press/release pairing, extended to the owner change.
- **A hung system UI** holding the screen. Mitigation: the chord revokes from the host, not the app.
- **Per-app output** changing what the suites read from the serial log. Mitigation: the console path is the default; sinks only for apps started by the UI, and their output still reaches the log.
- **First-run costs:** the system UI is the first big Razor app and starts at every boot. The code cache's units (U4.3: 38–40 ms first render with a unit, 81.5 ms without) matter at boot. Mitigation: measure boot to first frame in U5.2, and decide on ahead-of-time units (Components-Plan §8) from it.
- **Retained contexts:** apps whose types a shared cache holds stay loaded. Relaunching from the UI makes that visible as memory growth. System.Text.Json's cache, the one found (Tech-Debt R41), is cleared when an app unloads since 2026-11-30; others are measured in U5.6.

## 7. Test intentions

- **On stock .NET:**
  - shell sessions over streams run the same commands as the console's;
  - output rings bound their size and keep order;
  - lifecycle events arrive once each, in order, for crashes and stops too;
  - the UI's components render the lists from a fake app manager.
- **In the guest (Venus suite):**
  - boot into the UI (VNC);
  - start and stop by QMP input;
  - the running list following;
  - a sample taking the screen and returning it;
  - the chord;
  - terminal commands;
  - status changing;
  - the text-console steps unchanged.
- **Measured:**
  - boot to first UI frame;
  - launch to the app's first frame;
  - status tick frame cost;
  - terminal burst cost;
  - idle CPU and allocation;
  - memory after N relaunches.

## 8. Open decisions

- **The system UI's name and assembly:** `desktop` (`4-apps/ui/apps/Desktop`). **Boot default** (user, 2026-11-29): opt-in for now, with `Apps.Start=desktop`; revisit after U5.6's boot-to-first-frame numbers.
- **The return-to-console chord:** Ctrl+Alt+Backspace (U5.3). Taken from the system UI itself, the console stays (user, 2026-11-29), and `start desktop` brings the UI back.
- **Output sinks:** stdin for apps started from the UI or output only; ring size; how long an ended app's output is kept.
- **Settings persistence:** where settings changed in the UI are stored (a file on `/disk`, read as configuration at boot).
- **The terminal control** (DOM lines or grid), decided from U5.4's numbers (§3.4).
- **Apps contributing UI to the system document** (UI-Plan §8). **Decided** (user, 2026-11-29): panels through exports, trusted apps first, planned on their own in Panels-Plan.md. The desktop exports a panel host; an app registers a source; the desktop owns the elements and the app the logic; what crosses is DOM edits and events as data; a stopped app's panel is removed.

## 9. Results

**U5.0 result (done, 2026-11-29, e877525).** Before the UI, apps could not be relaunched safely. Reflection unified a named type by metadata reader and handle alone, so an app run again in one boot was served the earlier run's types. With them it allocated objects of freed MethodTables (the GC's page faults, Tech-Debt C34), called freed code, and failed reflection checks (S33). `AppTypeLoader` now redirects the unification key's `Equals` to compare the type handle too. Razor apps also stayed loaded until `RazorHost` disposed its renderer. `unload-check` is a boot flag for diagnosing what keeps or outlives a context.

**U5.1 result (done, 2026-11-29).** The host contracts the system UI needs, each tested by a host self-test in `dotnet build -t:Kernel`:

- **App changes** (`host.app_changes_announced`):
  - `IAppManager.Version` counts starts, state changes, ends and unloads;
  - `WaitForChangeAsync(version, token)` completes when it moves on.

  The host keeps no app delegate past the wait.
- **Captured output** (`host.app_output_captured`). `Start(commandLine, new AppStartOptions { CaptureOutput = true })` gives an app descriptors 0–2 of its own:
  - stdin is empty;
  - stdout and stderr go into a ring of the newest characters, `IRunningApp.Output` (`Written`, `Oldest`, `Read`, `WaitForOutputAsync`);
  - they also go to the serial log, and to a forwarding writer if one is given.

  `DescriptorTable` resolves descriptors 0–2 per calling app, so the shared `Console.Out` finds them at each write.
- **Shell sessions over streams** (`host.shell_session_streams`). `IShell.RunSessionAsync(reader, writer, token)` runs the console's commands on a host thread. The apps it runs print into its writer. The console's session is the same code over `Console.In` and `Console.Out`, and `dotnet build -t:SystemTest` passes unchanged.
- **System status** (`host.system_status`). `ISystemStatus.Sample()` gives:
  - uptime, processors, busy time and context switches;
  - physical memory managed and free (a new `OsNetHost_Memory` export);
  - the managed heap's size and collections;
  - the network's address.

  For example: "up 5397 ms, 4 CPUs, busy 1552 ms, 141 of 511 MiB free, heap 21 MiB, 11 collections, network 10.0.2.15".
- **Not yet:** an app's stdin from the UI (output only, as §8 left open); a command registry (the shell's commands stay one switch).

**U5.2 result (done, 2026-11-29).** The system UI app, `desktop` (`4-apps/ui/apps/Desktop`), in Razor:

- **One page:**
  - a launcher of the installed apps (`IAppManager.List()`) with a filter field (Enter starts the first match);
  - the running apps, newest first, with id, name, state or exit code, and Stop; the last eight ended ones stay listed;
  - the selected app's captured output, which follows it as it is written.
- **Live, without polling:**
  - the list follows `WaitForChangeAsync`;
  - the output view follows `WaitForOutputAsync`;
  - their continuations run on the UI thread through the dispatcher's synchronization context.

  The UI loop wakes at least every 250 ms, so a change is shown within that. A wake on queued work is left for when latency asks for it.
- **Apps the desktop starts have their output captured;** it does not reach the console.
- **`RazorHost.Run`** takes the services the components inject (`configureServices`).
- **Venus suite:** `run desktop 9` driven by keys:
  - Tab, "hello", Enter: hello starts, and ends with 0;
  - the filter emptied, "greets", Enter: greetserver starts;
  - Tab twice and Enter: its Stop stops it.

  On stock .NET, `DesktopTests` drives the same page over a fake app manager.
- **Numbers from that run** (cold, no code-cache unit for `desktop` yet):
  - first render 145 ms and 9.9 MB;
  - first frame 20.5 ms;
  - frame on the app thread median 0.78 ms, p90 14.1 ms (a list change is a full layout, Tech-Debt S51);
  - input to presented median 14.5 ms.

  U5.6 measures properly.
- **Not yet:** booting into it. Until the screen hand-off (U5.3), a UI holding the lease would keep every other screen app out, so it starts on request.

**U5.3 result (done, 2026-11-29).** The screen is handed over and back, input follows it, and a chord returns.

- **Hand-off** (`ScreenService`):
  - The system UI's lease (the app `SystemUi:App` names, `desktop` by default) yields: another app that asks for the screen gets it, and the system UI's lease is suspended.
  - While suspended, the system UI's presents are kept and not scanned out.
  - When that app's lease ends, the system UI's newest buffer is shown again. The scanout first takes back the system UI's own 2D resource, since it accepts a blob only from the resource lent to it.
  - Other leases stay exclusive.
  - The serial log records each change: "screen: handed from desktop (4) to triangle (7)", "screen: back to desktop (4)".
- **Input follows the screen** (`InputService`). Queues remember the app that opened them. While the screen is lent, events go to the newest queue of the app holding it, or to none if it opened none, so a suspended system UI gets no keys. Without a known owner, the newest queue takes them, as in U2.
- **Ctrl+Alt+Backspace** is the host's own and reaches no queue. It acts once per press, repeats and release included. It ends the shown lease:
  - from an app the system UI handed the screen to, the system UI comes back;
  - from the system UI, or any app with nothing under it, the console comes back.

  An app sent back this way does not get the screen again in that run, because its presenter would take it straight back. The system UI ends, and the text shell is there.
- **The desktop** starts a typed command line (`triangle 3`) when its first word names an app.
- **Tests:**
  - HostTests: routing to the screen owner, and the chord once per press (170 tests pass);
  - the Venus step `run desktop 30`: after the U5.2 actions, `triangle 3` takes the screen and gives it back (VNC reads the desktop's header again), then the chord ends the desktop's lease and VNC reads the console.
  - The full Venus suite passes (63 steps).
- **Booting into the desktop** works with `Apps.Start=desktop` on the kernel command line. It is not the default yet: the suites' console steps read the console through VNC, and the default is §8's open decision.

**U5.4 result (done, 2026-11-29).** The desktop's terminal (`TerminalPanel`):

- **A shell session of its own** over `IShell`: a line reader that the session's host thread blocks on, and a writer that collects text from any thread (the session's, and the apps it runs) and shows it at the UI thread's next turn, all at once. A session that ends is followed by another, as on the console.
- **Shown as DOM lines** (§3.4's option A). Each output line is an element, the newest 22 are shown, and 500 are kept. The prompt stays as the partial last line, and a submitted command is echoed after it. The command field has tabindex 2 (the filter 1), so two Tabs reach it.
- **Venus suite.** The desktop step types `run hello` into the terminal. Hello's output ("Hello from IL on os.net!", "42") and the shell's "hello exited with 0" appear in it, read from the desktop's echo of its first 40 lines to the serial log. The echo writes the prompt as `[prompt]`, because the harness stops reading at the console's own prompt. Five `help` commands then write bursts of about 30 lines.
- **Costs, guest, that run:**
  - frames on the app thread: median 1.44 ms, p90 13.7 ms over 70;
  - input to presented: median 5.1 ms, max 70.9 ms;
  - 500 KB allocated per frame.

  The p90 frames are layout changes: terminal bursts, and list changes after starts and stops. They are over the 8 ms layout budget, because layout is from scratch (Tech-Debt S51). §3.4 hands that choice to U5.6: keep the box tree (S51), or a painted grid.
- **Found on the way:**
  - echoing every terminal line to the serial port on the UI thread made a 30-line burst take seconds under QEMU; the echo now stops after 40 lines and gives counts;
  - `UiHost.Show` now reports its frames and timings however its loop ends (a lost screen too).
- **Not yet:** scrolling back through the terminal (it shows the tail); an app's stdin from the terminal (§8).

**U5.5 result (done, 2026-11-29).** Status and settings in the desktop:

- **Status** (`StatusLine`, in the header). It shows uptime, CPU use (the busy share of all processors since the previous sample), memory used of total, the managed heap, and the network address. It comes from `ISystemStatus.Sample()` once a second, on a delay whose continuation runs on the UI thread. The desktop prints the first two samples for the guest test.
- **Settings** (a panel under the terminal, last in Tab order):
  - a light theme;
  - the keyboard layouts the system has, chosen through a new `IInput.Layout`/`Layouts`/`SetLayout` on the host's input contract, for every app and the console;
  - the display scale (auto, 100, 125, 150, 175, 200 %; the system's `IDisplaySettings`, 200 % with nothing set, GPU-Device-Plan.md §10, "R12's follow-up"), applied live to every UI, this page too; the app list and the output take what the viewport leaves, so the panel stays on screen at 1280 × 720 CSS px.
- **Persistence:**
  - the desktop writes `/disk/config/desktop.conf` (`theme=`, `layout=`, `scale=`) on each change, and applies it when it starts;
  - the host's configuration is built before `/disk` is mounted, so the desktop keeps its settings itself (§8's question, answered this way for now).
- **Venus suite:** the desktop step sets the light theme with Space, then the `de` and `us` layouts with Enter, each saved, and tabs past the six scale buttons (the tiers boot at `display.scale=100`). After the sample, VNC reads the light theme's header. Five seconds of status ticks alone follow.
- **That run, guest:**
  - frames on the app thread: median 1.83 ms, p90 9.9 ms over 84;
  - input to presented: median 4.9 ms;
  - about 590 KB allocated per frame (layout from scratch, S51).

  A status tick changes text, which is a layout change in this engine, not a paint-only one: U5.6 measures it against the budgets.
- **Found on the way:** the desktop listed itself among the running apps, with a Stop. It no longer lists its own app (`IAppEnvironment`).

**U5.6 result (done, 2026-11-29).** Measured in the Venus guest under KVM, booted into `desktop --measure` (`Apps.Start=desktop+40+--measure`). The same disk was booted twice: cold, then warm with the desktop's code-cache unit written by the first boot.

- **Tools added:**
  - `UiPage.Presented`, each frame's stage times;
  - `desktop --measure`, which names each frame's cause (status tick, terminal output, app-list change, input), runs a script of its own (five `help` bursts, `triangle 2` taking the screen and giving it back, `hello`, then status ticks alone), and prints medians and maxima;
  - times since boot on the first frame, the desktop's starts and the screen's hand-offs;
  - shell commands `status` and `sleep S`.
- **Results:**

  | | Cold | Warm |
  |---|---|---|
  | Shell ready | 726 ms after boot | 583 ms |
  | Desktop's first frame | 1,399 ms after boot (first render 160 ms, 10.5 MB; first frame 53 ms) | 804 ms (first render 53 ms, 6.4 MB; first frame 4.1 ms) |
  | Start of `triangle` to the screen handed over | 33 ms | 43 ms |
  | Status tick frames (32–33) | median 2.03 ms (layout 1.41), max 3.82 ms | median 1.99 ms (layout 1.30), max 5.33 ms |
  | Terminal frames (5 bursts of ~30 lines, coalesced into 6 frames) | median 1.93 ms, max 5.38 ms | median 3.05 ms, max 4.76 ms |
  | App-list frames (3–4) | median 2.86 ms, max 15.16 ms | median 2.88 ms, max 22.28 ms |
  | CPU while idle (status ticks only) | 0–1% | 0–1% |
  | Memory used before and after six relaunches of `razortasks` | 321 → 321 MiB | 316 → 316 MiB |

- **Against §2:**
  - **No work when nothing changes:** met. A status tick a second is the only work, at 0–1% CPU.
  - **Status ticks within ≤ 2 ms:** met at the median. A tick is a text change, so it is a layout change in this engine and not paint-only. On this page (a few hundred elements) the whole layout takes about 1.3 ms, so the frame is about 2 ms; the worst tick was 5.3 ms.
  - **A terminal line, a layout change, within ≤ 8 ms:** met, at most 5.4 ms per burst.
  - **App-list changes:** met at the median. One frame per run, the first list change after the sample's start or return, took 15–22 ms. It was not traced further.
  - **Boot to first frame:** stated: 0.8 s warm, 1.4 s cold.
  - **Relaunches:** do not grow memory, Razor apps included (they unload since U5.0).
- **On §3.4's choice:** the terminal's DOM lines meet the budget on this page. Neither S51's kept box tree nor a grid control is needed now. The 13.7 ms p90 seen in U5.4's keyboard-driven run came from input frames during first use. The measured run's input frame was 15 ms cold and 2 ms warm.

**U5.7 result (done, 2026-11-29).** The user chose how apps contribute UI to the system document: panels through exports, from trusted apps first. The other two options were to close U5 without contributions, or to give each app a document of its own composited by the desktop, closer to a window system.

Panels-Plan.md plans them as stages U5.8–U5.12, and U5 closes after them. The recommended mechanism: the app renders its panel into a private document, and a mirror streams that document's changes as plain data to the desktop, which owns and shows the elements. Events go back as data and are dispatched on the app's own elements, so Razor handlers and `@bind` work unchanged. Nothing of the app's types reaches the desktop, so panel apps unload, and the same data could later cross P9's copying proxies to isolated apps.

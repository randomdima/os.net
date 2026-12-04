# os.net — Desktop plan: a tabbed desktop of app views, local and remote (UI-Plan U5, after U5.7)

The system UI becomes a browser-shaped desktop: a strip of tabs, each showing an app's view or the home screen, and a sticky sidebar of system widgets, all one HTML document drawn by Blazor Native. The desktop is a stock Blazor app, and its apps are stock Blazor apps on the same site (`/apps/{name}/`), each shown in a tab through Blazor Native's nested documents and mirror, used as published. The desktop runs in one of three modes, chosen by configuration: local only, local with a remote mirror (a browser shows and drives the same live desktop), or local with a remote web desktop (a browser runs its own copy of the desktop and the apps, talking to the machine over HTTP).

This plan replaces the desktop's page (System-UI-Plan U5.2–U5.5) and the desktop's half of the app panels (Panels-Plan U5.10–U5.12): a panel becomes a tab's view, shown full size. The engine's half of the panels (U5.8–U5.9) is done in Blazor Native as its Mirror-Plan N1–N6 (§1). U5 closes after this plan's last stage.

Asked for by the user on 2026-12-03; the remote modes added on 2026-12-04, after Blazor Native's web mirror (its `common/Web-Mirror-Plan.md`, WM1–WM5). The engine is used as it is (user, 2026-12-04): what the desktop needs is Blazor Native's `common/Embedding-Requirements.md`, approved and met; what the review of 2026-12-04 found are Blazor Native's own bugs, raised there (§5.1).

## 1. Problem: what exists, and what is missing

Verified against both repositories on 2026-12-04 (line numbers drift).

### 1.1 os.net

- **The desktop is one page** (`4-apps/ui/apps/Desktop`, the app `desktop`):
  - `DesktopRoot.razor`: the installed apps with a filter, the running apps with Stop, the selected app's captured output, and an inline settings panel (theme, keyboard layout, display scale) that writes `/disk/config/desktop.conf` itself;
  - `TerminalPanel.razor`: a shell session over `IShell.RunSessionAsync`, shown as DOM lines;
  - `StatusLine.razor`: `ISystemStatus.Sample()` once a second, in the header;
  - `Measure.cs`: the `--measure` script and frame causes (U5.6);
  - the page's style sheet is a string in `Program.cs`.

  It is tested by `4-apps/ui/tests/unit/DesktopTests.cs` and driven by keys in the Venus suite (`common/tests/system/Steps.cs`, `Interaction.cs`, `Vnc.cs`). No image definition boots into it: it starts with `Apps.Start=desktop`.
- **An app with a UI takes the whole screen.** Each UI app runs its own `UiHost` on its own screen lease, and the desktop hands the screen over and back (U5.3).
- **Apps** are started by `IAppManager.Start` in a load context and scope of their own (D14), share objects of shared types and reach each other's services through revocable proxies (D34). Each app loads its own copy of Blazor Native's assemblies.
- **What the host tells apps about the machine** is `ISystemStatus` (uptime, processors, busy time, memory, heap, collections, network address, image build), `IAppManager` (installed and running apps, their state, start time, open descriptors, captured output) and `ILogHistory`. Missing:
  - per-app CPU time and memory: the scheduler and the one GC heap are not attributed to apps;
  - hardware and software facts (CPU model, PCI devices and their drivers, GPU, display identity, runtime version): they exist only as shell commands (`cpu`, `devices`, `gpu`, `display`, `net`);
  - app metadata: there are no manifests, titles or icons (System-UI-Plan §1); the catalogue is a list of names.
- **Settings are scattered:** the display scale is the host's (`IDisplaySettings`, D73), the keyboard layout the input service's (`IInput.SetLayout`), the theme only the desktop's, and persistence is the desktop's own file. The display mode is read-only (`IScreen.Mode`, `IScreen.Display`).
- **The network side:** apps have TCP sockets, `HttpClient` and `System.Net.WebSockets`; Kestrel runs as a disk app. The admin service (`4-apps/web/Admin`, Kestrel on port 8081, Remote-Diagnostics-Plan) serves the machine's state as JSON, the log, a WebSocket shell, files and reloads for the development machine's tools (`osnet-remote`), and a page for people (A2), with no authentication. Remote-Diagnostics-Plan chose Kestrel as the system's HTTP stack.

### 1.2 Blazor Native (pinned here as `0.1.0-dev`, before any of the below; re-packed with all of it and adopted in DT1)

- **Nested documents and the mirror are done** (Mirror-Plan N1–N6 and its "After N6" results):
  - `iframe` shows a nested document with its own sheets, viewport, root scrolling and canvas, composed into the host's frame. A frame is a layout boundary, and a frame not painted (`display: none`, detached) costs nothing per frame while edits to it are still applied (ER7, ER8);
  - input, hover, the wheel, focus, Tab order and pointer capture cross frames as in Chromium; the host's services take keys first through `Interaction.AddKeyFilter` (ER5);
  - a guest app renders headless into a private document; the mirror streams its changes as versioned bytes (encoding version 4 since WM4); the host's applier builds the nested document and sends events back, with default actions (typing, caret, checking, focus) in the host at once;
  - a stock Blazor app becomes a view by its startup alone. Its title comes from `PageTitle`, its icon from `link rel="icon"`, its route follows the frame's `src` both ways, and it is told whether it is shown;
  - the theme reaches views by standard means: media features (`prefers-color-scheme`, `prefers-reduced-motion`, `prefers-contrast`) per nested document, and a theme sheet the host serves itself (`UiPage.Hosted`) that guests link and follow live. CSS custom properties set on a frame element do not reach its document, as in a browser.
- **The host's side is `BlazorNativeViews`**, a service of the host app: apps are added by name (by path, by assembly or by startup), and a frame whose `src` is under `/apps/{name}/` starts that app as a guest. An app added by path loads into a collectible load context of its own with its own engine, on a thread of its own, and unloads after its view closes (Blazor's static caches cleared by `BlazorStaticCaches`). Each name holds one view; the same app added under two names runs as two guests. A host's own services read titles, icons, state and the view's end (`UiView`, `Changed`), and take shortcuts through the key filter. The sample shell (`4-apps/shell`) is a small tabbed host built this way: a stock Blazor app whose components know only its own `IAppViews` interface, implemented at its native startup over `BlazorNativeViews`.
- **The web mirror is done** (Web-Mirror-Plan WM1–WM5): `AddWebMirror()` in a native app's startup serves its live document to browsers over a small socket server of its own, one WebSocket per viewer, with a script that applies the batches to the browser's DOM and sends events back. A host's views appear as frames in the viewer, each over its own connection. Viewers are bounded, reconnect to a fresh snapshot, and follow the app's history.
- **Engine limits that still shape the design** (Blazor Native's Tech-Debt): no CSS grid (E1), so a grid of apps is laid out with `flex-wrap`; no inline SVG or canvas, so charts are boxes (SVG as an image and `@font-face` icon fonts do work); layout is from scratch within a document (S51), though frames bound it; `transform` is paint-only, text changes are layout.
- **Bugs found in review** (2026-12-04; §5.1): a malformed batch from a guest, or a 13-byte message from a viewer, ends the host app; one record can make the applier allocate gigabytes; flow control reports a flood but bounds nothing; continuous input reports a working guest as hung; the web mirror's server stops accepting after a socket error; a view's icon is an absolute URL on the engine's internal origin, broken in a viewer (W51).

## 2. Goal and success criteria

- **The desktop starts with one blank tab showing the home screen.** There are no user accounts: "login" is the desktop's start. An image definition, `desktop`, boots into it.
- **Tabs, as in a browser:**
  - a new tab opens the home screen; choosing an app there opens the app's view in that tab, replacing home;
  - tabs can be switched, closed and reordered by pointer and keys; the desktop's shortcuts (new, close, next, previous, a tab by number) work whatever has focus;
  - a tab shows the view's title and icon, given by the app;
  - closing the last tab leaves one blank tab.
- **The home screen** is an N × M grid of the installed apps that have a view: icon and title, opened by click or Enter, reachable by arrow keys, and filtered by typing.
- **The sidebar** stays on screen beside the tabs, whatever the tab shows:
  - widgets: clock, CPU use, memory use, running apps (count and the busiest few), network, and the remote mode with its viewers; each opens the matching app when activated (once that app exists: System Monitor in DT5, Settings in DT6);
  - it collapses to a narrow rail with vertical mini tabs, and expands again; the state is kept (for the desktop's run since DT1, across restarts in the settings store, DT6).
- **Five apps, each a stock Blazor app of its own, shown as views:**
  - **System Monitor:** CPU and memory over time, the running os.net apps with their state, start time, CPU time, threads, descriptors and allocation, Stop, an app's captured output; system information for hardware (CPU, memory, PCI devices and drivers, GPU, display, network) and software (image build, boot id, runtime, uptime); the system log, live and its history, with its errors marked (what the admin page shows people today);
  - **UI demo:** Blazor Native's `uidemo`, unchanged;
  - **Settings:** theme, display scale, keyboard layout, display (mode and identity; changing the mode where a driver allows it), the remote mode, persisted;
  - **Shell:** a shell session per tab, as the desktop's terminal is now;
  - **Calculator:** a small Razor app, the template for new apps.
- **Three modes, chosen by configuration:**
  - **local:** the screen only; nothing listens on the network for the desktop;
  - **local + mirror:** a browser on another machine shows the same live desktop, tabs and views included, and its input acts on it as the local keyboard and pointer do: remote control of the one session;
  - **local + web:** a browser runs the desktop's and the apps' WebAssembly builds, an independent session of its own, which reads and drives the machine through HTTP services; the local desktop is unaffected. The web desktop is where people act on the machine remotely; the admin service is left to tools (§3.5).
- **No changes to Blazor:** the desktop and the apps use Blazor's API, HTML and CSS only; what the desktop needs beyond them is its own interfaces, implemented at its native startup over Blazor Native's public API (as the sample shell does) and, in its web build, over the browser. Blazor Native is changed only for its own bugs or missing features (§5.1).
- **One document in the end:** every element on screen, the apps' included, is in the desktop's composed document of nested documents, and could be dumped as one HTML page with its frames. The mirror shows the same document.
- **Failure is contained to a view where the engine contains it:** an app whose view ends (it closes, its startup returns or throws, it floods) loses its view and nothing else; its tab says so and can reopen it, and its load context unloads. A viewer that misbehaves loses its connection and nothing else.
- **Costs within U5's budgets** (System-UI-Plan §2): no work when nothing changes apart from one status tick a second, widget ticks ≤ 2 ms per frame at the median, a view's layout change ≤ 8 ms, boot to the desktop's first frame stated cold and warm. Hidden tabs cost nothing per frame. With the mirror on and no viewer, nothing is added per frame; with viewers, the native frame time does not follow their pace.

**Not goals:**
- a window system: tabs show one view at a time, full size, beside the sidebar (split views are a later decision, §8);
- web pages from the network in tabs (U6), though nothing here may rule them out;
- isolation between apps: views are parts of the desktop's site and run in its os.net app, so an app's fault outside its own view can reach the desktop. Apps as os.net apps of their own (`IAppManager`, a scope each) and isolated apps (P9) are considered later (§8);
- per-user accounts or app installation;
- security of the remote modes (authentication, TLS, what is exposed to whom): out of scope for now (user, 2026-12-04). Nothing here may rule it out: it is added when the remote modes are meant for use beyond development.

The old desktop's logic is dropped: its page, panels, settings file and measurement script are replaced, not kept beside the new one. Its host contracts (U5.1, U5.3) stay.

## 3. Options considered

### 3.1 How an app's UI reaches a tab

- **A. Screen hand-off** (exists, U5.3). The app takes the whole screen and the desktop waits. Kept only for apps that present through Vulkan themselves (the GPU samples), §4.
- **B. Apps as components inside the desktop.** The simplest, but the app's types live in the desktop's load context: it cannot unload on its own, its work runs on the desktop's UI thread, and it is not a Blazor app of its own that also runs in a browser.
- **C. Nested documents fed by the mirror (chosen; Blazor Native as published).** The app renders headless into a private document, the mirror streams its changes as bytes, and the desktop's applier keeps an `iframe`'s nested document. Viewport units, fixed positioning, media queries and root scrolling work in a view as in a window; the frame bounds layout cost; each app has a load context of its own and unloads; and the same element serves web pages later (U6) and the browser's copy of the desktop (local + web).
- **D. Composited surfaces.** Each app draws into an image the desktop composites. Not one document, input and focus cross by coordinates, and it costs a render target per tab. The fallback if C's costs fail, which N5's measurements make unlikely (a batch encoded and applied in 0.015 ms, a view's layout change in under 1 ms off screen).

### 3.2 How the desktop runs its apps

- **A. The engine's `BlazorNativeViews`, apps added by path (chosen; user, 2026-12-04).** The desktop adds each installed app that has a view by its path on `/disk/apps` under its name; a tab's `iframe` at `/apps/{name}/` starts it. The apps are parts of the desktop's site, running in the desktop's os.net app, each in a collectible load context with its own engine, on a thread of its own. Nothing new in Blazor Native or in os.net's contracts; the same code runs on the development machine.
- **B. Apps started by `IAppManager`, each an os.net app, with a transport into the desktop.** Each app gets its own scope, Stop, descriptors and metrics, but it needs a runtime-started guest in the engine and a transport over os.net's exports. Deferred with isolation (§8).

What A gives up, accepted for now: the apps are not in `IAppManager`'s list (the desktop is), the host's per-app metrics count them as the desktop, an unhandled exception on a thread of an app's outside its view's own thread is the desktop's, and Stop in System Monitor stops the desktop, not one view (a view is closed by its tab).

### 3.3 Widgets: the desktop's own, or views

- **The desktop's own components (recommended for now).** Widgets are few, read host contracts directly, tick together once a second, and must survive any app.
- **Widgets as small views of apps.** The same mechanism with a smaller frame. Left open (§8); nothing in the design rules it out.

### 3.4 Settings

- **A host settings store (recommended).** One app-facing settings service: named values, persisted under `/disk/config`, read at boot once `/disk` is mounted, with the version-and-wait pattern of `IDisplaySettings` so that the desktop and apps follow changes without polling. Image definitions give its defaults (their `config`), so an image chooses the remote mode as it chooses the display scale. The Settings app writes it; the desktop follows the theme and the remote mode; the host applies what is the host's (scale, layout). The existing typed contracts stay.
- **The desktop keeps settings and exports them.** Ties settings to the desktop running.

**Theme by the engine's means.** The desktop serves a theme sheet through the engine's hosted resources, holding the theme's tokens as custom properties on `:root`, and sets the colour scheme and reduced motion per frame as media features, both from its native startup's services. Views that link the sheet style with `var(--…)`, and their own rules win; one theme switch restyles every view at the next frame without a message to the apps. In the web build the same sheet is a file on the site. The token set and the sheet's URL are a documented contract, kept small. A view that does not link it still follows the colour scheme.

### 3.5 The remote modes

**Mirror:**
- **A. The engine's web mirror in the desktop's startup (recommended).** The desktop registers it when its mode says so. It mirrors the desktop's document, and through WM5 every open view as a frame with its own connection, on one port. Apps never enable a mirror themselves. Its server is a second HTTP stack beside Kestrel, inside the desktop's process.
- **B. Through Kestrel** (Web-Mirror-Plan WM6's mapping into an ASP.NET pipeline). One HTTP stack, but WM6 is not built, and the mirror's fan-out lives on the desktop's UI thread, so Kestrel would have to run in the desktop's process.

A now; B when WM6 exists, if one stack is wanted. The second HTTP stack is recorded in OS-Plan's decision record (D77).

**Web:** the desktop and its apps are portable .NET (D64), so they build for WebAssembly as UiDemo does. What differs is the services behind their interfaces: in the browser, `ISystemStatus`, `IAppManager`, `IShell`, `ILogHistory` and the settings store are clients of an HTTP API on the machine, and the desktop's own view interface is implemented over the browser's same-origin frames. The question is what serves the builds and the API.

- **A. A web desktop service of its own (recommended):** a system app on Kestrel that serves the web builds and the API, and implements the API over the host's contracts it imports, as any app does. It depends on neither the desktop nor the admin service, and they not on it: local + web needs neither the desktop's process nor the mirror, and it can be stopped, restarted or left out of an image alone.
- **B. Extending the admin service.** It answers part of the API already, but it would grow from a minimal service for tools into the user's remote front end. Rejected (user, 2026-12-04: the admin service stays minimal and isolated from the desktop).
- **C. The desktop serving them** (the mirror's server with `WebAppFolder`, or Kestrel in its process). Ties web sessions to the local desktop's life. Rejected.
- **D. Blazor Server for remote sessions.** A second render model on the machine, server state per browser. Rejected.

The web desktop is the same site: each app's web build at `/apps/{name}/`, shown in an `iframe` there as natively. Apps that have no web build (the GPU samples, anything that needs a device) show in its home screen as unavailable there.

**The admin service loses its page.** People act on the machine remotely through the web desktop (Shell, System Monitor with the log, Settings); the admin service keeps the routes the development machine's tools call (`osnet-remote`, the tiers) and drops its page (Remote-Diagnostics-Plan A2's `admin.html`) once the web desktop covers what the page offers (DT9).

### 3.6 Developing it: on the device only, or on the development machine too

The desktop and the apps are portable .NET above the platform layer (OS-Plan §3.14, D64), and §3.2 A is the same code everywhere. A **development host** runs the desktop on the development machine (Wayland or headless) over fake system services (those of `4-apps/common/tests`), with the apps by path as on the device. The mirror and the web builds run there too, so a browser on the same machine checks both remote modes in seconds. It does not replace verification in the guest (OS-Plan §7): each stage's gate runs there.

## 4. Key design decisions and constraints

### 4.1 Ownership

- **One composed document, owned by the desktop.** The desktop owns every element shown and the frames that hold views; apps own their state and logic in their private documents. The desktop never calls app code on its UI thread: everything an app sends is bytes applied at the desktop's next frame.
- **The desktop is a stock Blazor app.** Its components use Blazor's API, HTML and CSS, and its own interfaces for what lies beyond them (the views and their titles, icons and state; shortcuts; the theme; the remote mode). Their native implementations are in its native startup over Blazor Native's public API; their web implementations in its web build. This is the hosting model's contract (Blazor Native's Hosting-Model-Plan §2), as the sample shell shows.
- **App, view, tab.** An app is an installed Blazor app; a view is one running guest of it, shown in one tab; a tab shows home or one view. An app that serves several tabs at once (the Shell, a session per tab) is added under a name per tab (`shell`, `shell-2`, …), each a guest of its own, as the engine holds one view per name. Each guest is its own load context and engine copy; its memory is measured (DT4).
- **App manifests.** Each installed app gets a small manifest beside its assembly on `/disk/apps`: title, icon, whether it has a view, whether it has a web build, and whether it may run in several tabs. The build writes it from the project; the home screen shows only apps with a view (in the web mode, with a web build). Apps without a view stay reachable from the Shell; those that present through Vulkan still take the screen by U5.3's hand-off when started.

### 4.2 Input and lifecycle

- **Input:** the engine routes pointer, wheel, focus and keys into the shown view's nested document. The desktop's shortcuts are taken before a view sees the key, through the engine's key filter, from the desktop's native services, never its components. Tab order stays within the shown tab and the sidebar.
- **Lifecycle by the engine's events, never polling.** A view's end (the app closed it, its startup returned or threw, it flooded) reaches the desktop through `BlazorNativeViews`' changes; the desktop replaces the view with a notice and a reopen action, and the guest's load context unloads. Closing a tab closes its view.
- **Garbage in is a closed view, never a crash,** once Blazor Native's bugs DN1–DN3 are fixed there (§5.1).
- **Hidden tabs** are `display: none` frames: no style, layout, paint or animation, and their app is told the view is hidden. An app that wants to stop sampling while hidden reads it through its own interface (Blazor has no visibility API; S103 (4) in Blazor Native).

### 4.3 Host contracts

- **Additive and data-only:** new contracts in `OsNet.Abstractions` (system information, per-app metrics, settings, display modes) give plain values, keep no per-caller state, and follow the version-and-wait pattern where they change. Each is shaped so that an HTTP client can implement it in a browser (the web mode): no callbacks that must run on the machine, waits that map to a long poll or an event stream.
- **Apps reach them as the desktop does:** a guest runs in the desktop's os.net app, so its imports are the desktop's. Whether a guest's load context resolves `OsNet.Abstractions` to the shared copy, as an app's does, is verified on target in DT3.
- **Ticks are merged.** The clock and every widget sample on one shared one-second tick, so the desktop draws at most one status frame a second. Live bars move by `transform` (paint-only) where possible.

### 4.4 Mirror mode

- **The mirror is the desktop's.** It is registered by the desktop's startup when its mode says so, never by an app and never by a variable alone (so the desktop can show its state, Blazor Native W52). One port serves the desktop and every open view.
- **Remote control of one session.** A viewer's tab switch, click or typing acts on the one desktop and every side follows. Viewer-only state is what a browser keeps: hover, scroll, its viewport and layout.
- **Shortcuts reach no viewer:** the key filter is native, and browsers keep Ctrl+W and Ctrl+Tab for themselves. Every shortcut's action therefore also has a control in the page (tab close buttons, a new-tab button, the strip itself).
- **What a viewer cannot see:** an app that took the screen by U5.3's hand-off. The desktop's page says which app has the screen while it does.
- **Costs with viewers:** each open view is taken and encoded once more per flush while a frame of a viewer shows it (WM5), hidden tabs included; measured with several tabs (DT8).

### 4.5 Web mode

- **The browser's session is its own.** It shares the machine, not the screen: its tabs, home screen and views are independent of the local desktop's.
- **Services over HTTP:** the web builds implement the system contracts as HTTP clients of the web desktop service's API (§3.5 A). The service is a system app with its own port, started by the images that turn web mode on; it imports the host's contracts as an app and shares nothing with the desktop or the admin service.
- **Apps decide whether they have a web build.** One that needs the machine (Shell, System Monitor, Settings) has one only through the HTTP contracts; UI demo and Calculator need none.

### 4.6 Configuration

- **One setting chooses the mode** (local, mirror, web; both remote ones together is allowed), with the address and port for each. They are the settings store's `remote.*` keys (DT6, §9). Mirror mode is the desktop's to apply; web mode is whether the web desktop service runs. Image definitions give the default, as they give the display scale ("images are definitions"); the Settings app changes it. Whether a change applies live or at the desktop's next start is decided in DT7.
- **The mode is visible:** the desktop's sidebar shows it and the number of viewers whenever a remote mode is on.

### 4.7 Where code goes

- **Blazor Native is used as published;** os.net pins a new package version when a stage needs a fix, and the desktop and its apps take the same version together (the encoding's version range). Engine changes happen only for Blazor Native's own bugs or missing features, in its repository under its instructions.
- **os.net keeps:** the desktop and its apps, the host contracts, the web desktop service with its API and the clients, and the manifests.
- **The admin service stays minimal and isolated:** nothing here adds to it or depends on it, and it depends on nothing here. Its only change is losing its page (DT9).
- **Isolation untouched.** P9's paths are not changed or used. Views carry only bytes, which is what would let apps move out of the desktop's os.net app later.

## 5. Stages

Stage IDs are new here (DT, the desktop). Blazor Native's bugs found for the desktop are DN, §5.1.

### 5.1 Blazor Native bugs the desktop depends on

Found in the review of 2026-12-04 and fixed in Blazor Native, under its own instructions (its Tech-Debt holds them; the fixes were taken up there on 2026-12-04, so DT0 did not raise them again); the files named are Blazor Native's. os.net takes the fixes by pinning the package version that has them.

| ID | Bug | Effect | Before |
|---|---|---|---|
| DN1 | The mirror's decoders let malformed messages through as other exceptions: a length check overflows (`MirrorEncoding`'s readers), unknown and negative ids index arrays, a reference node that is not a child throws `ArgumentException` | A 13-byte viewer message, or a bad guest batch, ends the host app | DT3 (views), DT7 (mirror) |
| DN2 | `MirrorApplier.Apply` closes the view and rethrows; a view closed that way is never forgotten by `BlazorNativeViews` | The host app ends; the view cannot be opened again | DT3 |
| DN3 | Ids and messages are not capped; queued bytes are unbounded while the host does not render, for views and for viewers' events; an ended view is restarted by a frame still painted | One record can make the applier allocate gigabytes; a minimised host queues without bound; an ended guest restarts at frame rate under a plain `iframe` | DT3 |
| DN4 | The web mirror's accept loop ends on any socket error, and responses have no timeout | The mirror stops serving for good; clients that never read hold every request slot | DT7 |
| DN5 | "Hung" is reported while events keep coming, whatever the guest answers | Continuous pointer input reports a working app as hung | DT8 |
| DN6 | A view's icon is an absolute URL on the engine's internal origin (W51) | The desktop's tab icons are broken in a viewer | DT7 |
| DN7 | The mirror's start catches only two exception types from listing network interfaces | On a runtime whose listing throws otherwise (os.net's is unverified), the desktop fails to start | DT7 |

### 5.2 os.net stages

| Stage | Content | Proof |
|---|---|---|
| DT0 | Docs: this plan adopted; Panels-Plan's U5.10–U5.12 marked superseded by it; System-UI-Plan and the README point here; OS-Plan's decision record gets the tabbed desktop of views on one site with Blazor Native as published (§3.2), the three modes, the mirror's own HTTP server, and the web desktop as people's remote front end with the admin service left to tools (§3.5); Remote-Diagnostics-Plan notes that its page goes at DT9; DN1–DN7 are Blazor Native's to fix (§5.1) | `dotnet build -t:TreeCheck` |
| DT1 | The new desktop, its own content only: tab strip, home screen grid from the catalogue and manifests, sidebar with clock, CPU, memory, running apps and network widgets, collapse to the rail with vertical mini tabs, the theme sheet and media features; the old page, terminal, inline settings and measurement script removed; manifests written by the build; the `desktop` image definition. Choosing an app with no view yet starts it as today (screen hand-off or captured output) | DesktopTests rewritten over fakes; Venus step rewritten: boot into the desktop (VNC), a tab opened, switched and closed by keys, the sidebar collapsed and expanded, widgets ticking |
| DT2 | The development host: the desktop on the development machine over fakes, the apps by path, the mirror available | It runs the desktop with UI demo and Calculator as views on the development machine, and a local browser shows it through the mirror; not a gate for the guest |
| DT3 | Views on os.net (after DN1–DN3): the desktop adds the installed apps with a view to `BlazorNativeViews` and shows them in tabs; guests' load contexts made and unloaded inside the desktop's os.net app, and their imports of the host's contracts, verified on target; Calculator, the first app | Venus step: Calculator opened from home, used by keys and clicks, result read through VNC, tab closed, its load context unloaded; a view that throws in its startup replaced by its notice, the desktop untouched |
| DT4 | Shell (the former terminal logic, a guest per tab) and UI demo (`uidemo` unchanged) as views; several tabs measured, a guest's memory included | Venus step: two Shell tabs with separate sessions, `run hello` read back; uidemo's tabs switched; frame times with hidden tabs as with none |
| DT5 | Host contracts for monitoring: system information (hardware and software), per-app metrics (CPU time, threads, allocation, descriptors) and what the scheduler and GC can attribute; System Monitor, with the log (`ILogHistory`: history and live, errors marked); the sidebar's apps widget uses the metrics | Host self-tests in `dotnet build -t:Kernel`; Venus step: System Monitor lists the os.net apps with metrics, stops one, shows system information and a fresh log line read through VNC |
| DT6 | The settings store, persisted, with defaults from the image's `config`; Settings app (theme, scale, layout, display identity and mode, the remote mode); the desktop and views follow the theme; display mode change where the driver supports it (§8) | Host self-test of the store; Venus step: theme and scale changed in Settings, the desktop and an open view follow, the values survive a reboot |
| DT7 | Mirror mode (after DN4, DN6, DN7): the desktop registers the mirror by its mode; the sidebar's remote widget; in-page controls for every shortcut; the mode in a development image's definition | A tier on the device-like machine: a viewer in headless Chromium on the development machine through the port forward opens the desktop, switches tabs, opens Calculator and computes, and the guest's VNC frame and the viewer's DOM agree after each step; a malformed message closes that viewer alone; the remote widget counts the viewer; with the mirror on and no viewer, the desktop's frame counts unchanged |
| DT8 | Failure and load (after DN5): an app throwing, sending garbage, hanging, flooding; many tabs; viewers flooding, stalled and reconnecting; measurements (boot to first frame, open-to-first-view latency, widget ticks, view changes, idle CPU, memory after opening and closing views many times, frame times with 0, 1 and 4 viewers) | Venus steps for each failure; budgets met or revised with the user; results here and System-UI-Plan's closing note |
| DT9 | Web mode: the web desktop service (a system app on Kestrel, its own port) with the HTTP API for the system contracts and the web builds; the contracts' HTTP clients; the desktop's view interface over the browser's frames; web builds of the desktop and the apps that have one; the mode in the settings and an image. Then the admin service's page removed, its routes for tools kept, and Remote-Diagnostics-Plan and Tech-Debt S93 updated | Tier: headless Chromium on the development machine opens the web desktop, sees the machine's apps and status, opens Calculator (web build), a Shell session that runs `run hello` on the machine and System Monitor's live log; the local desktop's VNC frame unchanged meanwhile, and the same with the desktop stopped; `osnet-remote` and the tiers that call the admin service pass unchanged after its page goes; unit tests of the clients against the API on stock .NET. U5 closes |

**Order.** DT1, DT2 and DT5's and DT6's host contracts need no engine fix and start at once. DT3 waits for DN1–DN3, DT7 for DN4, DN6 and DN7, DT8 for DN5. DT9 depends on DT5's and DT6's contracts and may split (the API and clients, then the web desktop and builds) when it starts.

## 6. Risks and failure modes

- **The engine's bugs are the critical path, not its features.** Until DN1–DN3 are fixed, one bad app or one bad viewer ends the desktop. Mitigation: DT3 and DT7 wait for them; DT8 proves them on the guest.
- **Apps share the desktop's os.net app** (§3.2 A). A fault outside a view's own thread (an unhandled exception on a timer or pool thread of an app's), a leak or a busy loop in one app is the desktop's. Mitigation: accepted until isolation is taken up; DT8 shows what each failure does, and the results say which ones reach the desktop.
- **Nested load contexts inside an os.net app are unverified** ("never run" until DT3): the engine makes a collectible context per guest inside the desktop's own, and unloads it. Mitigation: DT3 proves it on target first, with Calculator.
- **Memory per guest:** each guest loads its own engine, and a Shell per tab multiplies it. Mitigation: measured in DT4 and DT8; one Shell guest serving several tabs needs several views of one app in the engine, a missing feature to raise there if the cost calls for it.
- **Layout from scratch (S51)** inside the desktop's own document: each widget tick lays out the sidebar and strip, not the views (frames bound it). Mitigation: ticks merged, paint-only bars; DT8's numbers decide.
- **Shortcut conflicts:** keys the desktop takes (Ctrl+Tab, Ctrl+W) that an app wants. Mitigation: a short, documented set; everything else reaches the view.
- **Two writers in one field** in mirror mode (a viewer and the local keyboard): the last wins, consistent but unmerged (Blazor Native W43).
- **Web mode is the largest stage** and doubles the platform services' surface (machine and HTTP). Mitigation: contracts shaped for HTTP from DT5 on (§4.3); it comes last and can wait without blocking the rest.
- **People lose the admin page before the web desktop replaces it** if the order slips. Mitigation: the page goes in DT9 only after the web desktop's tier shows the Shell, the state and the log.
- **Per-app metrics are hard to attribute:** apps share one GC heap and threads may be borrowed, and views count as the desktop. Report what is attributable honestly; live heap per app is not promised.
- **Wall-clock time and time zone** for the clock: verified in DT1 (§9). The wall time is the CMOS clock read once at boot as UTC and advanced by the TSC (`RealTimeClock`; 0.188 % slow on the device, Tech-Debt S126); the time zone is missing (the runtime's local zone is UTC on os.net), so the clock shows UTC and says so. DT6 adds the zone to the settings store; a firmware that keeps the CMOS clock in local time (Windows' habit) would need a setting too.
- **Reopening memory:** views open and close often, each loading and unloading a guest's context. U5.6's flat-memory check is repeated in DT8 with views.
- **The Venus suite's desktop steps** are rewritten in DT1, in the same commit as the old page's removal.

## 7. Test intentions

- **On stock .NET** (DesktopTests and the apps' unit tests, over fakes, the apps as views in process):
  - tabs: open, close, switch, reorder, the last tab replaced by a blank one, shortcuts taken before the view, the same actions by in-page controls;
  - home: the grid from manifests, arrow keys, filtering, opening into the current tab;
  - sidebar: widgets from a fake status, collapse and expand kept, the remote widget;
  - a view: opened, its title and icon shown, events round-tripped, closed and its context unloaded; a view that ends or throws replaced by its notice, and the desktop's other elements, focus and Tab order untouched;
  - two Shell tabs as two guests, independent;
  - the theme sheet reaching a view's computed styles, and the colour scheme a view that does not link it;
  - the desktop's components naming nothing of Blazor Native (the tree check's rule on 4-apps components, as Blazor Native's own);
  - the HTTP clients against the API.
- **In the guest (Venus suite and tiers):** booting into the desktop with one blank tab; each app opened from home and used; tabs and sidebar by keys and pointer; an os.net app stopped from System Monitor; settings applied and kept over a reboot; each failure of DT8; the mirror driven from a browser on the development machine; the web desktop driven from one; the text console's steps unchanged; the return-to-console chord still working.
- **Measured:** boot to first frame (cold and warm), open to the view's first frame, widget tick frames, view change frames, frames with many hidden tabs, frames with viewers, memory per guest, idle CPU and allocation, memory after opening and closing each app's view many times.

## 8. Open decisions

- ~~"Vertical mini tabs"~~ Decided (user, 2026-12-04): the collapsed sidebar is a narrow rail listing the open tabs vertically as icons, with compact widget readouts (clock, CPU, memory) under them; the horizontal tab strip stays.
- ~~The sidebar's side~~ Decided (user, 2026-12-04): left. Its width, and whether widgets can be reordered or hidden: DT1 made it 232 CSS px (a rail of 56 px collapsed), the widgets in a fixed order and always shown; for the user to confirm when shown the desktop.
- **Isolation, later:** apps as os.net apps of their own (`IAppManager`, scope, Stop, metrics), with a runtime-started guest in the engine and a transport over os.net's exports; then P9 for untrusted apps. Taken up when an app's faults or metrics need it.
- **Tab session restore:** whether open tabs come back after the desktop restarts or the system reboots.
- ~~**Manifest format and icons**~~ Decided in DT1: `NAME.app.json` beside the app on `/disk/apps`, `{ "title", "icon", "view", "web", "multiple" }`, written by the build (`AppManifests`, task `OsNetAppManifest`) from the project's `OsNetAppTitle`, `OsNetAppIcon`, `OsNetAppView`, `OsNetAppWeb`, `OsNetAppMultiple`, or from an `AppManifest` item for a packaged app (`4-apps/layer.targets`). The icon is an SVG (or PNG) file beside the project, inlined as a `data:` URL so that the desktop needs no route to it, at any size (SVG rasterises at the size drawn; a tile draws 48 px, a tab 16). An app without a manifest is no tile, but typing its name finds it. A view's own icon (`link rel="icon"`, DT3) wins over the manifest's in its tab.
- **Widgets as views of apps** (§3.3), and split views: later, if wanted.
- **Changing the display mode:** no host contract lists and chooses modes yet. DT6 shows the mode and identity; choosing one is added when a driver supports it, recorded there.
- ~~System Monitor's history~~ Decided in DT5: the host keeps the system-wide status, one sample a second for five minutes from boot (`ISystemStatusHistory`), so CPU and memory graphs start filled and the web mode reads the same; per-app figures have no history, and System Monitor samples `IAppMetrics` while shown. The cost is one sample a second whatever runs (§9).
- **Links inside a view** stay in the tab (the guest navigates; N6); links to other apps or the web are U6's concern.
- **The remote mode changed live or at the desktop's start** (DT7), and the port numbers of the mirror and the web desktop service beside the admin service's 8081.
- **One HTTP stack again:** move the mirror under Kestrel when WM6 offers it, or keep its own server; and whether the web desktop service also fronts the mirror on its port.
- **Boot default:** whether the `desktop` image becomes the default boot, after DT8's boot-to-first-frame numbers (System-UI-Plan §8's question, again).

## 9. Results

Each stage's result is added here when it is done.

### DT0 (2026-12-04)

The plan adopted. OS-Plan's decision record gains D75 (the tabbed desktop of views on one site, Blazor Native as published), D76 (the three modes), D77 (the mirror's own HTTP server beside Kestrel) and D78 (the web desktop as people's remote front end, the admin service left to tools). Panels-Plan's U5.10–U5.12 are marked superseded by this plan, System-UI-Plan and `4-apps/ui/README.md` point here, Remote-Diagnostics-Plan's §3.7 and §8 say that its page goes at DT9, and Status.md tracks U5 through this plan. DN1–DN7 were not raised from here: they were already being fixed in Blazor Native when DT0 ran (§5.1). Gate: `dotnet build -t:TreeCheck`.

### DT1 (2026-12-04)

The new desktop, its own content only, in `4-apps/ui/apps/Desktop`; the old page (`DesktopRoot`, `TerminalPanel`, `StatusLine`, the inline settings and `/disk/config/desktop.conf`, `Measure.cs` and its `--measure`) is gone.

- **A stock Blazor app on the hosting model.** `Native/Program.cs` is `BlazorNativeHostBuilder` with `RootComponents.AddDocument<DesktopPage>()`, the name set (`desktop`; os.net gives no entry assembly, Tech-Debt E43) and the host's `IAppManager` and `ISystemStatus` registered. `Components/` and `Model/` use Blazor's API, HTML and CSS and the desktop's own interfaces only (a unit test reads them for any name of the engine's API or os.net's runtime): `IDesktopHost` (the shortcuts, the theme, an element's width, the first layout) and `IAppCatalog`. Their native implementations, `NativeDesktopHost` (a key filter on the page's `Interaction`, the theme sheet through `UiPage.Hosted`, `GetBoundingClientRect`) and `NativeAppCatalog` (the app manager's list joined with the manifests), are the startup's, as the sample shell's `NativeAppViews` is. The page's style sheets are `<style>` elements it renders (the theme's tokens and its own sheet): no static web assets, so nothing of its own lands in `/disk/apps/wwwroot`.
- **Tabs:** a strip of 200 px tabs with icon, title and ×, and a + button; one blank home tab at start, a new tab last and shown, a closed tab's right neighbour shown, the last tab closed replaced by a blank one. Shortcuts, taken before anything on the page: Ctrl+T, Ctrl+W, Ctrl+Tab and Ctrl+Shift+Tab (also Ctrl+PageDown, PageUp), Ctrl+1 to 8 and Ctrl+9 for the last, Ctrl+Shift+PageUp and PageDown to move a tab, Ctrl+B for the sidebar; each has an in-page control (a tab's click, ×, +, the sidebar's toggle, a tab pressed and released over another to move it). Closing a tab stops the app it started.
- **The home screen:** a filter and a wrapping flex row of 124 px tiles (no CSS grid in the engine) of the apps that have a manifest, icon or monogram and title. Typing filters every installed app by name or title, those it names exactly first ("hello" before "diskhello"); Enter opens the first, or runs the line when its first word names an app ("triangle 3"); Down enters the tiles, the arrows move by the columns the grid's width gives, Up from the first row returns to the filter. Choosing an app opens it into the tab: none has a view yet, so it is started by the app manager with its output captured, and the tab shows its state, output and Stop; a Vulkan sample takes the screen and gives it back (U5.3).
- **The sidebar:** left, 232 px; clock (time, date, zone), CPU with a bar, memory with a bar, running apps (count, the newest three: per-app CPU waits for DT5) and network, sampled together on one one-second tick (`DesktopStatus`, one render of the sidebar a second; the bars are `transform: scaleX`, paint-only). Collapsed, a 56 px rail of the open tabs as icons (the shown one marked; a click shows it) with the time, CPU and memory under them. The state lasts for the desktop's run; persisting it is the settings store's (DT6).
- **Theme:** the tokens of §3.4 as a small contract (`ThemeSheet`: `--os-background`, `--os-surface`, `--os-raised`, `--os-border`, `--os-text`, `--os-muted`, `--os-accent`, `--os-accent-text`), dark and light, served at `/theme.css` by the page for views to link, rendered into the page itself, with the colour scheme kept for views' media features (`NativeDesktopHost.ViewPreferences`, applied to their frames in DT3). `--Theme=light` chooses it until the settings store.
- **Manifests** (§8, decided): `NAME.app.json`, written by the build; Triangle and Cubes (with icons), Textures, Mandelbrot, and the packaged UI demo (icon), task lists and settings sample have one: 8 of the 42 installed apps.
- **Clock (§6):** verified: the host's wall time (the CMOS clock as UTC at boot, advanced by the TSC), and the runtime's local zone is UTC; the clock says UTC. The guest's first lines read `desktop: clock: 2026-12-04 15:28:53 UTC`, as the development machine's UTC then.
- **The image:** `common/images/desktop.json` (the run image, starting admin and the desktop, Venus, 100 %).
- **Adopting the current packages** (re-packed from Blazor Native's master, same version) needed in os.net: `BlazorNative.Mirror.dll` and UiDemo's `BlazorNative.WebMirror.dll` on `/disk/apps` (Components references the mirror); apps' published static web assets (`DiskWebRoot`: the endpoints manifest beside the app, its `wwwroot` merged into `/disk/apps/wwwroot`, a clash failing the build), without which UiDemo, a hosting-model app since HM8, finds no host page; the Venus steps' expectations for UiDemo's and RazorSettings' changed lines; and the AMD backend's pipeline bundle regenerated (`dotnet build -t:AmdPipelines`), since the engine's image shader changed (its HM4): the new bundle has not run on the device.
- **Found in os.net:** a key pressed with Control carried no text from the input service, so no app could match Ctrl+W, and the engine's own Ctrl+A, C, X, V never fired on os.net; a chord's key now names its character by the layout (`InputEvent.Text`, Engineering-Notes, Input). `Assembly.GetEntryAssembly()` is null for apps (E43).
- **Found in Blazor Native** (its bug, to raise there, not worked around in it): `ElementReference.FocusAsync` from the first `OnAfterRenderAsync` of a whole-document page is dropped, as the page does not exist yet (`focusBySelector` waits for the first layout); the desktop awaits its own `IDesktopHost.LaidOut()` before its first focus.
- **Proof.** `DesktopTests` (10, rewritten): the desktop off screen through its own startup over fake services and a folder of manifests: the grid, typing, arrows and Enter; every shortcut wherever the focus is; the controls; Stop and close; the widgets on a hand-driven tick and clock, the rail; both themes in the page and the hosted sheet; manifests; the shortcut map; the components' names. `InputServiceTests`: a chord's character by layout, none typed. The Venus suite's `run desktop 40` (`DriveDesktop`, read through VNC at 100 %): one tab and the sidebar at start, the clock's pixels changing in 2 s, Ctrl+T, Ctrl+Tab twice, `hello` started from home in the second tab and its end, Ctrl+W, Ctrl+B twice, `triangle 3` taking the screen and giving it back, Ctrl+Alt+Backspace to the console, each by its pixels and log lines; `run uidemo 10` and `run razorsettings 6` on the new packages.
- **Measured** (Venus guest, KVM, warm code cache): page and first render 368 ms, first frame 1705 ms after boot as the suite's first step (7.1 s after three earlier steps in another run, 6.6 s of it the runtime's: not a boot-to-desktop figure, which DT8 measures); frames on the app thread median 0.82 ms, p90 1.9 ms over 46; input to presented median 1.0 ms. 91 KB allocated per frame after the first second, against UiDemo's 22 KB: for DT8's budgets, with the widget tick's cost.

### DT5, host contracts (2026-12-04; partial: System Monitor and the sidebar's apps widget wait for DT3's views)

Three app-facing contracts in `OsNet.Abstractions`, plain values, nothing kept per caller, given to every app as host facades:
- `ISystemInformation.Read()`: the processor as CPUID names it (vendor, brand string, family, model, stepping, CPUs, and the x86-64 level JIT code gets), memory, every PCI function with its kind and bound driver, the display controllers with what drives them (virtio-gpu, or `amd` when the AMD driver runs), the Vulkan backend, the display (EDID identity, mode, rate), the network interface (driver, MAC, address, mask, gateway, DNS), and the software (OS, `RuntimeInformation.FrameworkDescription`, image build and source, boot ID, reloads, uptime). It has no version to wait on: these facts change only at a hot-plug, a mode change or a lease, and a reading touches no device beyond what the screen caches. Its sources are the shell's: `devices` now prints the same PCI list (unchanged format), and a new `sysinfo` prints the whole reading.
- `IAppMetrics.Sample()`: per running app its threads alive and exited, CPU time and bytes allocated on its threads (the ended ones' included), descriptors, state, start; and a `System` entry for what no app is charged. The nucleus keeps each thread's run time (at each switch) and an owner the host gives it (OS-Plan D79): an app's first thread is charged to the app, a thread an app's thread creates is the app's, a thread taking a shared role (the pool's workers, gate and compensation, timers, the socket engine, the host's services) is the system's, and an isolated universe's are all its app's. Exited threads leave their share in a 256-slot table the host clears when it drops an unloaded app. What is not attributable, as the contract says: the pool's work for a trusted app (`Task.Run`, continuations that do not run inline, timer callbacks; Tech-Debt S144), the host's and drivers' work, tier-up recompilation, the engine's own allocations, live heap per app (one heap, shared objects) and GPU memory (the AMD driver's own `memory by owner`). `ps` shows the columns and a `(system)` line.
- `ISystemStatusHistory`: §8's history question, decided for a host history: `ISystemStatus` sampled once a second from boot, the newest 300 kept, read after a given uptime, with version and wait.

Proof in `dotnet build -t:Kernel` (QEMU, KVM, 4 CPUs): `host.system_information` (CPUID's names, the PCI list with `virtio-blk disk0` as a storage controller, `virtio-net` with its lease, `.NET 11.0.0`, the image's build and the boot ID equal to `ISystemStatus`'s); `host.app_metrics`: `busy 300 2 16 5` (3-system/host/tests/apps/Busy) spins 300 ms and allocates 16 MiB on each of two threads of its own, then on a pool worker; while it holds, it is charged 1 live and 2 exited threads, 602 ms of CPU and 32,827 KiB (its two threads' 32 MiB and 59 KiB of its own), while the system's share took the pool's 300 ms and 16 MiB; `host.status_history` (samples a second apart, oldest first, a waiter woken). Unit tests (`SystemMonitoringTests`): CPUID's text and signature, PCI kinds, the history ring. The cost: a switch adds a subtraction and two stores; the history one status sample a second. Not yet seen on the device.

### DT6, the settings store (2026-12-04; partial: the Settings app and the display's mode wait for DT3's views; the desktop and its views following `desktop.theme` is the desktop's next change)

`ISettingsStore` in `OsNet.Abstractions` (OS-Plan D80): named text values with `Get`, `List` (each key's value, default and whether it is set), `Set`, `Reset`, and version and wait; no callbacks, so an HTTP client can implement it in the web mode. The host keeps it (`SettingsStore`, `SettingsService`): a value set is written to `/disk/config/settings.conf` (`KEY=VALUE` lines, rewritten whole through a `.new` file and a rename) and read back at boot by a hosted service that starts after the disk is mounted; a value not set is the image's `config` under the same name, else a built-in default; an app's own keys are its name's (`calculator.mode`). The documented keys (`SettingKeys`) and their values:

| Key | Values | Built-in default |
|---|---|---|
| `display.scale` | `auto`, 100–400 in steps of 25 (stored without `%`) | `200` (D73) |
| `input.layout` | a layout in `/system` (`us`, `de`) | `us` |
| `desktop.theme` | `dark`, `light` | `dark` |
| `remote.mode` | `local`, `mirror`, `web`, `mirror+web` | `local` |
| `remote.mirror.address`, `remote.web.address` | a dotted IPv4 address; `0.0.0.0` for every interface | `0.0.0.0` |
| `remote.mirror.port`, `remote.web.port` | 1–65535 | `8082`, `8083` (beside the admin service's 8081; DT7 may move them) |

Scale and layout keep their typed contracts: the store applies `display.scale` to `IDisplaySettings` and `input.layout` to `IInput` when either is set or loaded, and `IDisplaySettings.SetScale` and `IInput.SetLayout` (the shell's `display scale`, `input layout`) set the key back, so every way of changing them persists; a reset applies the default. Whether a `remote.*` change applies live is DT7's. The shell's `settings`, `settings set KEY VALUE` and `settings reset KEY` drive it.

Proof: `host.settings_store` in `dotnet build -t:Kernel` (the test image's `display.scale=100` as the default, a set value in the file and a waiter woken, refused values, scale and layout applied both ways, a store made afresh over the file reading it back, resets restoring the defaults and emptying the file) and `SettingsStoreTests` on stock .NET. Across a reboot in the guest: two `system-test` boots of the system image on one copy of the data disk with `--keep-disk-writes`. The first set `desktop.theme light`, `display.scale 150%` and `input.layout de` (and was refused `remote.mode teleport`), and the file held the three lines. The second logged `settings: 3 read from /disk/config/settings.conf` and `display: scale 150 %` over the image's `display.scale=100`, and `settings`, `display` and `input` showed the three values set, with layout `de`.

### DT2 (2026-12-04)

The development host, and the desktop's own half of showing views (proven on stock .NET; the guest's is DT3's).

- **Views in tabs.** The desktop's own interface `IDesktopViews` (Model) opens a view of an app, reopens an ended one, closes one, and reports titles, icons and ends; `NativeDesktopViews` implements it over Blazor Native's `BlazorNativeViews`. The startup adds every installed app whose manifest says `"view": true` by its main assembly's path (`/disk/apps/NAME.dll`, or `--Apps:NAME=PATH`), so each guest has a collectible load context and engine of its own (§3.2 A). Choosing such an app on the home screen puts `<iframe src="/apps/NAME/">` into the tab (`ViewPage`); the tab's title and icon are the view's (`PageTitle`, `link rel="icon"`), the manifest's until it has them; a hidden tab's frame is under `display: none` and its guest told so; closing the tab closes the view, which unloads; a view that ends without the desktop closing it (its app returns, throws or closes it, or the engine refuses it) becomes a notice with the reason and Reopen. An app with `"multiple": true` is added again under `NAME-2`, `NAME-3`, … as further tabs open it (§4.1), at that moment rather than before the host starts, which the engine's `Add` allows; a one-tab app chosen again shows its tab.
- **Calculator** (`4-apps/ui/apps/Calculator`, `calculator`): a stock Blazor app shaped as the Web App template (its startup, `App.razor` as the document, a routed page with `PageTitle`, `calculator.css` and `calculator.svg` in `wwwroot`, the names unique in `/disk/apps/wwwroot`), linking the desktop's `/theme.css`; keys and clicks; its manifest from `OsNetAppTitle`, `OsNetAppIcon`, `OsNetAppView`. It goes onto the data disk with its static web assets (its build's endpoints manifest and `wwwroot`, a `DiskWebRoot`). UI demo's manifest now says it has a view; the packaged samples' manifests moved from `4-apps/layer.targets` into `Samples.csproj`, returned with the image items as a project's are, so that the development host's build writes the same ones. In the guest, choosing Calculator or UI demo now opens a view: never run there (Tech-Debt S145).
- **The mirror by the desktop's mode:** `--Mirror=off|on|PORT|ADDRESS:PORT` registers `AddWebMirror` in the desktop's startup (`on`: the loopback, a free port), until the desktop follows the settings store's `remote.mode` (DT6's host part has the keys; DT7 applies them). The desktop references `BlazorNative.WebMirror`, already on the disk.
- **The development host** (`4-apps/ui/tools/DesktopHost`, `desktop-host`, a host program in `build/host`): the desktop's own startup run with fakes, not a second desktop; the least code was a 30-line program, the fakes (`FakeSystem.cs`: app manager, status, also the unit tests' since this stage) and a build step that writes the manifests beside it with the image's task. It runs in a Wayland or X session as a window and headless elsewhere (Engineering-Notes, "The desktop").
- **Blazor Native's re-pack of 2026-12-04** (DN1–DN7 and the first focus fixed, same version) is used: the desktop's wait for its first layout before focusing (`IDesktopHost.LaidOut`, DT1) is gone, as `FocusAsync` from the first render now works.
- **Found in Blazor Native** (to raise there; nothing worked around): the native log of a click inside a view names the element by the host document's atoms, not the view's (a click on Calculator's `button.operator` logged as `button.clock`, on `button.equals` as `button.cpu`); a fixed-height `button` draws its text at the top where Chromium centres it vertically (Calculator's keys natively and in the viewer differ so). Once, the first viewer of a fresh Chromium profile showed Calculator's frame without its sheets; two later runs showed them, not reproduced.
- **Proof.** `DesktopTests` (12; 2 new, over the development host's fakes, Calculator by path in process): Calculator opened from its tile into the home tab as `/apps/calculator/`, its title and its own icon (`/apps/calculator/calculator.svg`) in the tab, 7 × 6 = by clicks in the view giving 42 and + 3 = by keys 45, hidden behind a new tab and shown again by Ctrl+Tab, Ctrl+W closing it with its guest's thread ended and its context unloaded; a view whose assembly is missing replaced by its notice, again after Reopen, the sidebar untouched; `calc`, an app that may run in several tabs, as `calc` and `calc-2`, a 9 in one leaving the other at 0; Calculator chosen again showing its tab. The development host headless (`BLAZOR_NATIVE_PLATFORM=Headless`, a scripted input) with the mirror on: UI demo opened in the first tab and Calculator in a second, 7 × 8 = clicked natively; headless Chromium at the mirror's URL showed the desktop, both tabs with their titles and icons, the two views' frames (`/apps/uidemo/`, `/apps/calculator/`, each joined as a frame of its own) and Calculator styled by its sheet and the theme, showing 56. `dotnet build -t:Unit` (TreeCheck included) green; the image built with Calculator, its manifest and its assets on the disk; the Venus suite's `run desktop 40` and `run uidemo 10` pass.

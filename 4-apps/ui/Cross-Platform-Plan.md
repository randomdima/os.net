# os.net — UI apps across platforms (Cross-Platform Plan)

Run the UI engine's apps (Razor components or the direct DOM API, drawn by our Vulkan renderer) on os.net, Linux and Windows from one codebase. .NET talks to the UI directly, with no JavaScript, WebView or browser between them.

This plan applies OS-Plan.md's principle 9 and §3.14 (D64) to the UI: everything above the platform layer is portable .NET. X0 also closes Tech-Debt.md L1–L4.

## 1. Problem: what exists, and what is missing

### 1.1 The direct path already exists

In Blazor every render batch and every event crosses a boundary into JavaScript:

| Blazor model | Where the boundary is |
|---|---|
| Server | the network (SignalR) |
| WebAssembly | JS marshalling |
| Hybrid | IPC to a WebView |

Here a click is one synchronous chain of C# calls on the UI thread:

`Interaction` → the listener `DomRenderer` attached → `Renderer.DispatchEventAsync` → the handler → Razor's diff → `DomRenderer.Apply` → `OsNet.Ui.Dom` (`4-apps/ui/framework/OsNet.Ui.Components/DomRenderer.cs`).

There is no serialization and no second process or runtime. Measured in the guest (System-UI-Plan U5.6, uidemo): input to presented has a median of about 6 ms, and the first render takes 27 ms.

### 1.2 The engine is already portable

- `OsNet.Ui` (DOM, CSS, style, layout, paint), `OsNet.Ui.Text` (own fonts, shaping and line breaking) and `OsNet.Ui.Components` have no os.net dependency.
- UiTests run them on stock .NET, rendering through `UiOffscreen` on host Vulkan (`4-apps/ui/tests/UiTests/engine/RenderTests.cs`).
- The renderer is Vortice.Vulkan over the system loader, and its shaders are SPIR-V. Both are the same on every OS.

### 1.3 The edges are os.net's

Three things tie a running app to the guest:

- **Presentation:** `UiScreen` → `ScreenPresenter.TryCreate` (`4-apps/common/Vulkan/Presentation.cs`) makes a `VK_KHR_display` plane surface. On a desktop the compositor or window manager owns the display.
  - Only surface creation, and who chooses the swapchain's extent, are display-specific.
  - The swapchain, frames in flight and the present logic are generic.
- **Input:** `UiInput` (`4-apps/ui/framework/OsNet.Ui.App/Hosting.cs`) reads `OsNet.Devices.IInput`. Off os.net it opens nothing (the `FileNotFoundException` path), so a window would ignore input.
- **Stop:** `UiStop` reads `OsNet.Runtime.App.Current.Stopping`, and gets none off os.net.

### 1.4 What Blazor apps use JS interop for has no reachable replacement

The engine can already do most of it:

- `Interaction.Focus(element, visible)`;
- `Interaction.ScrollIntoView(element, start)`;
- `LayoutEngine.BoxOf(element)` (in layout units of 1/64 px, unscrolled; `ScrollState.Offset` gives the scrolls);
- `FormControl`'s value and selection.

None of it is reachable from a component. `Interaction` belongs to the host's `UiInput`, and a component only has `ElementReference`s. Only `DomRenderer.ElementOf` maps one to an element, and components cannot reach the renderer. The stock `ElementReference.FocusAsync()` goes through `IJSRuntime`, which does not exist here.

### 1.5 Smaller gaps

- **Fonts:** `UiHost.DefaultFonts` is `fonts/` beside the app, else `/disk/fonts`. The repo vendors Liberation in `4-apps/ui/engine/fonts`.
- **Clipboard:** `Interaction.Clipboard` is a process-wide string (Interaction-Plan §4.7).
- **HiDPI:** the engine has no device pixel ratio. One CSS px is one device pixel.

### 1.6 The machines

- **This Linux host:**
  - a Wayland session (`WAYLAND_DISPLAY` set, no `DISPLAY`);
  - RADV with `VK_KHR_wayland_surface`;
  - `libwayland-client` and `libxkbcommon` installed;
  - no SDL or GLFW, and no Wayland protocol XML;
  - the .NET 11 SDK with `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 11.0.0.
- **Windows:** there is no Windows machine in reach yet (§7).

## 2. Goal and success criteria

- **One app, three platforms.** `4-apps/ui/apps/UiDemo`, unchanged, runs on:
  - os.net, full screen as today;
  - Linux, in a Wayland window;
  - Windows, in a Win32 window.

  Every tab behaves the same: pointer, wheel, keys with repeat, Tab focus, typing, scrolling, animations, dialogs and toasts.
- **No JS-shaped layer.** Components reach the engine through a typed C# API (focus, scroll, measure, selection, clipboard, frame callbacks, the window), called synchronously on the UI thread. A component that uses it runs unchanged on all three platforms.
- **Desktop behaviour on Linux and Windows:**
  - resize re-lays out;
  - close stops the app cleanly;
  - the cursor follows CSS `cursor`;
  - the window has a title and an app identity;
  - an idle window draws nothing and uses no CPU.

  Later stages add HiDPI, the system clipboard and decorations where the platform does not draw them.
- **os.net is unchanged.** It runs the same `UiHost` loop, and the Venus suite passes as before.
- **Performance:**
  - on Linux and Windows, input to presented and the frame cost stay within the guest's U3 budgets for the kind of change (paint-only ≤ 2 ms, layout ≤ 8 ms on the UI thread);
  - first frame and memory are measured on each platform, and reported against a WebView-based app where one can be measured (§7).
- **Any engine app benefits.** `htmlview`, `razortasks`, `razorsettings` and later the desktop run on each platform without platform code of their own.

## 3. Options considered

### 3.1 Platform layers

- **A. A thin platform layer of our own per OS (recommended).**
  - **os.net:** today's code, moved behind the seam.
  - **Linux:** a Wayland client over `libwayland-client` and `libxkbcommon` by P/Invoke (both MIT, both installed), with `VK_KHR_wayland_surface`.
  - **Windows:** user32 by P/Invoke, with `VK_KHR_win32_surface`. `vulkan-1.dll` ships with GPU drivers.
  - For:
    - no new dependency anywhere;
    - the loop, threading and input timing are ours on every OS;
    - the stack stays .NET down to the OS's own interfaces, which fits the project's own-stack rule (UI-Plan: Vulkan only, own text stack).
  - Against:
    - two new platform layers to write and keep up;
    - on Wayland, client-side key repeat and decorations where the compositor draws none (GNOME).
- **B. SDL3 for Linux and Windows.**
  - For:
    - one layer for both, including key repeat, HiDPI, clipboard, cursors, IME and decorations;
    - zlib-licensed.
  - Against:
    - a native library to ship and keep current;
    - not installed here, so it needs a third-party download, which needs the user's approval;
    - its event loop and threading to fit into `UiHost`;
    - os.net still needs its own layer, so the seam is needed anyway.
- **C. GLFW.** Smaller than SDL3, with weaker text input and IME and the same installation question. No advantage over B.
- **D. X11 on Linux.** Legacy here (no `DISPLAY`), with no modern HiDPI or input. Ruled out.

**Recommendation: A.** The renderer and engine are already ours, and the platform layers are the thin part: window, surface, input and loop. B stays available behind the same seam if a further OS (macOS) arrives before there is time to write a layer for it.

### 3.2 Replacing JS interop for components

- **A. A typed engine API for components (recommended).** An injectable service, per renderer and page, works on the element behind an `ElementReference`:
  - focus, scroll into view, measure;
  - a control's value and selection;
  - the clipboard;
  - a callback before the next frame (the `requestAnimationFrame` equivalent);
  - the window (title, size, close).

  It is synchronous, typed and allocation-aware, with no names or JSON. This is the "no JS-shaped layer" goal.
- **B. An `IJSRuntime` that maps Blazor's own interop calls to the engine.** Stock calls such as `ElementReference.FocusAsync()` would then work unchanged.
  - For: existing component code runs as it is.
  - Against:
    - it keeps the string-named, JSON-shaped interface the goal is to drop;
    - it is coupled to Blazor's internal identifiers, which change between releases.
- **Recommendation: A**, with B as a later, small compatibility shim limited to Blazor's built-in calls (focus first) if real component code needs it. Arbitrary JS interop calls are a non-goal: there is no script.

### 3.3 Where the platform layers live

- **Recommended:** the seam in `OsNet.Ui.App`, and each desktop platform in an assembly of its own, loaded only on its OS. That way os.net's disk image (Makefile `DISK_UI_DLLS`) carries neither, and each OS's P/Invokes stay out of the others' load.
- **Alternative:** all platforms in `OsNet.Ui.App`, guarded by runtime checks. Fewer projects, but every image carries every platform.

## 4. Key design decisions and constraints

- **One loop, three platforms.** `UiHost`'s loop (wait → input → `BeforeFrame` → `Render` → present) stays as it is. The platform supplies:
  - the Vulkan instance and device extensions, and the surface;
  - the swapchain extent (the display's mode, or the window's size);
  - a wait for input with a timeout, delivering input to `Interaction`;
  - the cursor image;
  - the stop token;
  - the clipboard;
  - the window's title and size.

  `RazorHost.Run` and `UiHost.Run` keep their signatures, and apps do not change.
- **The platform is chosen at startup:** os.net when `OsNet.Runtime` is present, else Windows, else Wayland when `WAYLAND_DISPLAY` is set. Anything else gets a clear "no display" exit.
- **`ScreenPresenter` splits** into surface creation (per platform) and the swapchain logic (shared).
- **One UI thread.** Window creation, platform events, Razor's dispatcher, the engine and presentation all stay on it, as today. No platform callback runs app code on another thread.
- **Input goes straight to `Interaction`,** whose API is already platform-neutral (`PointerMove`/`Down`/`Up`/`Leave`, `Wheel`, `KeyDown(key, modifiers, text)`, `KeyUp`). Each platform translates its keys to `UiKey`, modifiers and UTF-32 text. Coalescing of moves stays as `UiInput` does it today.
- **The engine API for components (§3.2):**
  - **Synchronous on the UI thread.** Measuring first brings layout up to date (`DocumentView.EnsureLayout` exists for this). Results are in CSS px and viewport-relative, as `getBoundingClientRect` is, so scroll offsets are applied once, in one place.
  - **Disconnected or removed elements** give a defined empty result, not an exception.
  - **It reaches `Interaction` through the page, not a static,** so several documents in a process (the desktop's panels later, Panels-Plan) stay separate.
- **Resize coalesces:** the newest size is laid out once, at the next frame. Every layout is whole today (S51).
- **Frame pacing:**
  - frames are still drawn only on change;
  - presenting must never block the UI thread while a window is hidden, minimised or zero-sized;
  - the mechanism per platform (FIFO, MAILBOX, frame callbacks) is chosen by measurement.
- **Fonts** come from beside the app first (copied from `4-apps/ui/engine/fonts` at build), so every platform renders the same. System fonts are an open decision.
- **Platform gotchas to handle:**
  - **Wayland:**
    - requests through `wl_proxy_marshal_array_flags` (the per-request helpers are `static inline`, not exported);
    - `wl_interface` tables for xdg-shell and other non-core protocols built in native memory;
    - listeners as `UnmanagedCallersOnly` tables;
    - answering `xdg_wm_base.ping`;
    - client-side key repeat from `repeat_info`;
    - keymaps through xkbcommon (dead keys through its compose tables).
  - **Windows:**
    - per-monitor DPI awareness declared, or Windows stretches the window;
    - `WM_CHAR` gives UTF-16, so surrogate pairs are joined;
    - AltGr arrives as Ctrl+Alt;
    - `WM_MOUSEWHEEL` positions are in screen coordinates;
    - pointer capture while a button is down;
    - `TrackMouseEvent` for leave;
    - the modal size-move loop stops the message loop while the window is dragged, so frames must still come during it;
    - a minimised window has a zero extent and takes no swapchain.
- **Licences:**
  - libwayland and xkbcommon are MIT;
  - user32 and the Vulkan loader are the OS's and drivers';
  - SDL3, if ever used, is zlib.

  All are unconditional (licence rule). Protocol definitions are written from the published protocols, or vendored only with approval.
- **Shipping:** apps are framework-dependent on `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`, as today. Self-contained or trimmed builds are a later decision (§7).

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| X0 | The platform seam in `OsNet.Ui.App`; os.net's platform as today's code behind it; surface creation split from the swapchain; platform choice at startup | Venus suite and UiTests pass unchanged; on the Linux host uidemo exits with "no display" instead of failing inside Vulkan |
| X1 | Linux: the Wayland window and surface (registry, compositor, xdg-shell toplevel, title and app id, configure and resize, close and SIGINT/SIGTERM as the stop, pacing) and its input (pointer with high-resolution wheel, keyboard through xkbcommon with client repeat, cursor shapes) | uidemo runs in a window on this host, all tabs usable; its first frame read back equals the offscreen render at that size; UiTests for key translation from a fixed keymap; idle window presents nothing |
| X2 | Windows: the Win32 window and surface, its message loop as the timed wait, input (mouse, wheel, keys and text), cursor, DPI awareness, resizing including during a drag | uidemo runs in a window on Windows, all tabs usable, resize live; UiTests for the key and text translation (surrogates, AltGr); close stops it cleanly |
| X3 | The engine API for components (§3.2 A): focus, scroll into view, measure, control value and selection, clipboard, next-frame callback, window; uidemo uses it where it now has workarounds | UiTests on stock .NET: each call against known layouts, including scrolled containers and removed elements; one component runs unchanged on all three platforms |
| X4 | Desktop integration: the system clipboard on Linux and Windows; HiDPI (a device pixel ratio in the engine: layout in CSS px, paint and glyphs at device px; Wayland fractional scale, Windows per-monitor DPI); Wayland decorations, server-side where offered, else drawn by the engine with move and resize | Copy and paste with other apps on both OSes; sharp text at 150 % and 200 %; on GNOME and on a compositor with server decorations, a window that moves, resizes and closes |
| X5 | Results: a one-command run per platform; the other engine apps on Linux and Windows; measurements | First frame, input to presented, frame cost, idle CPU and memory on each platform, against the guest's numbers and, where possible, a WebView app with the same components; this plan's results; follow-ups decided with the user |

- **X1 alone** makes uidemo run natively here. X1 and X2 can proceed in either order after X0.
- **X3** depends only on X0, and can run beside them.

**Performance follow-up, out of this plan but decided at X5:**
- S51 (incremental layout);
- partial repaint, splicing display-list partitions (DocumentView's remark);
- partial instance rebuilds.

The bridge is gone. On large pages, the engine's whole-page stages are what a browser still does better.

## 6. Risks and failure modes

- **The seam regresses os.net.** Mitigation: X0 is a pure move, proven by the unchanged Venus suite before any platform code lands.
- **A blocked present freezes the UI thread,** and with it Razor's dispatcher (hidden Wayland windows under FIFO, minimised Windows windows). Mitigation: pacing chosen and tested per platform in X1 and X2, by hiding, covering and minimising.
- **Windows' modal size-move loop.** Without handling, the page freezes while the window is dragged. Mitigation: frames driven from inside it, tested in X2.
- **No Windows machine.** X2 cannot be proven here. Mitigation:
  - the key and text translation is unit-tested on Linux;
  - the run itself needs a Windows machine or VM, or Wine, whose Vulkan forwards to the host's (§7).
- **HiDPI is engine work** (a device pixel ratio through layout, paint and glyph rasterization), the largest item here. Until X4, scaled displays show soft text.
- **GNOME has no server-side decorations,** so its window is bare until X4.
- **Interactive resize cost.** Whole layout per frame (S51) may stutter on large pages. Measured in X1 and X2.
- **Keyboard edge cases:**
  - dead keys and compose;
  - layouts with several groups;
  - IME (`text-input-v3` on Wayland, `WM_IME_*` on Windows), which is out of scope until asked.
- **Testing without a person.** Wayland has no standard input injection, and Windows' `SendInput` needs a desktop session. Automated input proof needs a headless compositor with virtual-input protocols, or a Windows runner, which is third-party software or infrastructure. Until approved, input proof is manual, plus unit tests of the translation.
- **Expectations of Blazor compatibility.** This runs Razor components on our engine. Component libraries built on JS interop, or on CSS the engine lacks (grid, tables, `<select>`, `:not`, `nth-child`), do not run. That gap is engine and CSS work, tracked apart from this plan.
- **API drift between the engine API and Blazor's.** Mitigation: names and shapes follow the DOM's own (focus, `scrollIntoView`, `getBoundingClientRect`) where they fit, so web developers recognise them.

## 7. Open decisions

- **Assemblies:** one per platform (§3.3, recommended) or all in `OsNet.Ui.App`, and their names.
- **Wayland protocol tables:** hand-written from the protocol texts for the few interfaces needed (xdg-shell, decoration, cursor-shape, viewporter, fractional-scale), or generated from vendored XML (needs approval).
- **Windows testing:** a Windows machine, a VM, or Wine on this host (needs installation, so approval), and whether a Windows CI runner is wanted.
- **The engine API's shape:** service names, which calls are methods on an injected service and which are extension methods on `ElementReference`; whether a measure takes a snapshot or reads live.
- **The `IJSRuntime` shim** (§3.2 B): whether, and when.
- **Frame pacing per platform,** by measurement.
- **Fonts:** vendored only, or system fonts as a fallback for missing glyphs (fontconfig on Linux, the system font directory on Windows).
- **How a run is started:** a `make` target per app, a generic launcher, or `dotnet run`.
- **Shipping beyond the repo:** framework-dependent, self-contained, single-file, or trimmed/NativeAOT (Razor's reflection needs care). After X5.
- **The WebView comparison in X5:** which app and host (Blazor Hybrid or a browser), and whether it needs software the user approves.
- **macOS:** Vulkan only through a portability layer (MoltenVK or KosmicKrisp), which tests the "Vulkan only" rule; decided after X5.

## 8. Test intentions

- **Unchanged guest:** the Venus suite and UiTests pass after every stage.
- **Rendering parity:** a page's first frame in a window equals its offscreen render at the same size, on each platform.
- **Lifecycle:**
  - closing the window, SIGINT/SIGTERM on Linux and `WM_CLOSE`/Ctrl+C on Windows stop the loop;
  - the report lines print, and the process exits 0;
  - no display gives a clear exit code and message.
- **Input translation (UiTests, stock .NET):**
  - from fixed keymaps and message sequences, keys give the expected `UiKey`, modifiers and text, including shifted, AltGr, dead-key and surrogate-pair cases;
  - Wayland repeat follows `repeat_info`;
  - wheel deltas give notches.
- **Engine API (UiTests):**
  - focus moves and fires focus and blur;
  - scroll into view works through nested scrollers;
  - measures are viewport-relative after scrolling and correct after a pending change;
  - removed elements give empty results;
  - selection reads and sets;
  - the next-frame callback runs once per frame.
- **Resize:** a burst of size changes gives one layout per frame at the newest size.
- **Idle:** an unchanged page presents no frames, and the process waits in the platform's wait.
- **Measured, per platform:**
  - first frame;
  - input to presented;
  - frame cost by kind of change;
  - allocation per frame;
  - idle CPU;
  - memory after a minute of use.

## 9. Progress

**2026-11-29: X0, X1 and X2 built.**

- **The seam:** `4-apps/ui/platforms/common/OsNet.Ui.Platform`, with the platforms in `OsNet.Ui.Platform.OsNet`, `.Wayland` and `.Win32`.
  - `UiHost.OpenPlatform` chooses among them. os.net is recognised by the AppContext data `OsNet.System`, which its kernel sets, because its framework is linux-x64's.
  - os.net's platform is constructed directly: os.net's reflection cannot construct a type it found by name (Tech-Debt L9). The desktop platforms are loaded by name, so os.net's disk carries neither.
  - `UiSurface` in `OsNet.Ui.Vulkan` holds what differs between the platforms: the instance extensions and the surface creation. The swapchain is shared, and takes its extent from the window when the surface leaves it open.
- **The open decisions taken:**
  - one assembly per platform (§3.3);
  - the Wayland protocol tables hand-written from the published protocols (xdg-shell, cursor-shape-v1, xdg-decoration);
  - a run starts with `make window APP=… ARGS=…`, which is `dotnet run`.
- **Tech-Debt:** X0 closed L2 and L3, and narrowed L1 and L4. What the stages left open is in §9 (W1–W13).
- **Proven on this host (GNOME-like compositor, RADV):**
  - uidemo and htmlview run in a Wayland window;
  - htmlview's first frame read back from the swapchain equals its off-screen render, byte for byte;
  - an idle page presents nothing;
  - UiTests cover the input path through the seam, and the Wayland and Win32 key, text, button and cursor translations.
- **Not yet proven:**
  - input on Wayland by a person;
  - everything on Windows (W1).

  Every other check is pending: HiDPI and the clipboard are X4; measurements are X5.

**2026-11-29: X4's decorations built.**

- **Who draws the frame:** the platform says whether the system draws one (`UiPlatform.DrawsNoFrame`). Wayland asks for server-side decorations through xdg-decoration and draws none only where the compositor declines or does not offer them (GNOME). Win32's frame is the system's, and os.net has none, being full screen.
- **The frame the app draws:** `UiWindowFrame` in `OsNet.Ui.App`. It is portable: a document of its own, with Adwaita's colours, laid out by the engine, and drawn under the page.
  - **Rendering:** the renderer takes the frame as a second display list, and a push-constant origin places the page inside it. The shaders work in each list's coordinates.
  - **Input:** the frame is the input sink. It keeps the title bar, buttons and edges, and passes the rest to the page, moved to the page's coordinates. A press in the page keeps the pointer for the page until it is released.
  - **Shadow and resizing:** a floating window has a 14 px shadow outside its geometry, which is where its edges are grabbed. This needs a premultiplied-alpha swapchain; where there is none, the edges are grabbed inside the window instead.
  - **Window controls through the seam:** move, resize, minimise, maximise, the window menu, the geometry and the minimum size. On Wayland these are `xdg_toplevel` and `xdg_surface` requests, named by the press's serial.
- **Proven:**
  - htmlview and uidemo run in the frame on this host;
  - the frame read back from the swapchain shows the title, buttons and outline;
  - unit tests cover the layout (floating and maximised), page input in page coordinates, move, double-click maximise, the window menu, the edges and corners, and the three buttons.
- **Not yet proven:** the frame by hand on a compositor (W3).
- **Tech-Debt:** W3 now tracks that check. W14–W17 hold the frame's approximations and an engine flex bug the frame found.

**2026-11-29: shipping and the startup check.**

- **Shipping:** `make release APP=…` builds one framework-dependent zip for Linux and Windows. It has no debug symbols, includes the app's README and the fonts' licence, and is named by date and commit. This answers §7's shipping question for now; self-contained and NativeAOT builds stay open.
- **The startup check:** `UiSystemCheck` runs before a desktop app opens its window, and os.net skips it. It checks:
  - the platform's own needs (`UiPlatform.Check`): on Wayland, the session's socket, `libwayland-client` and `libxkbcommon`;
  - the fonts;
  - Vulkan (`VulkanSupport.Probe`): the loader and its version, the surface's instance extensions, and a GPU with Vulkan 1.1 (1.3 before Android 10 support, below), a graphics queue, and a swapchain.

  What is missing is printed with how to get it: the install command for the Linux distribution, read from /etc/os-release (Fedora, Debian and Ubuntu, Arch, openSUSE), or the GPU maker's driver on Windows. A software-only GPU is a warning. `OSNET_UI_CHECK=1` prints everything found as well.
- **macOS, a future possibility.** It is not started; these findings are kept for when it is:
  - **The window:** a Cocoa platform through the Objective-C runtime (`objc_msgSend` by P/Invoke): an `NSWindow` whose content view is backed by a `CAMetalLayer`. The system draws the frame, so `UiWindowFrame` is not needed.
  - **Vulkan:** through MoltenVK (Apache-2.0), either installed system-wide (LunarG's Vulkan SDK, or Homebrew's `molten-vk` and `vulkan-loader`, which are in `/opt/homebrew/lib` on Apple Silicon and must be searched explicitly) or bundled with the app. The plan is to use the system's if found, else the bundled one.
  - **Vortice 3.4 already has what it needs:** `vkCreateMetalSurfaceEXT`, the `EnumeratePortabilityKHR` instance flag, and the macOS library names (`libvulkan.1.dylib`, `libMoltenVK.dylib`). The device must also enable `VK_KHR_portability_subset`.
  - **A gotcha:** `vkInitialize` succeeds for a library that is not there, so the loader must be probed first, as `VulkanSupport` does.
  - **Testing** needs a Mac, as Windows needs a Windows machine.

**2026-11-29: X11.**

- **The platform:** `OsNet.Ui.Platform.X11`, through libxcb alone. The window manager draws the frame, and Vulkan presents through `VK_KHR_xcb_surface`.
  - **Keys:** read through the core keyboard mapping, so no XKB extension or `libxkbcommon-x11` is needed. The mapping gives two levels per group; the second layout (state bits 13-14) and AltGr's level 3 are handled. `libxkbcommon` only turns keysyms into text.
  - **Auto-repeat:** the server's repeat (a release and a press at the same time) is folded into repeated presses.
  - **Cursors:** from the core cursor font.
  - **Close:** `WM_DELETE_WINDOW`.
- **The keysym table** (keys and text) moved into the seam assembly (`Keysyms`), where Wayland and X11 share it.
- **The platform choice on Linux:** Wayland when `WAYLAND_DISPLAY` is set, else X11 when `DISPLAY` is set. `OSNET_UI_PLATFORM` names one instead, so X11 can be tried under a Wayland session's XWayland.
- **The startup check** adds libxcb and whether the X server can be reached.
- **Proven:**
  - libxcb loads, and the check runs;
  - an unreachable server is reported with its fix;
  - unit tests cover the key rules (groups, levels, Caps Lock, Num Lock), the buttons, the modifiers and the cursors.
- **Not proven:** a window. This sandbox has no X server (no Xwayland or Xvfb), so X11 is tested by hand (W20).

**2026-11-29: Android, minimal.**

- **One APK per app:** `make android APP=UiDemo` packs the app's project into `build/release/<app>-<date>-<commit>.apk` (`net.osnet.<app>`), through `4-apps/ui/platforms/android/AndroidHost`: an activity that shows the app full screen and runs its entry point on a thread of its own. The app's project is unchanged; on Android it is a library on the Razor packages, since Android has no Microsoft.AspNetCore.App.
  - **Size: 3.6 MB** (arm64), NativeAOT since 2026-11-29: one 6.7 MB library (2.9 MB compressed) of only the code the app uses, with no runtime, JIT or IL beside it, and nothing compiled while the app runs. The fonts are the other 0.6 MB.
    - **Fonts per app:** the app's project names the faces it uses in `OsNetFonts` (uidemo: no italics, −0.43 MB); without it, all are packed. A missing italic falls back to the upright face.
    - **Release switches,** overridable per build: `InvariantGlobalization` (−0.09 MB; formats are the invariant culture's, whatever the phone's language) and `StackTraceSupport` off (−0.25 MB; a crash in the log shows addresses, not method names). `OptimizationPreference=Size` was measured at −0.03 MB for slower code, and is not used.
    - Before that, CoreCLR made it 11.2 MB: the runtime and JIT (3.5 MB), ReadyToRun code for every assembly (4.0 MB) and their IL (1.8 MB). Without ReadyToRun it was 7.2 MB, but then the app compiled as it ran, 0.6–0.8 s of JIT at first.
    - **Trimmed whole:** the host makes the Android platform itself (`UiHost.PlatformFactory`) and turns off the feature switch `OsNet.Ui.App.FindsPlatform`, so the search by name, os.net's platform and the desktop platforms are trimmed away. The app's assembly is rooted whole, as the host loads it by name.
    - **Trim warnings** fail the build one by one, except Microsoft.AspNetCore.Components', which reads component types back through `GetType()`. That is safe while every component is made through an annotated generic (`OpenComponent<T>`, `DomRenderer.AddComponentAsync<T>`), so its warnings are folded into one summary and silenced.
    - **Proven** on the desktop: uidemo published NativeAOT for linux-x64 the same way renders, presents (first frame 59 ms after the process started) and answers clicks, bindings, tabs and typing.
  - **A runner first:** one APK that ran any app's release zip, with nothing per app, was built and dropped the same day. It had to carry the whole class library untrimmed, 74 MB with arm64 and x86_64, and Google Play does not take an APK that runs downloaded code.
- **The platform:** `OsNet.Ui.Platform.Android`, a `SurfaceView` presented through `VK_KHR_android_surface` (`ANativeWindow` from libandroid). Its buffer is in CSS pixels, scaled up by the compositor until the engine has a device pixel ratio (W4). `TouchGestures`, in the seam, turns one finger into the mouse: a tap clicks, a drag scrolls.
- **Engine changes:**
  - the renderer draws in `R8G8B8A8` on Android, which its compatibility definition requires of swapchains (`B8G8R8A8` elsewhere);
  - the swapchain falls back to `INHERIT` composite alpha;
  - `UiHost.AppDirectory`: the fonts are assets, copied to the app's files directory, not beside the app.
- **Tools:** the `android` workload (user-local, in `~/.dotnet`) and the Android SDK, in dev-toolbox.

**2026-11-29: Android 10, and Vulkan 1.1 as the floor.**

- **Why:** the APK asked for Android 11 (API 30), so Android 10 refused to install it ("There was a problem parsing the package"). Below that sat the renderer's Vulkan 1.3, which Android 10 phones' drivers rarely have (1.1 is what they ship).
- **The rule:** Vulkan 1.1 is the floor the renderer must draw on; anything newer is used where the device has it and it is worth having. Older devices are a lower priority than os.net and current systems: a fallback goes in only when it costs little code and changes nothing for them.
- **What changed:** the renderer used only two 1.3 features, both for convenience rather than speed. `Gpu.Vulkan13` says whether the device has them, and the renderer chooses at startup:
  - **Dynamic rendering**, else one `VkRenderPass` (one colour attachment, cleared and stored) with a framebuffer per frame. A tiling GPU gets the same load and store either way. os.net's front end has no render passes (S38), so its path had to stay.
  - **synchronization2**, else `vkCmdPipelineBarrier` with the stages and accesses widened to 1.1's (`Barriers`).
  - The UI's shaders are compiled for Vulkan 1.1 (SPIR-V 1.3; `ShadersTargetEnv`); the samples' stay at 1.2 and need 1.3.
  - The startup check asks for 1.1.
- **On 1.3 nothing changed** but the shaders' SPIR-V version. A test draws every reference page through both paths on lavapipe and requires the same pixels, and the validation layer reports nothing on either.
- **The APK** asks for Android 10 (API 29). Its three Android 11 calls are guarded: the display (the window manager's instead), the insets (the system window's and the cutout's), and the refresh-rate request (none: the system's rate stays).
- **Not proven:** a phone with Android 10 or Vulkan 1.1 (W22).
- **Proven:** the APK builds; unit tests cover the touch rules; the desktop runs as before.
- **Not proven:** a run. There is no emulator or phone here (W22).

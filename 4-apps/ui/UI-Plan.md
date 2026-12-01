# UI plan: an HTML/CSS user interface in IL

os.net's own user interface, written in .NET from the parser to the GPU:

- an engine that lays out HTML and CSS and draws it with Vulkan;
- input from mice and keyboards;
- control logic in .NET, not script;
- the OS's own interface on top of them;
- last, a web browser that reuses the engine.

**The engine is Blazor Native** (2026-11-29): U1–U4's engine, its Razor renderer, the desktop and Android platforms, the samples, the engine's design (this plan's former §3.1–§3.4, §3.6, §4.1–§4.3, §4.5–§4.6, now its Design.md) and their plans (UI-Engine-Plan, Interaction-Plan, Components-Plan, Cross-Platform-Plan) moved to a project of their own, which os.net consumes as packages ([4-apps/ui/README.md](README.md)). os.net keeps this plan, its platform, the system UI (U5) and the browser (U6).

This is the goal for os.net's UI as a whole. GPU-Plan.md's "no UI toolkit" applied only to the GPU driver work. OS-Plan §1 no longer lists "a GUI" among the non-goals. The line now reads "a window system or compositor", this plan's own not-goal.

**The phases, in order:**

| | Phase | In scope | Out of scope |
|---|---|---|---|
| U1 | Static HTML on screen | HTML and CSS read from disk, styled, laid out and drawn full screen | input, script, network |
| U2 | Mouse and keyboard in the OS | input devices as host drivers; key and pointer events as a port | the UI's use of them |
| U3 | Interactive HTML without script | everything static HTML and CSS do on their own: hover and focus, links, scrolling, forms, CSS transitions and animations | script, network |
| U4 | .NET control logic | components in C# that build and update the document and handle its events | script, network |
| U5 | Basic OS interface | the system UI: launcher, running apps, a terminal, status, settings; later, apps contributing their own UI | a window system, isolated apps |
| U6 | Web browser | spec HTML parsing, JavaScript, HTTP and TLS, web content | — |

Each phase is demonstrable on its own and ends with a result section, as GPU-Plan's milestones do. U1 is detailed in Blazor Native's UI-Engine-Plan.md, which also fixes the engine's structure for the later phases.

## 1. Starting point

**Display.**

- `IScreen` lends the screen to one app at a time (`3-system/common/OsNet.Abstractions/IScreen.cs`); apps get it through DI (`3-system/host/OsNet.Host/apps/AppManager.cs`). A Vulkan swapchain presents through the same lease (GPU-Plan D52).
- The Vulkan front end (`3-system/graphics/OsNet.Vulkan`, GPU-Plan V3–V5) runs unmodified Vortice code. It covers compute, graphics with dynamic rendering, and a FIFO or MAILBOX B8G8R8A8 swapchain on the leased screen.
  - On the app's thread a frame costs about 0.1 ms in all (record, submit, present), and nothing is allocated per frame (V4).
  - A frame presented to an idle swapchain is shown about 2 ms after its present; MAILBOX shows the newest frame about 2 ms after it at the refresh rate. A continuous FIFO app sees its frames 33 ms late: two queue, paced by the front end's own 60 Hz timer, because virtio-gpu reports no vertical blank (S41).
  - Samplers and image descriptors since S38. Every create call is a synchronous round trip of about 0.05–0.1 ms, and every host-visible allocation is a blob of its own (S39; measured as minor, so the renderer suballocates its own buffers).
  - Shaders are compiled to SPIR-V on the build host (`4-apps/common/Vulkan/Shaders.targets`). The guest has no shader compiler, so a renderer needs a fixed set of shaders.
  - While the host's GPU is busy, every Venus number moves with it (V5; T17).
- On the hardware track, graphics shaders come late (GPU-Plan G7). Until then the AMD backend cannot run a Vulkan renderer.
- The host has lavapipe, Mesa's CPU Vulkan driver (Vulkan 1.4), next to RADV. Vortice code runs natively on the host (`dotnet build -t:GpuReference`).

**Text.** The only font is Terminus, a PSF bitmap font (`common/third_party/fonts/terminus`, `3-system/common/OsNet.Drivers/Display/PsfFont.cs`). Globalization runs in invariant mode (OS-Plan §1), so the BCL brings no Unicode line-breaking, bidi or segmentation data. `System.IO.Compression`'s native shim is not implemented, so neither inflate (PNG) nor Brotli (WOFF2) works in the guest.

**Input.** A PS/2 keyboard driver in the nucleus (`1-boot/devices/legacy/Ps2Keyboard.cs`) turns scan codes into characters for the console's line editor (Keyboard-Input-Path.md). It produces no key events, drops extended keys (arrows), and has known gaps. There is no pointer device. virtio-gpu's cursor works (V1).

**Runtime.** What the engine's code costs here, from Runtime-Perf-Plan.md §8–§12 under KVM:

- Sealed and exact calls, arithmetic, spans and vectorised paths run at about stock .NET's speed. AVX-512 is on (S3).
- Monomorphic interface and virtual calls cost 4.8–7.7 ns against 0.2–0.3 ns on stock, and delegates 7 ns against 0.2 ns. LINQ is about 20 times as slow. This lasts until guarded devirtualisation (S5).
- Allocation is as fast as stock (3.6 against 3.4 ns). Young collections pause for 0.3–0.9 ms at the median and up to about 8 ms; a full collection pauses for 23–57 ms, which is two to three frames at 60 Hz.
- There is no `Reflection.Emit` (OS-Plan §1). Code with a fallback that interprets runs that fallback.
- A large library compiles on first use. P8's code cache makes later boots warm.

**App model.** Apps are trusted and share objects (OS-Plan D34). Isolated apps (P9) are optional and not designed for. ASP.NET Core runs (P1), and its shared framework, `Microsoft.AspNetCore.Components` included, is on the data disk (`Makefile`, `DISK_ASPNET_LIST`).

## 2. Goal and success criteria

**The goal:** os.net shows its user interface as HTML and CSS, laid out by a managed engine, drawn through the Vulkan front end, driven by managed code, with no native code and no script in the OS's own UI.

**Criteria, by phase:**

- **U1:** a page with text in several fonts and sizes, boxes with borders, backgrounds and rounded corners, images and a flex layout appears full screen. It matches a reference rendered by a mainstream browser engine on the host, within a stated tolerance. A resized QEMU window lays the page out again. A static page costs no GPU work and no CPU time once shown.
- **U2:** keyboards and mice in QEMU deliver key events (with modifiers, extended keys and a keyboard layout) and pointer events (motion, buttons, wheel) to the app holding the screen. The console keeps working.
- **U3:** hover and focus styles, keyboard focus traversal, links within a document set, scrolling of overflowing boxes, form controls with their native behaviour, and CSS transitions and animations all work without a line of app code. Interaction runs at the display's frame rate on Venus, and input reaches the screen without the FIFO's two queued frames.
- **U4:** an app written in C# builds and updates its UI as HTML elements and handles their events, with no script anywhere.
- **U5:** os.net boots into a graphical interface that starts and stops apps, shows what runs, hosts a terminal and shows system status. The text console remains for recovery.
- **U6:** a browser app shows ordinary web pages over HTTPS, runs their JavaScript, and reuses the engine of U1–U3.

**Throughout:**

- **IL only.** Everything that runs on the CPU is IL.
- **Vulkan is the platform.** The UI draws only through the Vulkan front end, on whatever backend it has: Venus now, the native AMD backend from G7. Without a working Vulkan device the text console is the interface. There is no CPU or software fallback renderer (Blazor Native's Tech-Debt S42).
- **No work when nothing changes,** and no allocations per frame once warm (GPU-Plan §4.5a). Style, layout and display-list building run on change, never every frame.
- **Engine logic tested on stock .NET** (OS-Plan principle 8), the Vulkan backend included, through lavapipe on the host.

**Not goals:** a window system or compositor (one full-screen document), a fallback renderer without Vulkan, conformance to the full web platform before U6, accessibility trees and screen readers (later), right-to-left and complex-script UI before a phase needs it (§3.3), printing.

## 3. Options considered

### 3.1–3.4 The engine, its packages, text and rendering

Moved with the engine to Blazor Native's `docs/Design.md` §2.1–§2.4 (2026-11-29). The outcome: a managed engine of our own, text included, since no managed shaping package meets OS-Plan §5.4's licence rule; Vulkan as the only renderer, with no CPU fallback (Blazor Native's Tech-Debt S42).

### 3.5 Input devices (U2)

- **virtio-input** (keyboard, mouse, tablet): the natural first target. It runs over the existing virtio transport, and the tablet gives absolute positions that track QEMU's window without grabbing the host pointer.
- **PS/2 mouse** beside the existing keyboard: cheap, and it covers firmware-emulated legacy hardware.
- **USB HID through xHCI:** what real hardware needs. It is a large driver stack, so it comes when bare metal does (OS-Plan "Later").
- **The PS/2 keyboard** moves out of the nucleus into the host as a driver (OS-Plan §3.5), and its known gaps are fixed on the way (Keyboard-Input-Path.md).
- **Recommendation:** virtio-input first, the PS/2 keyboard moved to the host and producing key events, a PS/2 mouse after them; USB later.

### 3.6 Control logic (U4)

Moved to Blazor Native's `docs/Design.md` §2.5. Decided (user, 2026-11-29): Razor components layered on the engine's direct C# API.

### 3.7 The browser (U6)

- **Reused:** the DOM, style, layout, text and rendering of U1–U3, and U2's input.
- **Added:**
  - a spec HTML5 parser feeding our DOM (AngleSharp's tree builder, adapted, or our own);
  - a JavaScript engine: Jint (BSD-2, a managed interpreter) or a JIT of our own that compiles to IL;
  - DOM bindings generated from WebIDL;
  - HTTP over the OS's network stack, and TLS, which os.net lacks (README: System.Security.Cryptography's Unix PAL is OpenSSL, so it needs a managed or ported provider);
  - web compatibility in CSS well beyond U3's subset.
- **Web content is untrusted.** The engine's code, and the boundary between content and the browser, need a security review that the OS's own UI does not. Whether P9's isolation joins in is U6's decision.

## 4. Key design decisions and constraints

### 4.1–4.3 Layers, performance rules, rendering on Vulkan

Moved to Blazor Native's `docs/Design.md` §3.1–§3.3.

### 4.4 The engine runs as one app

- U1–U4 run the engine as one app holding the screen lease, started from the shell (for example a `run` of an HTML viewer with a document path).
- One UI thread owns the document, style, layout and paint. Shaping and rendering may use other threads, as long as the document is never shared mutably.
- A mode change (a resized window) is a relayout, not a restart.
- How several apps contribute to one document is U5's subject, and comes after the OS interface works as one app.

### 4.5–4.6 The CSS subset; strict markup

Moved to Blazor Native's `docs/Design.md` §3.4–§3.5. U6 brings the spec parser for the web beside the strict one; both feed the same DOM.

### 4.7 Input as a port (U2)

- Input drivers are host services, like virtio-net. The nucleus keeps nothing that the host can do (OS-Plan §3.1).
- Events are keys (physical code, logical key, modifiers, repeat, text) and pointers (position, buttons, wheel). Translation by keyboard layout is a service of its own.
- Events go to the app holding the screen; the console keeps its line editor over the same port when no app holds it.
- The pointer is drawn with virtio-gpu's cursor where the display has one, and by the engine otherwise.

## 5. Phases

| | Phase | Shows | Gate |
|---|---|---|---|
| U1 | Static HTML | (Blazor Native's UI-Engine-Plan.md; spike done; the front-end stages S38, S39 and S41 first) Liberation fonts in Blazor Native's `engine/fonts`; the document, style, layout (block, inline, text, flex) and paint layers; the Vulkan renderer with render on change and a glyph atlas; a viewer app showing a document from disk full screen; relayout on mode change; host references | S38 (samplers, sampled images), S39 (suballocation), S41 (show when ready) |
| U2 | Mouse and keyboard ([Input-Plan.md](../../3-system/input/Input-Plan.md)) | virtio-input keyboard, mouse and tablet; the PS/2 keyboard with extended keys; the input port; keyboard layouts; the console over the port; a PS/2 mouse | — (independent of U1) |
| U3 | Interactive HTML (Blazor Native's Interaction-Plan.md) | hit testing, hover and focus, focus traversal, links between documents on disk, scrolling, form controls with default behaviour, text selection and editing in inputs, CSS transitions and animations; damage-limited redraw, cached layers, mailbox presentation for motion | U1, U2 |
| U4 | .NET control logic (Blazor Native's Components-Plan.md) | the engine's C# DOM API; the chosen authoring model (§3.6) over it; event handlers in C#; sample apps | U3 |
| U5 | OS interface | the system UI as an app started at boot: launcher, running apps (`IAppManager`), a terminal control, status, settings; the text console for recovery and wherever Vulkan does not work; then apps contributing their own UI to the document | U4 |
| U6 | Web browser | spec HTML parser, JavaScript engine, WebIDL bindings, HTTP and TLS, web-compatible CSS; a browser app on the engine | U3 (engine), U5 (to live in the OS interface); TLS |

U1's engine layers up to the display list do not need the front-end items, so they start at once while S38, S39 and S41 are done in parallel. U2 runs in parallel with U1. U6's TLS and JavaScript engine can start any time after U1, since they do not touch the engine.

## 6. Risks and failure modes

- **No UI without Vulkan.** On the native AMD backend before G7, and on machines without a supported GPU, the text console is all there is. Accepted; a fallback renderer is Blazor Native's S42.
- **Front-end prerequisites.** S38, S39 and S41 gate U1's renderer. If they slip, U1's engine layers still progress and are tested on lavapipe on the host.
- **Host GPU load.** Venus frame times move with the host's GPU load (T17). Mitigation: judge timings only on a quiet host, as the GPU baselines do.
- **Input in QEMU.** The tablet's absolute coordinates depend on the display backend (GTK, VNC, egl-headless). Mitigation: test each display backend the harness uses.
- **Licences.** Every dependency and ported source is checked against OS-Plan §5.4's rule before it is used; a package whose terms change is replaced behind its port.
- **The engine's own risks** (CSS scope, collections during motion, interface-heavy code, text quality, reference differences) are in Blazor Native's `docs/Design.md` §5.
- **The browser's scale.** U6 is far larger than U1–U5 together. JavaScript engines, the web's CSS and TLS are each a project. It stays last, and its pieces are separate decisions.

## 7. Test intentions

**On stock .NET:** the engine's, in Blazor Native (`dotnet build -t:Kernel` there; Blazor Native's `docs/Design.md` §6).

**In the guest (`dotnet build -t:VenusTest`):**

- the viewer shows reference pages, read back through QEMU's VNC server as the GPU harness does (OS-Plan D53), and compared with references;
- a window resize relays the page out;
- an idle page submits and presents nothing;
- input drivers deliver the events QEMU's monitor injects (U2);
- interaction does not allocate per frame once warm, runs at the display's rate on Venus, and shows input without queued frames (U3);
- a lost device returns the screen to the console;
- the OS interface boots, starts and stops an app, and returns to the console for recovery (U5).

**Measured and recorded:** time to first frame for a reference page (cold and warm), restyle and relayout after a hover change, input to shown, and frame times under scrolling. These join the GPU baselines' pattern: judged on a quiet host only.

## 8. Open decisions

- **OS-Plan placement:** record the decisions (D64 onwards), and decide whether U1–U6 are phases after P9 or a parallel track like the GPU plan. The tracks are ranked against OS-Plan §8's purpose decision (12). The non-goal is replaced.
- **The engine's questions** (fonts, image formats, glyph rasterising, threads) are in Blazor Native's `docs/Design.md` §7; references (Chromium) and the authoring model (Razor on the direct API) are decided.
- **Input:** whether the PS/2 mouse is in U2 or waits; when USB HID through xHCI starts.
- **Contributions to the OS interface (U5):** decided (user, 2026-11-29): panels through exports, trusted apps first, planned in Panels-Plan.md (System-UI-Plan U5.7). P9's isolated apps stay out of scope unless U6 asks for them.
- **The browser (U6):** the JavaScript engine (Jint, or our own compiling to IL), the HTML5 parser (adapted from AngleSharp, or our own), the TLS provider, and whether web content runs isolated.

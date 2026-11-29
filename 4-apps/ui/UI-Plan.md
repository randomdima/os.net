# UI plan: an HTML/CSS user interface in IL

os.net's own user interface, written in .NET from the parser to the GPU:

- an engine that lays out HTML and CSS and draws it with Vulkan;
- input from mice and keyboards;
- control logic in .NET, not script;
- the OS's own interface on top of them;
- last, a web browser that reuses the engine.

**The engine is Native Blazor** (2026-11-29): U1–U4's engine, its Razor renderer, the desktop and Android platforms, the samples and their plans (UI-Engine-Plan, Interaction-Plan, Components-Plan, Cross-Platform-Plan) moved to a project of their own, which os.net consumes as packages ([4-apps/ui/README.md](README.md)). os.net keeps this plan, its platform, the system UI (U5) and the browser (U6).

This is the goal for os.net's UI as a whole. GPU-Plan.md's "no UI toolkit" applied only to the GPU driver work. OS-Plan §1 still lists "a GUI" among the non-goals; this plan replaces that line (§8).

**The phases, in order:**

| | Phase | In scope | Out of scope |
|---|---|---|---|
| U1 | Static HTML on screen | HTML and CSS read from disk, styled, laid out and drawn full screen | input, script, network |
| U2 | Mouse and keyboard in the OS | input devices as host drivers; key and pointer events as a port | the UI's use of them |
| U3 | Interactive HTML without script | everything static HTML and CSS do on their own: hover and focus, links, scrolling, forms, CSS transitions and animations | script, network |
| U4 | .NET control logic | components in C# that build and update the document and handle its events | script, network |
| U5 | Basic OS interface | the system UI: launcher, running apps, a terminal, status, settings; later, apps contributing their own UI | a window system, isolated apps |
| U6 | Web browser | spec HTML parsing, JavaScript, HTTP and TLS, web content | — |

Each phase is demonstrable on its own and ends with a result section, as GPU-Plan's milestones do. U1 is detailed in Native Blazor's UI-Engine-Plan.md, which also fixes the engine's structure for the later phases.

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
- The host has lavapipe, Mesa's CPU Vulkan driver (Vulkan 1.4), next to RADV. Vortice code runs natively on the host (`make gpu-reference`).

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
- **Vulkan is the platform.** The UI draws only through the Vulkan front end, on whatever backend it has: Venus now, the native AMD backend from G7. Without a working Vulkan device the text console is the interface. There is no CPU or software fallback renderer (Tech-Debt S42).
- **No work when nothing changes,** and no allocations per frame once warm (GPU-Plan §4.5a). Style, layout and display-list building run on change, never every frame.
- **Engine logic tested on stock .NET** (OS-Plan principle 8), the Vulkan backend included, through lavapipe on the host.

**Not goals:** a window system or compositor (one full-screen document), a fallback renderer without Vulkan, conformance to the full web platform before U6, accessibility trees and screen readers (later), right-to-left and complex-script UI before a phase needs it (§3.3), printing.

## 3. Options considered

### 3.1 The engine: native, or managed

- **Existing native engines** (Chromium, WebKit, Servo, Ultralight, litehtml, Sciter): rejected. They break "IL only" and need POSIX, GL or both.
- **A managed engine, assembled from packages and our own code.** Chosen. The split by layer follows.

### 3.2 Which layers to take from packages

| Layer | Option | How it works | Fit here | Choice |
|---|---|---|---|---|
| HTML parsing and DOM | AngleSharp (MIT) | Spec HTML5 tokenizer and tree builder with full error recovery; a W3C DOM behind interfaces, an object per node, events | Every DOM access is an interface call (§1); a large footprint per node; error recovery is unneeded for markup we write | Not in the engine. A host-side test oracle; a candidate parser for U6 |
| CSS | AngleSharp.Css (MIT) | Spec CSS parsing into a CSSOM of boxed, untyped values; computed styles by matching elements against the sheets | Cost grows with elements × rules and allocates per value, which restyling on every hover cannot afford | Our own; AngleSharp.Css as an oracle |
| Layout | HTML-Renderer and its PeachPDF fork (BSD-3) | A CSS 2.1 subset (block, inline, float, table) over a drawing adapter; properties kept as strings and parsed during layout; text measured word by word; not incremental; no flex or grid | Not a base for a modern, incremental engine | Our own. HTML-Renderer is a reference for CSS 2.1 edge cases. Taffy (Rust, MIT) is a reference for flex and grid; its algorithms port directly, and its tests are generated from fixtures rendered in Chrome |
| Fonts, shaping, bidi, line breaking | SixLabors.Fonts (Six Labors Split License) | Managed OpenType with GSUB/GPOS shaping, Unicode data, outlines | Its licence is conditional and 3.x needs a licence key: excluded by OS-Plan §5.4 | Not used |
| | StbTrueTypeSharp (MIT; a C# port of stb_truetype, public domain or MIT) | TrueType parsing, glyph lookup, metrics, `kern` and GPOS pair kerning, outlines, an anti-aliasing rasteriser; no GSUB | Latin UI text needs no more; pointer-based ported C | A candidate for U1, behind the text port, or a reference for our own reader |
| | Typography (LayoutFarm, MIT; sources only, no maintained package) | Managed OpenType reader, partial GSUB/GPOS | Licence of every file to be checked | A reference, or sources to port |
| | HarfBuzz and HarfRust (MIT) | The reference shaping engine and its Rust port | Native or Rust; too large to port for U1 | The reference for complex-script shaping later |
| Image decoding | Our own (ImageSharp's split licence is excluded) | — | PNG needs only inflate, which the guest lacks (§1); JPEG is larger | Open (§8) |

**Why so much of our own:** the parts that decide performance are style matching, the cascade, the computed-style layout and incremental layout. Packages model them as interface-based or boxed object graphs, which run worst on os.net today. Text is ours too: no managed shaping package meets OS-Plan §5.4's licence rule. U1 needs Latin shaping only (kerning, simple ligatures), with Unicode data generated from the Unicode Character Database. Complex scripts come later, ported from HarfBuzz or HarfRust (MIT).

**Rough size of our own parts:** a strict markup parser and the DOM are small. CSS parsing, selector matching and the cascade are medium. Layout (block, inline, flex, then grid, incremental) is large. The display list and the Vulkan renderer are medium.

**Measured by the spike** (Native Blazor's `tests/spikes/u1-html`, in the guest under KVM):

- A prototype written to §4.2's rules styles a page of 2,852 elements in 1.08 ms, within 1.1–1.3 times stock .NET.
- AngleSharp.Css takes 52.7 ms through its best API and 1.05 s through `GetComputedStyle`, at 2.6 times stock.
- SixLabors.Fonts 3.x shapes 10,000 characters in 1.76 ms, but it is excluded by its licence (OS-Plan §5.4); its first call also costs 1.8 s in the guest.

The split above stands, with text moved to our own code.

### 3.3 Text

- **Shaping, Unicode algorithms and glyph rasterising are ours.** Each glyph is rasterised once on the CPU, by size and subpixel position, into a coverage atlas that the GPU samples. That is preparation of data, not rendering of frames, and a compute shader may take it over later.
- **Fonts:** Liberation Sans (Regular, Bold, Italic) and Liberation Mono (Regular), OFL-1.1 with TrueType outlines, in `4-apps/ui/engine/fonts/` with notices. That is the minimum: more families and scripts are added later as files.
- **Our own shaper** covers Latin first (kerning, ligatures). Complex-script shaping is HarfBuzz-sized: it comes later, ported from HarfBuzz or HarfRust (MIT), not written from scratch.
- **Unicode data** (line-break, bidi and script classes) is generated at build time from the Unicode Character Database (Unicode License v3), since invariant globalization brings none.

### 3.4 Rendering

- **A. The CPU, into the leased screen's rows.**
  - For: works on every display; about 3 ms from present to shown; testable without a GPU.
  - Against: CPU cost grows with resolution and motion: full-screen animation at 1440p or 4K would take whole cores. It is what other systems fall back to, not their main path.
- **B. Vulkan, through the front end and Vortice. Chosen, as the only renderer.**
  - For: little CPU per frame; smooth at high resolution; effects (shadows, blur, transforms, layers) are natural. The UI becomes the front end's largest client.
  - The CPU path's advantages are matched by design (§4.3): no work when nothing changes, frames shown when ready instead of queued, a retained GPU scene, damage tracking, and tests on lavapipe.
  - Against: needs S38, S39 and S41 first; no UI on the native AMD backend before G7; Venus frame times move with the host's GPU load.
- **C. A compute rasteriser in the style of Vello** (Apache/MIT).
  - For: the best vector quality; compute is the front end's most mature path.
  - Against: about 10–15 dispatches per frame, roughly 1.5–2 ms through Venus; atomics and subgroups make it the hardest input for the managed shader compiler. Kept as a later option inside B if vector-heavy content needs it.
- **Fallbacks, rejected for now:**
  - **A CPU backend for the display list** (C# twins of the shaders, about 1–1.5k lines): a second implementation of every paint rule, kept in step forever. Low-priority tech debt (S42).
  - **A software Vulkan backend under `IGpuBackend`:** it would have to execute every Vulkan structure and compile SPIR-V to IL, which is much larger (a GPU-Plan question, not a UI one).
  - **GPU paths other than Vulkan** (virgl, a DRM native context, display planes, SDMA): none removes what limits the Vulkan path today, which is Venus and presentation, not the API. Display planes remain a possible compositing aid after G9.

### 3.5 Input devices (U2)

- **virtio-input** (keyboard, mouse, tablet): the natural first target. It runs over the existing virtio transport, and the tablet gives absolute positions that track QEMU's window without grabbing the host pointer.
- **PS/2 mouse** beside the existing keyboard: cheap, and it covers firmware-emulated legacy hardware.
- **USB HID through xHCI:** what real hardware needs. It is a large driver stack, so it comes when bare metal does (OS-Plan "Later").
- **The PS/2 keyboard** moves out of the nucleus into the host as a driver (OS-Plan §3.5), and its known gaps are fixed on the way (Keyboard-Input-Path.md).
- **Recommendation:** virtio-input first, the PS/2 keyboard moved to the host and producing key events, a PS/2 mouse after them; USB later.

### 3.6 Control logic (U4)

- **Razor components (`Microsoft.AspNetCore.Components`) with a custom renderer.**
  - How it works: Razor compiles to C# at build time. Components write render-tree frames into pooled arrays, the renderer diffs them into batches of edits, and an abstract `Renderer` subclass applies the edits to its target. Events go back through the renderer's dispatch. BlazorWebView and bUnit are existing non-browser targets.
  - For: official source (OS-Plan §3.13's rule), already on the disk, struct-based and pooled on its hot path, with error boundaries, DI integration and CSS isolation. Reflection runs only when a component is created or its parameters are set.
  - Against: it brings Blazor's concepts and a dependency on ASP.NET Core's shared framework into the OS's UI. Its event model assumes browser-style events, which our DOM has to provide.
- **Our own C# API over the DOM**, imperative or declarative.
  - For: no dependency, and shaped exactly to the engine.
  - Against: a component and diffing model of our own is a worse copy of one that exists.
- **Both, layered:** a direct C# DOM API is the engine's own surface in any case, and a Razor renderer sits on it.
- **Recommendation:** the layered option. The decision is U4's; U1–U3 only keep the DOM's API suitable for it.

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

### 4.1 Layers

The engine is a library with layers that do not reach past their neighbours:

- **document:** the DOM, and a strict parser for markup files;
- **style:** CSS parsing, selector matching, the cascade, computed values;
- **layout:** the box tree, formatting contexts, text layout through the shaping port;
- **paint:** a display list of rectangles, borders, rounded rectangles, glyph runs, images, clips and layers;
- **render:** the Vulkan renderer, which turns the display list into GPU work and presents it;
- **input routing (U3):** hit testing on the layout, focus, pointer capture, default actions.

The display list stays free of Vulkan types, so the paint layer is testable alone and a fallback (S42) could be added later without touching layout. The authoring layer (Razor or a direct API) sits above the document and is not part of the engine. The browser adds a parser and script beside it.

### 4.2 Performance rules

- **The core is sealed classes, structs, arrays and spans.** No interface hierarchy for nodes, no LINQ on hot paths (§1's call costs). This is a choice for this runtime today and for any runtime: it is also what fast engines do.
- **Computed styles are typed and shared.** Elements with equal styles share one computed style, as Blink and Servo do.
- **Selector matching is indexed** by id, class and tag, and matched right to left.
- **Layout is incremental:** dirty flags up the tree, cached results keyed by the constraints they were computed under. A change to one element re-lays out only what depends on it.
- **The display list is rebuilt only for damaged subtrees,** from pooled storage. Nothing allocates per frame once warm.

### 4.3 Rendering on Vulkan

- **Render on change.** There is no frame loop. A change to the document asks for a frame; a running transition or animation keeps asking until it ends; an idle screen submits and presents nothing.
- **Show when ready.** The front end paces presents with its own timer, because virtio-gpu has no vertical blank. It shows a frame as soon as it is ready, capped at the display's rate, instead of queuing two frames in FIFO order (S41). Continuous motion uses mailbox presentation. On hardware the display engine's variable refresh (G9) serves the same port.
- **A retained GPU scene.** Instance data lives in mapped buffers, and only the entries of changed nodes are rewritten. Command buffers are recorded again only when the structure changes.
- **Few pipelines with analytic coverage.** Rectangles and rounded rectangles with borders, glyphs, images and gradients, each anti-aliased by distance in its fragment shader rather than by multisampling. A frame is a handful of draws.
- **Damage.** Redraw only the damaged rectangles over a persistent target, and pass the damage on to the display where the front end supports it.
- **Layers are cached** in images where it pays (scrolled content, animated transforms and opacity), so motion recomposites instead of redrawing.
- **Device loss.** The scene is rebuilt from the display list on a new device. When no device can be opened, the screen returns to the text console.

### 4.4 The engine runs as one app

- U1–U4 run the engine as one app holding the screen lease, started from the shell (for example a `run` of an HTML viewer with a document path).
- One UI thread owns the document, style, layout and paint. Shaping and rendering may use other threads, as long as the document is never shared mutably.
- A mode change (a resized window) is a relayout, not a restart.
- How several apps contribute to one document is U5's subject, and comes after the OS interface works as one app.

### 4.5 Supported CSS is an explicit subset

- The engine supports a stated list of properties, values, selectors and units, which grows by phase.
- Anything outside it is reported as a diagnostic, not silently approximated.
- U1's list covers at least:
  - type, class, id, attribute, descendant and child selectors, and simple pseudo-classes;
  - the cascade, inheritance and custom properties;
  - the box model, `display` (block, inline, inline-block, none, flex);
  - `position` (static, relative, absolute, fixed), `overflow` clipping;
  - colours, backgrounds with linear gradients, borders, rounded corners, opacity;
  - fonts, text alignment and decoration, `white-space`;
  - images;
  - px, em, rem, %, vw and vh.

  Grid, shadows, transforms and filters come when a phase needs them.

### 4.6 Markup files are strict

- U1–U5 load markup we write. The parser accepts well-formed HTML and rejects the rest with a location, not HTML5's error recovery.
- U6 brings the spec parser for the web. Both feed the same DOM.

### 4.7 Input as a port (U2)

- Input drivers are host services, like virtio-net. The nucleus keeps nothing that the host can do (OS-Plan §3.1).
- Events are keys (physical code, logical key, modifiers, repeat, text) and pointers (position, buttons, wheel). Translation by keyboard layout is a service of its own.
- Events go to the app holding the screen; the console keeps its line editor over the same port when no app holds it.
- The pointer is drawn with virtio-gpu's cursor where the display has one, and by the engine otherwise.

## 5. Phases

| | Phase | Shows | Gate |
|---|---|---|---|
| U1 | Static HTML | (Native Blazor's UI-Engine-Plan.md; spike done; the front-end stages S38, S39 and S41 first) Liberation fonts in `4-apps/ui/engine/fonts`; the document, style, layout (block, inline, text, flex) and paint layers; the Vulkan renderer with render on change and a glyph atlas; a viewer app showing a document from disk full screen; relayout on mode change; host references | S38 (samplers, sampled images), S39 (suballocation), S41 (show when ready) |
| U2 | Mouse and keyboard ([Input-Plan.md](../../3-system/input/Input-Plan.md)) | virtio-input keyboard, mouse and tablet; the PS/2 keyboard with extended keys; the input port; keyboard layouts; the console over the port; a PS/2 mouse | — (independent of U1) |
| U3 | Interactive HTML (Native Blazor's Interaction-Plan.md) | hit testing, hover and focus, focus traversal, links between documents on disk, scrolling, form controls with default behaviour, text selection and editing in inputs, CSS transitions and animations; damage-limited redraw, cached layers, mailbox presentation for motion | U1, U2 |
| U4 | .NET control logic (Native Blazor's Components-Plan.md) | the engine's C# DOM API; the chosen authoring model (§3.6) over it; event handlers in C#; sample apps | U3 |
| U5 | OS interface | the system UI as an app started at boot: launcher, running apps (`IAppManager`), a terminal control, status, settings; the text console for recovery and wherever Vulkan does not work; then apps contributing their own UI to the document | U4 |
| U6 | Web browser | spec HTML parser, JavaScript engine, WebIDL bindings, HTTP and TLS, web-compatible CSS; a browser app on the engine | U3 (engine), U5 (to live in the OS interface); TLS |

U1's engine layers up to the display list do not need the front-end items, so they start at once while S38, S39 and S41 are done in parallel. U2 runs in parallel with U1. U6's TLS and JavaScript engine can start any time after U1, since they do not touch the engine.

## 6. Risks and failure modes

- **Scope creep in CSS.** Without a stated subset, "make this page look right" grows without end. Mitigation: §4.5's list, diagnostics for anything outside it, and reference pages chosen in advance.
- **Collections during motion.** A full collection costs two to three frames. Mitigation: no allocations per frame (§4.2), restyle and relayout only on change, and per-frame allocation counted in tests.
- **Interface-heavy code paths.** Packages or our own code built on interfaces and LINQ pay 10–30 times the stock call cost until S5. Mitigation: §4.2, and the U1 spike measures before any package is adopted.
- **No UI without Vulkan.** On the native AMD backend before G7, and on machines without a supported GPU, the text console is all there is. Accepted; a fallback renderer is S42.
- **Front-end prerequisites.** S38, S39 and S41 gate U1's renderer. If they slip, U1's engine layers still progress and are tested on lavapipe on the host.
- **Host GPU load.** Venus frame times move with the host's GPU load (T17). Mitigation: judge timings only on a quiet host, as the GPU baselines do.
- **Text quality.** Without hinting, small text can look soft at 96 dpi. Mitigation: fonts designed for unhinted rendering, careful gamma and coverage handling; subpixel rendering is a later decision.
- **Reference differences.** A host browser engine renders text with its own rasteriser, and pixels differ slightly between Vulkan drivers (RADV, lavapipe, later the AMD backend). Mitigation: compare layout geometry exactly, and pixels with a tolerance or with text masked.
- **Input in QEMU.** The tablet's absolute coordinates depend on the display backend (GTK, VNC, egl-headless). Mitigation: test each display backend the harness uses.
- **Licences.** Every dependency and ported source is checked against OS-Plan §5.4's rule before it is used; a package whose terms change is replaced behind its port.
- **The browser's scale.** U6 is far larger than U1–U5 together. JavaScript engines, the web's CSS and TLS are each a project. It stays last, and its pieces are separate decisions.

## 7. Test intentions

**On stock .NET (in `make check`):**

- the markup parser: accepts the documents it should, and rejects malformed ones with locations;
- CSS parsing and the cascade: computed styles match an oracle (AngleSharp.Css on the host, or a host browser's computed styles) for a corpus of documents;
- layout: box geometry matches a host browser's for reference pages, exactly where the subset is meant to match;
- the display list: the primitives and their order for reference pages;
- the Vulkan renderer on lavapipe: frames match stored references within a tolerance;
- incremental layout: after a change, the result equals a full layout of the changed document;
- input routing: hit testing, focus order and default actions on synthetic event sequences (U3).

**In the guest (`make venus-test`):**

- the viewer shows reference pages, read back through QEMU's VNC server as the GPU harness does (OS-Plan D53), and compared with references;
- a window resize relays the page out;
- an idle page submits and presents nothing;
- input drivers deliver the events QEMU's monitor injects (U2);
- interaction does not allocate per frame once warm, runs at the display's rate on Venus, and shows input without queued frames (U3);
- a lost device returns the screen to the console;
- the OS interface boots, starts and stops an app, and returns to the console for recovery (U5).

**Measured and recorded:** time to first frame for a reference page (cold and warm), restyle and relayout after a hover change, input to shown, and frame times under scrolling. These join the GPU baselines' pattern: judged on a quiet host only.

## 8. Open decisions

- **OS-Plan placement:** replace "a GUI" in §1's non-goals, record the decisions (D64 onwards), and decide whether U1–U6 are phases after P9 or a parallel track like the GPU plan.
- **Fonts:** which sizes the default UI uses; which families join Liberation later.
- **Image formats:** PNG only first, or PNG and JPEG; our own decoders or ImageSharp; and whether inflate comes as the `System.IO.Compression` shim for every app or privately in the engine.
- **References:** which host browser engine renders them (the host has Chromium), and the pixel tolerance with text in the picture.
- **Glyph rasterising:** on the CPU into the atlas (the starting point), or in a compute shader later.
- **The authoring model (U4):** Razor components with a custom renderer, a direct C# API, or both (§3.6 recommends both, layered).
- **Threads:** whether shaping and display-list building run off the UI thread from the start, or only when measurements ask for it.
- **Input:** whether the PS/2 mouse is in U2 or waits; when USB HID through xHCI starts.
- **Contributions to the OS interface (U5):** decided (user, 2026-11-29): panels through exports, trusted apps first, planned in Panels-Plan.md (System-UI-Plan U5.7). P9's isolated apps stay out of scope unless U6 asks for them.
- **The browser (U6):** the JavaScript engine (Jint, or our own compiling to IL), the HTML5 parser (adapted from AngleSharp, or our own), the TLS provider, and whether web content runs isolated.

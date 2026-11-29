# UI engine plan: U1, static HTML on screen

This plan details U1 of [UI-Plan.md](UI-Plan.md): an engine that reads HTML and CSS from disk, styles and lays them out, and draws them full screen through Vulkan, with no input, script or network.

U1 also builds the engine that U3–U6 extend. So its structure is decided here for those later phases too, while its feature set is U1's alone.

- **Grounding:** the spike [4-apps/ui/tests/spikes/u1-html](tests/spikes/u1-html/README.md), which measured packages and a prototype on os.net and on stock .NET.
- **The aim:** the engine is native to os.net (.NET from end to end, shaped by this runtime's costs), fast, efficient in memory and allocation, and open to extension without reshaping it.

Each section below fixes the direction and its constraints. Details that are better decided with the code at hand are listed as that section's open details.

## 1. Starting point

- **UI-Plan's decisions:**
  - Vulkan is the only renderer, and the text console is the fallback.
  - The engine is our own, text included: no managed shaping package meets OS-Plan §5.4's licence rule.
  - The CSS subset is explicit, the markup is strict, and the engine runs as one app holding the screen.
- **The front end lacked three things the renderer needs** (Tech-Debt.md): samplers and sampled images (S38, done), cheaper small allocations (S39, measured: the renderer suballocates its own, §11), and showing a frame as soon as it is ready (S41, done).
- **What the spike measured,** in the guest under KVM with the code cache warm:
  - A prototype written to UI-Plan §4.2's rules (sealed classes, dense atoms, arrays, typed values) styles a page of 2,852 elements and 341 rules in **1.08 ms**, and restyles a 178-element subtree in **0.067 ms**. That is within 1.1–1.3 times stock .NET.
  - AngleSharp.Css needs 52.7 ms and 7.6 MiB through its best API, and 1.05 s and 261 MiB through `GetComputedStyle`. It runs at 2.6 times stock.
  - An ancestor filter is worth 2.4 times for styling. Sibling style sharing hit 11 of 2,843 elements.
  - Parsing runs at 2.9 times stock, because interning names through `Dictionary<string, int>` pays os.net's interface-call cost.
  - SixLabors.Fonts 3.2.1 shapes 10,000 characters in 1.76 ms with no allocations. Its own text layout allocates 5.8 MiB for the same text, and its first shaping call takes 1.8 s in the guest. Its licence is conditional, and its Release builds need a licence key, so OS-Plan §5.4 excludes it. The text layer is our own (§4.6); the spike's shaping time is a yardstick for it.
- **What references say** (each checked in its source):
  - **Ladybird (BSD-2):**
    - Style is computed in `matching`, `cascade`, `compute`, `sharing`, `bloom`, `rules` and `invalidation` stages, with a counting ancestor filter (4,096 slots) and rules bucketed by their subject's most selective key.
    - Layout keeps used values apart from the box tree and runs "measurement" passes whose state it throws away.
    - Its display list is backend-neutral: a replay trait with one player.
    - Since 2026 its layout and painting are in Rust.
  - **Taffy (MIT):**
    - It implements block, flex and grid layout over tree traits, in `f32`.
    - Each node has a cache of 9 measurement entries plus its final layout.
    - About 1,690 HTML fixtures are turned into tests by laying them out in headless Chrome.
  - **Zed's GPUI (Apache-2.0):**
    - Primitives are batched by kind and draw order: quads, shadows, sprites, paths.
    - Rounded rectangles with borders are anti-aliased by signed distance at 0.5 px.
    - Glyph atlases are packed with etagere.
  - **Blink and WebKit** removed sibling style sharing in favour of caches keyed by the matched declarations.

## 2. Goal and success criteria

**U1 is done when:**

- **The reference pages render.** Each feature of the U1 CSS subset (§4.4) has a page (`tests/ui/pages`), plus an "OS UI" page shaped like the spike's corpus.
  - Their box geometry matches headless Chromium's exactly, in 1/64 px, for the same font files.
  - Their pixels match Chromium's screenshots within a stated tolerance.
  - The Taffy fixtures in the subset pass.
- **The viewer app shows any reference page full screen on Venus.** A resized QEMU window lays the page out again.
- **Budgets (§7) hold** in the guest under KVM: the time from file to first frame, styling, layout, painting, and first-use costs.
- **An idle page costs nothing:** no submissions, no presents and no CPU time once shown. Nothing is allocated per frame.
- **The engine core builds and runs its tests on stock .NET** with no os.net or Vulkan dependency. The renderer's tests run on lavapipe in `make check`.
- **The extension points named in §4 exist and are used by U1's own features.** Adding a CSS property, a selector feature, a formatting context or a display-list command touches the places §4 names, and nothing else.

**Not in U1:** input and its routing, `:hover` and `:focus`, scrolling, transitions and animations, forms, grid, floats beyond what flows need, bidi and complex scripts in the UI, SVG, JPEG, opacity layers, and invalidation finer than a subtree.

## 3. Architecture

```mermaid
flowchart LR
  F["markup file"] --> P["parser"] --> D["document"]
  C["stylesheets"] --> CP["CSS parser"] --> S["style"]
  D --> S --> L["layout"] --> PT["paint"] --> DL["display list"] --> R["Vulkan renderer"] --> SC["screen"]
  T["text port: fonts, shaping, outlines"] -.-> L
  T -.-> R
  RES["resource port: files, images, fonts"] -.-> D
  RES -.-> R
```

### 3.1 Assemblies

- **The engine core:** document, parser, CSS, style, layout, paint and the display list.
  - It depends only on the BCL.
  - It defines the ports it needs: text, resources, and the consumer of the display list.
- **The text library:** implements the text port: font files, shaping, Unicode data, line breaking, glyph rasterising and atlas packing (§4.6). It is separate so that complex-script shaping can grow there without touching the core.
- **The renderer:** implements the display-list consumer over Vortice. It holds pipelines, the atlas textures, uploads and presentation. It is the only assembly that knows Vulkan.
- **The viewer app:** composes the three, holds the screen, and offers the harness's options (§9).
- **Where they live:** the libraries go in `/disk/shared` like Vortice, loaded once for every app, which U5 needs.
- **Where they live in the repo:** a top-level `ui/` next to `host/` and `apps/` holds the core (`4-apps/ui/engine/OsNet.Ui`), the text library (`4-apps/ui/engine/OsNet.Ui.Text`) and the renderer (`4-apps/ui/engine/OsNet.Ui.Vulkan`); the viewer is `4-apps/ui/apps/HtmlView` (`htmlview`), and the tests are `4-apps/ui/tests/UiTests` (U1.0).

### 3.2 Threads and ownership

- **One UI thread** owns the document and runs style, layout, paint and submission in that order.
- **Other threads may only work on immutable inputs:** shaping a run, rasterising a glyph, decoding an image.
- **The renderer owns every GPU object.** The core never holds one. Images and glyphs are named by ids that the renderer resolves.
- **U1 runs every stage on the UI thread.** The spike's numbers leave no reason to parallelise. Doing so later is a measurement decision, not a structural one.

### 3.3 Change flows through dirty state

- Every node carries flags: its style is dirty, a descendant's style is dirty, its layout is dirty, a child needs layout, its paint is dirty.
- Mutations go through document methods that set the flags. A frame runs each stage over the flagged parts only.
- U1 sets everything dirty when a document or stylesheet loads, and on a mode change. U3's interaction then narrows what gets flagged without changing the stages.

## 4. Layers

### 4.1 Atoms and strings

- **Every name** (tag names, attribute names, ids, classes, property names, keywords) is interned once into a dense int: an atom.
- **The atom table is our own.** It is an open-addressing table over spans, with its hash computed inline. The spike's parse cost was `Dictionary<string, int>`'s interface calls (finding 5).
- **Dense atoms let buckets, filters and keyword dispatch be arrays,** not hash maps. That was the basis of the spike's 1.1-times-stock result.
- **Atoms of the user-agent stylesheet and of the property and keyword registries are static,** so they stay the same in every document.
- **Decided in U1.1:** atoms are case-sensitive; the parser folds tag and attribute names to ASCII lower case before interning, and ids and classes stay as written. The well-known names (`KnownAtoms`: U1's elements, then the attributes it reads) are interned first in every table, so their atoms are constants.
- **Open detail:** what bounds a table that many documents share (U5).

### 4.2 Document

- **Node types are sealed classes:** element, text, comment and document. They have parent, child and sibling links, plus a previous-element link for structural selectors.
- **Elements keep their id, classes and attributes as atoms** in small arrays, with the original strings kept only where something reads them (attribute values, text).
- **The document API is .NET-shaped, not the W3C IDL.** It covers creating, inserting, removing and moving nodes, and setting attributes, classes and text. Every mutation sets dirty state (§3.3).
  - U4's authoring layer and U6's script bindings are built on this API; neither changes it.
- **Element behaviour** (what `img`, `a` or later `input` do beyond being styled) lives in per-tag behaviour objects found through a registry, not in subclasses of element. In U1 only `img` has one (its source and intrinsic size).
- **Decided in U1.1:** text nodes keep a `string` (the source's characters, references decoded); comments are kept as nodes, so a document round-trips, and never render. The DOM's text class is `TextNode`, since `Text` would clash with the `OsNet.Ui.Text` namespace.

### 4.3 Markup parser

- **Strict, as UI-Plan §4.6 says:** well-formed markup only, with errors reported by file, line and column.
- **It covers** void elements, the raw-text content of `style`, quoted attributes, comments, the doctype, and the full named-entity table, generated at build time from WHATWG's `entities.json`.
- **Linked stylesheets** (`<link rel="stylesheet">`) and images load through the resource port.
- **It feeds the document through the same construction API that U6's spec parser will use,** so the two parsers are interchangeable.
- **Spike:** 0.69 ms for 133 KiB in the guest. With our own atom table it should be close to stock's 0.23 ms.
- **Decided in U1.1:** an unknown element is a plain element with a warning, and so is a `script`, which never runs.

### 4.4 CSS syntax and stylesheets

- **A tokenizer and parser following CSS Syntax Level 3,** fully and not only as far as U1 needs. U6 reuses them unchanged; only the set of properties and selectors grows.
- **A property registry is the one place a property is defined:** name, atom, inherited or not, initial value, value parser, how the computed value is derived, and which computed-style group holds it.
  - Generated from a declarative list (`4-apps/ui/engine/OsNet.Ui/css/properties.txt`), so ids, dispatch and computed-style fields cannot drift apart. U1.2 chose a Python generator with checked-in output (`4-apps/ui/engine/tools/gen-css-properties.py`, checked by `make ui-test`) over a Roslyn one, like the repo's other generators: the generated code is reviewed in diffs.
  - Shorthands are registry entries that expand into longhands at parse time.
- **Values are typed when parsed:** lengths with units, percentages, colours, keywords as atoms, and function values such as gradients, so the cascade does no parsing.
  - A declaration containing `var()` keeps its tokens and is parsed after substitution, at computed-value time, as the spec requires.
- **Selectors compile into a compact form:** compounds as arrays of simple tests, combinators, specificity, and the atoms required of ancestors (§4.5).
  - New pseudo-classes (U3's `:hover`, `:focus`) are new kinds of simple tests that read element state flags.
- **The user-agent stylesheet** is the subset of the WHATWG HTML rendering section's rules that U1's elements need. Ladybird's `Default.css` (BSD-2) is a reference that may be ported.
- **U1's property and selector subset is UI-Plan §4.5's list.** Anything outside it produces a diagnostic naming the stylesheet location, and is otherwise ignored, as CSS ignores invalid declarations.
- **Decided in U1.2:** `!important` is in U1. `@media` and `@font-face` are not: every at-rule is reported and ignored until a reference page needs one, when it arrives with that page (§8, scope creep). `@keyframes` came in U3.6 and `@media` for uidemo's adaptive layout (Interaction-Plan.md §4.11.1).

### 4.5 Style

- **Rules are bucketed by their subject compound's most selective key:** id, then class, then attribute, then tag, then universal.
  - Buckets are arrays indexed by atom.
  - Each entry keeps the rule's order, its specificity and its required ancestor atoms.
- **An ancestor filter rejects selectors before they are matched:** counts per atom of the ancestors' ids, classes and tags, kept as the style walk enters and leaves elements (spike: 2.4 times).
  - **Recommended:** an exact array indexed by atom while the document's atoms fit a bound, else a counting Bloom filter of 4,096 slots, as Ladybird and WebKit use.
- **Matching runs right to left.** The cascade orders matches by origin, importance, specificity and order.
- **Computed styles are groups of related properties** (inherited text, box, border, background, flex, …). Each group is immutable and shared by reference: two elements whose box properties are equal share one box group, and an element that inherits everything shares its parent's text group.
- **A cache of matched properties replaces sibling sharing** (finding 4). It is keyed by the identity of the matched rule list and of the parent's inherited groups, and reuses the computed groups.
- **Invalidation (U3) builds on a feature index:** which ids, classes and attributes any selector tests, and in which position. U1 records it at stylesheet load and restyles whole subtrees; U3 turns it into invalidation sets.
- **Budget:** about 1.1 ms for the spike's page in the guest (§7).
- **Open details:** group boundaries; cache size and eviction; whether computed values resolve percentages (no: layout does, as the spec says).

### 4.6 Text

- **The text port** offers four things:
  - font matching (family, weight, style, falling back over a list);
  - shaping a run of one font, script and direction into glyph ids, clusters, advances and offsets;
  - line-break opportunities;
  - a glyph's outline or its coverage mask.

  Layout and the renderer see only that port.
- **The font reader is our own:** OpenType tables read from the font file's bytes, with no per-glyph objects:
  - `cmap`, `hhea`, `hmtx`, `OS/2`, `name`, `head` and `maxp`;
  - `glyf` and `loca` outlines (TrueType). CFF outlines follow when a chosen font needs them.
  - stb_truetype (public domain or MIT; its C# port StbTrueTypeSharp, MIT) is the reference. Porting its code is allowed.
- **The shaper is our own, Latin first:**
  - cmap lookup;
  - kerning from GPOS pair adjustment, falling back to `kern`;
  - GSUB standard ligatures, if the chosen fonts use them;
  - mark positioning once a script needs it.

  Complex scripts (Arabic, Indic and others) come later, ported from HarfBuzz or HarfRust (both MIT), not written from scratch. The shaping interface already carries script, direction and features, so that port changes no caller.
- **Unicode data is generated at build time from the Unicode Character Database** (Unicode License v3) into compact tables. It covers line-break classes, general categories, scripts, East Asian width, and later bidi classes and mirroring; invariant globalization gives the BCL none of it.
  - **Line breaking (UAX 14)** is our own pair-table algorithm over those classes, tested with the UCD's own test file.
  - **Bidi (UAX 9)** comes the same way when a phase needs it.
- **Shaping results are cached** by (text, font, size, features) and reused across layouts. A relayout at another width never reshapes; it only breaks lines differently.
- **Glyphs are rasterised once, on a worker thread, into coverage masks.**
  - Our own signed-area accumulation from the font reader's outlines, as font-rs does (Apache/MIT).
  - Keyed by glyph, font, size and subpixel position.
  - Packed into atlas pages by a bucketed allocator, as etagere does (MIT/Apache).
  - The renderer uploads new masks with the next frame.
- **Fonts are bundled files:** Liberation Sans (Regular, Bold, Italic) and Liberation Mono (Regular), OFL-1.1 with TrueType outlines, in `4-apps/ui/engine/fonts/` with their licence, as Terminus is. That is the minimum. Every font file stands alone, so more families and scripts are added later as files, with nothing else changing. Generic families map onto them. Chromium's references load the same files through `@font-face`, so metrics agree.
- **Yardstick:** SixLabors.Fonts shaped 10,000 Latin characters in 1.76 ms in the guest, without allocations (spike, finding 6). Our shaper, which does less, should do at least as well.
- **Open details:** subpixel positions per pixel (recommended: 4 horizontally, none vertically); the gamma and contrast curve for coverage; atlas page size (recommended: 1024², growing to the device limit).

### 4.7 Layout

- **The box tree is built from the document and computed styles:** `display` decides each element's box, anonymous block and inline boxes are inserted where CSS requires them, and `display: none` produces nothing. The tree is kept, and rebuilt only for subtrees whose `display` or structure changed.
- **Each formatting context is a sealed implementation of one abstract interface:** block, inline, flex, and positioned placement for absolute and fixed. U3 adds scrolling containers, later phases grid and tables, each as a new implementation.
- **Used values live apart from the boxes,** as Ladybird keeps them. A layout pass either measures, keeping only sizes and throwing the rest away, or commits.
  - Intrinsic sizing (flex items, shrink-to-fit) measures without disturbing committed results.
  - Each box caches measurements by their input constraints, as Taffy does with 9 entries plus the final layout. Relayout after a change reuses every cache entry whose inputs did not change.
- **Units:** fixed-point integers of 1/64 px, which is Chromium's LayoutUnit, so geometry compares exactly with the references. Rounding to pixels happens only at paint.
- **The block flow covers:** widths and heights (auto, length, percentage), the box model, margin collapsing, `min`/`max` sizes, and relative positioning.
- **Inline layout covers:**
  - Line boxes built from shaped runs and inline boxes, broken at UAX 14 opportunities under `white-space`, with `text-align`, `line-height` and baseline alignment for `vertical-align: baseline` and its simple keywords.
  - Inline-block and images as atomic inlines.

  This is the largest and riskiest part of U1 (§8).
- **Flex** is a port of Taffy's flexbox algorithm, MIT with notices, moved onto our units and caches. Its fixtures come along as tests.
- **Absolute and fixed positioning:** boxes are hoisted to their containing block and placed after the flow that contains them.
- **`overflow: hidden`** produces a clip for painting; it does not scroll in U1.
- **The output is a fragment tree:** positioned boxes, line fragments and glyph runs, in the units above, which painting reads.
- **Open details:**
  - whether fragments are pooled per box across relayouts (recommended, for U3's frequent relayouts);
  - which `vertical-align` keywords U1 needs;
  - how much of floats U1 needs (recommended: none, beyond what the reference pages show is needed).

### 4.8 Paint and the display list

- **Painting follows CSS 2.1 Appendix E:** stacking contexts, then within each the backgrounds and borders, then the block descendants, then inline content, then positioned descendants by `z-index`.
- **The display list is a flat, backend-neutral sequence of commands** in plain structs from pooled arrays:
  - solid and rounded rectangles;
  - border rings with widths, colours and radii per side;
  - linear gradients;
  - glyph runs (glyph ids, positions, colour, font and size key);
  - images (resource id, destination, sampling);
  - clip push and pop (rectangle in U1, rounded later);
  - layer push and pop (opacity, U3).

  It holds resource ids, never GPU handles or font objects. Ladybird's command set is the reference for what comes later.
- **The display list is partitioned by stacking context and subtree,** so U3 can rebuild only the parts whose paint is dirty and splice them back.
- **Adding a command** means a struct, a builder call, and a case in each consumer. The renderer is the only consumer in U1; the test dumper is the second.
- **Open details:** where pixel snapping happens (recommended: here, once, so every backend sees the same rectangles); text decoration as rectangles or its own command.

### 4.9 Renderer

- **It consumes the display list into per-kind instance arrays,** as GPUI does:
  - quads (rounded rectangles with borders and solid or gradient fills);
  - glyph sprites from the atlas;
  - images;
  - later shadows.

  Each instance carries its draw order. Batches are cut where the order moves from one kind to another, or where the texture changes.
- **Shaders compute coverage analytically,** in GLSL compiled to SPIR-V at build time (`Shaders.targets`):
  - a rounded rectangle's signed distance clamped at half a pixel;
  - an approximate inner edge for borders of unequal widths;
  - fast paths for straight edges and interiors.

  Clips in U1 are a content rectangle per instance.
- **The atlas pages and images are sampled textures,** which needs S38. Instance and uniform data live in a few persistently mapped host-visible buffers the renderer allocates once and suballocates itself (rings per frame in flight), grown by replacement when outgrown: an allocation costs a few round trips (S39), never one per frame.
- **Frames are drawn when something changed, and shown when ready** (UI-Plan §4.3; S41). A frame re-records one command buffer with a handful of draws, which is simpler than reusing recorded buffers and costs about 0.1 ms. Instance data is rewritten only for changed partitions.
- **Presentation:** a `VK_KHR_display` swapchain on the leased screen, as the samples do. A mode change or `VK_SUBOPTIMAL_KHR` triggers a relayout at the new size. On device loss the renderer rebuilds everything from the current display list, or gives the screen back to the console when no device opens.
- **The renderer has to run on lavapipe too** (the stock-.NET tests in `make check`), so it uses only what both lavapipe and Venus offer.
- **Open details:**
  - one pipeline per kind or an uber-shader;
  - the atlas format (R8 coverage; colour glyphs later);
  - whether gradients are a quad fill mode or their own kind.

### 4.10 Resources

- **A resource port loads bytes by URL.** In U1 it serves `file:` URLs relative to the document's directory under `/disk`; U6 adds HTTP behind the same port.
- **Decoders are found by content type through a registry.** U1 has PNG, which needs inflate. Inflate comes either as `System.IO.Compression`'s zlib shim in `OsNet.Platform`, for every app, or privately in the engine: UI-Plan §8's open decision.
- **Images are decoded off the UI thread and uploaded by the renderer.** Their intrinsic size reaches layout through the `img` behaviour (§4.2), and loading a decoded image dirties that element's layout.

### 4.11 The viewer app

- **Usage:** `run htmlview PATH [--size WxH] [--offscreen] [--dump PATH] [--check] [--hold]`, the samples' options where they apply (GPU-Plan V5).
- **It reports diagnostics,** such as unsupported CSS or markup errors, on the console with locations. It never silently renders something else.
- **On the host** the same app runs on stock .NET with lavapipe or RADV, which is how references and test frames are produced.

## 5. Cross-cutting rules

- **Performance:**
  - UI-Plan §4.2 applies to the core: sealed classes, structs, arrays and spans, no LINQ or interface hierarchies on hot paths, nothing allocated per frame.
  - Interfaces stay at ports, where they are called per run, per resource or per formatting context, never per glyph or per declaration.
  - The spike shows the payoff: 1.1–1.3 times stock against 2.6 times for interface-based code.
- **Allocation:** loading and changing a document allocates; frames don't. Caches are bounded and evict.
- **Diagnostics:** every unsupported or malformed input yields a diagnostic with its source location, collected per document and printed by the viewer.
- **Licences:**
  - OS-Plan §5.4 applies: only licences with no further conditions, so nothing that needs a key, a registration or a commercial tier.
  - Code under permissive licences (MIT, BSD, Apache-2.0, zlib, Unicode) may be ported, with notices in `THIRD_PARTY_NOTICES.md`: Taffy, Ladybird, GPUI, font-rs, etagere, stb_truetype, HarfBuzz and HarfRust, the UCD's data.
  - Code under copyleft licences (MPL, LGPL) is read, never copied: Servo, WebRender, Blink's and WebKit's LGPL files.
  - GPL is never copied, as OS-Plan §5.4 already says.
- **Tests first on stock .NET** (OS-Plan principle 8): every layer below the renderer is tested there, and the renderer on lavapipe.

## 6. Milestones

| | Milestone | Shows | Gate |
|---|---|---|---|
| S38 | Samplers and sampled images | `vkCreateSampler` and `vkDestroySampler` through the Venus subset and encoder; image descriptor types (combined image sampler, sampled image, sampler, storage image) in set layouts, pools and descriptor writes; usage and layout checks; a textured sample uploaded through `vkCmdCopyBufferToImage`, with a reference image in the GPU harness | — |
| S39 | Allocation costs | measure small allocations, host-visible (a blob each) against device-local, and many held at once; the allocation times as baselines; suballocation in the front end or asynchronous creation only if the measurements show they matter (result: neither, §11) | S38 |
| S41 | Show when ready | a present on an empty queue shown at once, capped at the display's rate; `MAILBOX`; a present-done signal from virtio-gpu's flush fence; present-to-shown latency as a baseline (target: render time plus about 2 ms); the existing scenes unchanged | S39 |
| U1.0 | Foundations | Liberation Sans and Mono bundled (§4.6); the reference harness on the host (Chromium screenshots and geometry); the first reference pages; the skeleton under `ui/` and `4-apps/ui/apps/HtmlView`, with its test project in `make check` and the notices | S41 |
| U1.1 | Document | atom table, document and its mutation API, strict parser with entities; parse tests and budgets | U1.0 |
| U1.2 | CSS | tokenizer and parser, property registry and its generator, U1's properties and selectors, user-agent stylesheet, diagnostics | U1.1 |
| U1.3 | Style | buckets, ancestor filter, cascade, inheritance, `var()`, computed groups, matched-properties cache; computed styles match Chromium's for the reference pages | U1.2 |
| U1.4 | Text | text port; font reader; Latin shaper; Unicode tables generated from the UCD; UAX 14 breaking against the UCD's tests; shaping cache; font matching; glyph rasteriser and atlas packing | U1.0 |
| U1.5 | Layout I | box tree, block, inline, positioned, overflow clips, images as atomic inlines; geometry matches Chromium's | U1.3, U1.4 |
| U1.6 | Layout II | flex from the Taffy port; Taffy's block and flex fixtures in the subset | U1.5 |
| U1.7 | Paint | paint order, display list and its partitions, dump format; display-list snapshots | U1.5 |
| U1.8 | Renderer | pipelines, atlas textures, instance buffers, frames on change, swapchain, mode change, device loss; frames on lavapipe match the references | U1.7; S38, S39, S41 |
| U1.9 | Viewer and images | the viewer app; PNG and inflate; reference pages in the guest through the harness; budgets recorded; the result section | U1.8 |
| U1.10 | Style speed | typed computed-style groups generated from the registry; selector matching tuned; guest profiles before and after; budgets met or revised with the user | U1.9 |

- The front-end stages S38, S39 and S41 (Tech-Debt.md) come first, in that order. Each is a stage of its own in GPU-Plan's manner, with a harness scene, a result and its own commit. Only U1.8 depends on them, but doing them first means the renderer never waits on the front end, and the front end's risks (Venus, QEMU and lavapipe behaving differently) show up early.
- U1.4 runs in parallel with U1.1–U1.3.
- U1.6 and U1.7 can overlap.

## 7. Budgets

Targets in the guest under KVM (4 CPUs, warm code cache, 1280×800), for the spike's "OS UI" page of about 3,000 elements and its stylesheet. U1.9 recorded the measured numbers (§11). The user revised the style, restyle and layout targets with them after U1.10 (2026-11-29); the cascade's redesign is Tech-Debt S43.

| Stage | Target | Spike |
|---|---|---|
| Parse markup | ≤ 0.5 ms | 0.69 ms, with `Dictionary` atoms |
| Parse CSS and build the index | ≤ 0.5 ms | 0.34 ms |
| Style every element | ≤ 5 ms (revised from 1.5 ms, U1.10) | 1.08 ms |
| Restyle a subtree of about 200 elements | ≤ 0.15 ms (revised from 0.1 ms, U1.10) | 0.067 ms |
| Shape the page's text, cold cache | ≤ 2 ms | SixLabors.Fonts: 1.76 ms per 10,000 characters |
| Lay out the page | ≤ 5 ms (revised from 3 ms, U1.10) | — |
| Build the display list | ≤ 1 ms | — |
| Record, submit and present a frame | ≤ 0.2 ms CPU | about 0.1 ms (GPU-Plan V4) |
| File to first frame shown | ≤ 50 ms, after the first-use costs below | — |
| First use in a process, everything but fonts | ≤ 100 ms | prototype 1–3 ms per stage |
| Allocated per frame once warm | 0 B | — |
| Idle page | 0 submissions, 0 presents | — |

## 8. Risks

- **Inline layout is where engines get hard:** line breaking with mixed fonts and inline boxes, baselines, `white-space`, margins and borders across line breaks. Mitigations: Ladybird's and Parley's designs as references, the reference pages per feature, and exact geometry comparison from the first line of code.
- **Text metrics disagree with Chromium** even with the same font files: hinting, rounding of advances, line-height quirks. Mitigations:
  - Chromium runs with `--font-render-hinting=none`, `--disable-font-subpixel-positioning`, `--disable-lcd-text`, `--force-device-scale-factor=1` and `--force-color-profile=srgb`.
  - Geometry is compared first; pixels with a tolerance or with text masked.
  - Checked in U1.0 (Chromium 158 headless): only `--disable-font-subpixel-positioning` changes anything. With it, text advances are fractional and unhinted, in 1/64 px, as the engine lays text out; without it they snap to whole pixels, geometry included. Headless already renders unhinted grayscale text in sRGB, so the other flags change nothing and stay only to pin that down.
  - Chromium sees the vendored fonts and nothing else (a fontconfig file of its own), so references do not depend on the machine's fonts.
- **Our own text stack is new code where engines usually reuse HarfBuzz and FreeType.** Mitigations:
  - Latin only in U1, with fonts chosen so that kerning and standard ligatures are all they need;
  - stb_truetype and HarfBuzz as references;
  - shaping results compared against HarfBuzz's `hb-shape` on the host, with the same font files.
- **The Taffy port** moves `f32` code onto fixed-point units and our caches. Mitigation: its fixtures run unchanged against the port.
- **Front-end prerequisites** (S38, S39, S41) gate U1.8, and Venus, QEMU or lavapipe may behave differently from what the front end expects. Mitigation: they are done first, each with its own harness scene.
- **Conservative GC roots:** large document graphs are scanned conservatively (R29), so stale words can pin objects longer. This is not a correctness risk, but documents should be released explicitly when replaced, which also lets U5 unload them.
- **Scope creep:** pages that "almost work" pull in properties one at a time. Mitigation: the subset grows only by a reference page and a registry entry together.

## 9. Test intentions

- **On stock .NET (`make check`):**
  - **Parser:** well-formed pages give the expected trees; malformed ones fail with locations; entities decode.
  - **CSS:** tokenizer and parser against CSS Syntax 3's examples; the registry's parsers per property; diagnostics for what is outside the subset.
  - **Style:** computed values for every element of the reference pages against Chromium's computed styles, dumped by the harness. The ancestor filter and the matched-properties cache never change a result: compare with both on and off, as the spike did.
  - **Text:** shaping against HarfBuzz's `hb-shape` on the host for the same fonts and strings (a host test tool to add, as Chromium is); line breaks against the UCD's `LineBreakTest.txt`; glyph masks against stored references.
  - **Layout:** box geometry for every reference page against Chromium's, exactly in 1/64 px; Taffy's fixtures; relayout after a change equals a fresh layout.
  - **Paint:** display-list dumps of the reference pages against stored snapshots.
  - **Renderer on lavapipe:** frames of the reference pages against Chromium's screenshots within tolerance, and against stored frames of our own exactly; 0 B allocated per frame; an idle page submits nothing.
- **The reference harness on the host:**
  - Chromium renders each page at fixed sizes with the flags of §8.
  - It writes a screenshot plus element geometry, taken by a script the harness injects (through `--dump-dom` or the DevTools protocol, whichever U1.0 finds works).
  - References are reviewed before they are committed, as the GPU harness's are.
- **In the guest (`make venus-test`):**
  - the viewer shows the reference pages, read back through VNC and through `--dump` (OS-Plan D53);
  - a resize relays them out;
  - the budgets of §7 are recorded as baselines, judged on a quiet host only.

## 10. Open decisions

- **The font reader** is written fresh (U1.4), checked against HarfBuzz through a host tool. The shaper covers pair kerning only: the vendored fonts have no default ligatures (their GSUB holds ccmp, dlig, locl, subs and sups).
- **Inflate** (decided by the user, 2026-11-29): the `System.IO.Compression` native shim in `OsNet.Platform`, for every app; the PNG decoder uses `ZLibStream`.
- **Ancestor filter:** exact array or counting Bloom filter, and the bound between them (§4.5).
- **Style speed** (U1.3's result), decided by the user on U1.9's guest profile (2026-11-29): typed groups and selector matching both, as stage U1.10.
  - **Typed groups:** generated from the registry, with a field of the right type per property, in place of `CssValue` arrays. They make reads (style, layout, paint) field loads, and group comparisons and sharing cheap. The generic indexer stays for tests and cold paths.
  - **Matching:** rule buckets, compound fast paths, the ancestor filter's cost, and the matched-properties cache's hit rate are each measured before they are changed.
  - **Guest profiles** come before and after each step. The 1.5 ms budget is kept if reached; otherwise the user revises it with the numbers.

## 11. Results

**S38 result (done, 2026-11-28).** The Vulkan front end has samplers and image descriptors; a sample samples three ways and matches the host's own driver bit for bit.

- **Protocol.** `vkCreateSampler` and `vkDestroySampler` joined `3-system/graphics/tools/gen-venus/venus-subset.txt`; the generated encoder already carried image descriptor infos. New reference streams from venus-protocol's C encoder (`3-system/graphics/tools/venus-vectors`) match the C# encoder byte for byte: a sampler with every member set, its destruction, a layout with immutable samplers, a sampled image and a storage image, and a write of combined image samplers.
- **Front end** (`3-system/graphics/OsNet.Vulkan`):
  - **Samplers:** core Vulkan 1.0 samplers, a new handle kind and backend call. Filters, address modes, border colours and compare operations stay within core 1.0, anisotropy needs the device's `samplerAnisotropy` feature (now recorded at `vkCreateDevice`) and stays within its limit, the LOD bias within `maxSamplerLodBias`, and unnormalised coordinates follow their rules. A chained structure (reduction mode, Y'CbCr conversion, custom border colour) is refused rather than dropped, since dropping it would change what the sampler does.
  - **Layouts:** combined image samplers, sampled images, samplers and storage images, with immutable samplers checked to be the device's. `pImmutableSamplers` is cleared for types without a sampler, because Venus would follow it. Input attachments stay refused: they need render passes, which the front end does not have.
  - **Writes:** each write and its image infos are read from the app once into scratch, then checked and cleared there, since the app may change its arrays from another thread meanwhile. Samplers must be the device's unless the binding's are immutable. Views must be the device's, with `SAMPLED` (or `STORAGE`) usage, in a read-only or `GENERAL` layout (storage: `GENERAL` only). What a type ignores reaches Venus as `VK_NULL_HANDLE`. One call writes at most 65,536 image descriptors. Copies into an immutable sampler binding are refused.
  - **Image views** need their image bound to memory, as the specification requires.
- **Sample** `4-apps/graphics/raster/Textures` (`run textures`):
  - It draws three quads: a 4×4 palette uploaded through a staging buffer with padded rows (`vkCmdCopyBufferToImage`), magnified through a combined image sampler (linear, clamped); the same palette tiled through a sampled image and a separate sampler (nearest, repeated, scrolling); and a 64×64 pattern a compute shader writes once as a storage image, sampled in `GENERAL` through an immutable sampler.
  - `--check` compares 24 probes with the same sampling done on the CPU.
  - Harness scene `textures` (frame 60, `RASTER`): off screen, from the swapchain and on the scanout, all bit-identical to the reference rendered by host RADV. The other scenes are unchanged, and nothing is allocated per frame.
- **Tests:** host tests 144 (three new front-end tests for samplers, image writes and layouts; the encoder vectors). `make venus-test` passes. Its timing baselines were mostly unjudged because the host GPU was 92–100% busy during the run; the two judged (ring-0 fence, Venus reply) are within their baselines.
- **Not covered, and why:**
  - The front end does not check that an image's format supports sampling or storage (`VkFormatFeatureFlags`); the host driver decides.
  - Descriptors do not keep their views and samplers alive, as they never kept buffers alive: destroying one while a set still names it is the app's error, contained in its own Venus context.
  - Buffer infos and immutable sampler arrays are still checked in place in app memory, as since V3.

**S39 result (done, 2026-11-28): measured; no suballocation in the front end.** The plan expected each host-visible allocation's blob to be the cost worth removing. Measured, it is not: the round trips are.

- **Measurement** (`run vkcompute memory [N]`, a step of `make venus-test`). A 4 KiB buffer with memory of its own, medians over 200 in the guest under KVM (the host GPU busy with other work), against stock .NET on host RADV:

  | | Guest | Native |
  |---|---:|---:|
  | Device-local: create, requirements, allocate, bind | 0.19 ms | 0.005 ms |
  | Host-visible: the same, plus its blob and the map | 0.25 ms | 0.005 ms |
  | Host-visible 256 KiB | 0.27 ms | 0.008 ms |
  | Free and destroy, host-visible (the blob goes too) | 0.08 ms | 0.003 ms |
  | Free and destroy, device-local | 0.001 ms | 0.003 ms |
  | Each of 4096 host-visible buffers held at once | 0.30 ms | — |

  - The blob adds about 0.06 ms to an allocation and 0.08 ms to freeing it. The rest is four synchronous round trips, which suballocation would not remove, since the buffer and its binding still go to the host.
  - Holding 4096 blobs at once (16 MiB of the 1 GiB host-visible region) costs no more per allocation than holding 256: no limit of QEMU's or KVM's showed.
- **Decision:** the front end keeps one blob per host-visible allocation.
  - Pooling in the driver would save about 0.1 ms per small allocation and its freeing, but costs offset translation in every bind, map and flush, memory held by the pools, and alignment rules for images. Mesa's Venus driver dropped its own pool for the same trade-off: Vulkan apps suballocate.
  - The UI renderer allocates a few persistently mapped buffers once and suballocates them itself (§4.9), so it pays these costs a handful of times at start and on growth, never per frame.
  - Asynchronous creation, which would cut the round trips, stays in Tech-Debt S39 until an app's setup or resizing is measured to suffer.
- **Baselines:** `host_visible_buffer_ms`, `host_visible_free_ms` and `device_local_buffer_ms` joined `4-apps/graphics/tests/harness/gpu-baseline.json`'s metrics (sixteen then), judged when the host's CPUs are quiet. Their values are recorded with `make gpu-baseline` from a run on a quiet host.

**S41 result (done, 2026-11-28).** A frame drawn on change is shown about 2 ms after its present, and continuous motion can use `MAILBOX`. That is everything U1.8 needs from the front end.

- **What was already there.** The "present-done signal" the plan asked for existed since V4: a show completes when virtio-gpu answers the fenced `RESOURCE_FLUSH` after `SET_SCANOUT_BLOB`, which QEMU holds until its display has taken the frame. A present to an idle FIFO swapchain was also shown at once. The 33 ms seen so far is a continuous FIFO app keeping two frames queued.
- **Changes** (`3-system/graphics/OsNet.Vulkan/FrontEnd/Presentation.cs`, `VulkanAbi.Wsi.cs`):
  - `VK_PRESENT_MODE_MAILBOX_KHR` is offered beside FIFO. The queue keeps one present, and a newer one replaces it.
  - A replaced image is free again once its fence has signalled. Acquire waits on that fence (bounded) when nothing else is free, so an image is never handed back while its rendering runs.
  - The presenter now waits for the refresh first and takes the image after it, so MAILBOX shows the newest present at each refresh. FIFO is unchanged: the same 33 ms and 16.66 ms interval as before.
  - The swapchain's report counts replaced presents.
- **Samples:** `--mailbox` and `--every MS`. The second starts a frame every MS ms, as a UI drawing on change does.
- **Measured in the guest** (triangle at 1280×800, blob scanout, host GPU busy with other work):

  | | Frames shown | Interval | Present to shown |
  |---|---:|---:|---:|
  | FIFO, continuous | 180 | 16.66 ms | 33.0 ms |
  | FIFO, a frame every 100 ms | 32 | 100.0 ms | 2.07 ms (max 3.45) |
  | MAILBOX, continuous: 36,042 presented, 35,861 replaced | 181 | 16.67 ms | 1.84 ms (max 3.34) |

  Nothing is allocated per frame in any mode. Unpaced, the MAILBOX app runs at 12,000 frames a second, which is the mode's contract. The UI renderer draws on change, so it only reaches that rate if something changes that often.
- **Tests:**
  - A host test: MAILBOX shows only the newest present, the replaced images free once rendered, and nothing replaced is shown. It passes 20 runs out of 20.
  - Two `make venus-test` steps (`--every 100`, `--mailbox`) and three baselines: `present_to_shown_on_change_ms`, `present_to_shown_mailbox_ms`, `mailbox_interval_ms`. Like S39's three, their values are recorded with `make gpu-baseline` once a run finds the host quiet: it refused both runs this session, because the host's GPU was busy with other work.
- **Still open (Tech-Debt S41):** the pacing timer is still not aligned with the host display's refresh; the refresh rate is not read from EDID; a stalled GTK display is not told apart from a dead context.

**U1.0 result (done, 2026-11-28).** The engine has its fonts, its references and a skeleton to grow in.

- **Fonts:** Liberation Sans Regular, Bold and Italic and Liberation Mono Regular 2.1.5 (OFL-1.1, 1.5 MiB) in `4-apps/ui/engine/fonts`, with their licence, a README of their hashes and a row in `THIRD_PARTY_NOTICES.md`. All have TrueType outlines and `GPOS`, `GSUB` and `GDEF`; the Sans faces also have `kern`.
- **Reference harness** (`4-apps/ui/tests/tools/ui_reference.py`; `make ui-reference`, `make ui-reference-check`):
  - Headless Chromium renders each page of `4-apps/ui/tests/reference/pages` at its viewport (a `<meta name="osnet-viewport">`, 640×400 otherwise), seeing only the vendored fonts through a fontconfig file of its own.
  - It writes a screenshot from the page as it is, and geometry from a copy with an injected script, read back through `--dump-dom`. The DevTools protocol was not needed, which settles that open decision.
  - The geometry is every element's border box by path (`html:0>body:0>div:3`) and every text node's line fragments. Every value is on the 1/64 px grid, which the tool checks.
  - A manifest records Chromium's version, the flags and the fonts' hashes. Renders are reproducible byte for byte, and `check` re-renders and reports drift.
  - Findings on the flags are in §8: only the subpixel flag matters in headless, and it gives the fractional advances the engine wants.
- **First reference pages,** reviewed:
  - `01-boxes`: the box model, margin collapsing, min and max sizes, borders, radii, a gradient, relative positioning.
  - `02-text`: the four faces, sizes, wrapping, alignment, line height, `white-space`.
  - `03-flex`: a toolbar and a sidebar: gaps, growth, justification, wrapping.
  - `04-panel` (800×500): custom properties, rem, em, vw and vh, attribute and structural selectors, inline-block, absolute and fixed positioning, overflow clipping, opacity.
- **Skeleton:**
  - `4-apps/ui/engine/OsNet.Ui` holds the diagnostics every layer reports through: location, severity, message.
  - `4-apps/ui/engine/OsNet.Ui.Text` has the first piece of the font reader: the table directory, refusing CFF outlines and tables that lie outside the file or fail their checksums.
  - `4-apps/ui/engine/OsNet.Ui.Vulkan` is empty until U1.8. `4-apps/ui/apps/HtmlView` takes the viewer's command line and says the engine does not render yet; it is not on the disk until U1.9.
  - `4-apps/ui/tests/UiTests` is in `make unit`. Its 9 tests cover the vendored fonts' tables, damaged files, diagnostics, and the reference set's completeness, its grid and its fonts.

**U1.1 result (done, 2026-11-28).** The document layer: atoms, the DOM with its mutation API, the strict parser.

- **Atom table** (`4-apps/ui/engine/OsNet.Ui/markup/AtomTable.cs`): open addressing over spans with an inline FNV-1a hash, names in one char buffer, strings made only when asked for. The well-known names are constants (`KnownAtoms`).
- **Document** (`4-apps/ui/engine/OsNet.Ui/markup`):
  - sealed `Element`, `TextNode` and `Comment` under `Node` and `ParentNode`, and `Document`;
  - `AppendChild`, `InsertBefore` (it also moves nodes), `RemoveChild`, `SetAttribute`, `RemoveAttribute`, `TextNode.Data`, each setting §3.3's dirty flags and the "child" flags up the tree;
  - the id and classes kept as atoms in step with their attributes;
  - the previous and next element sibling, found by walking the siblings.
- **Strict parser** (`4-apps/ui/engine/OsNet.Ui/markup/MarkupParser.cs`):
  - It accepts what §4.3 lists: the doctype, comments, void elements with or without `/>`, the raw text of `style` and `script`, the escapable raw text of `title` and `textarea`, quoted and boolean attributes, and references ending in `;`.
  - It folds names to lower case, turns line breaks into LF, and drops the line break after `<pre>` and `<textarea>`, as HTML does.
  - It stops at the first error, with file, line and column. Eighteen malformed cases are tested, each with its exact location.
  - The 2,125 named references are generated from WHATWG's table (`4-apps/ui/engine/tools/gen-entities.py`, checked by `make ui-test`).
- **Against Chromium:** each reference page parses without a diagnostic into Chromium's own tree: the same elements by path and the same text, in order (white-space-only text aside, which HTML5's tree builder moves where nothing renders it).
- **Budget** (§7: parse markup ≤ 0.5 ms in the guest), on the spike's 2,852-element page (`htmlspike 4 25 parse`), with the host busy with other work:

  | | Stock .NET, optimised | Guest, warm code cache | Allocated |
  |---|---:|---:|---:|
  | Engine parser | 0.55 ms (min 0.52) | 0.55–0.60 ms (min 0.51) | 1.0 MiB |
  | Spike prototype (`Dictionary` atoms) | 0.36 ms | 0.71 ms | 0.56 MiB |

  - The atom table did what finding 5 predicted: the guest now parses at stock's speed, where the prototype ran at twice stock. The guest's first parse takes 1.4 ms with the code cache warm, and 10 ms cold.
  - The parser misses the target by about 10 %. It does more than the prototype did, keeping every attribute value and linking nodes both ways, and allocates twice as much.
  - Fast paths for the parser (appending without the tree walk, attributes without re-marking) took it from 0.79 to 0.55 ms on stock. Replacing the per-tag string comparisons changed nothing, so the rest is the model itself.
  - U1.9 profiles it against the revised budget before changing the model.
- **Tests:** 40 in `4-apps/ui/tests/UiTests` (atoms, mutations and flags, the parser, the reference pages' trees).

**U1.2 result (done, 2026-11-28).** The CSS layer, in three commits: syntax, selectors, then registry and values.

- **Syntax** (`4-apps/ui/engine/OsNet.Ui/css/CssTokenizer.cs`, `CssSyntax.cs`):
  - all of CSS Syntax Level 3's tokenizer, including preprocessing, escapes, numbers and dimensions, strings, `url()` and comments, with token values as spans of the source;
  - the parser into rules and declaration lists, with the spec's error recovery; every drop is a warning with file, line and column.
- **Selectors** (`Selector.cs`, `SelectorParser.cs`):
  - type, universal, id, class and attribute selectors (the six operators, the `i` and `s` flags), the structural pseudo-classes, and the four combinators;
  - compiled subject first for right-to-left matching, with specificity, the ancestor atoms for §4.5's filter, and the bucket key.
  - An invalid selector drops its rule, as CSS requires. Interactive pseudo-classes are reported as U3's.
- **Registry** (`properties.txt` → `Properties.g.cs`):
  - 67 longhands and 19 shorthands, each with inheritance, computed-style group, grammar and initial value.
  - The keyword atoms follow `KnownAtoms` in every atom table, so keyword checks compare ints. A keyword that is also an element or attribute name (`pre`, `small`, `sub`, `content`) shares its atom.
- **Values** (`CssValue.cs`, `CssValueParser.cs`):
  - Typed when parsed: lengths in px, em, rem, vw and vh, percentages, numbers, keywords, colours, `linear-gradient()` and font-family lists.
  - Colours are hex in all four lengths, the 148 named colours (valued by Chromium, `4-apps/ui/engine/tools/gen-css-colors.py`), `rgb()` and `hsl()` in both syntaxes, `transparent` and `currentcolor`.
  - Shorthands expand where they are written: four-sided, pairs, any-order, `border`, `flex` and `font`. Each longhand a shorthand leaves out is set to `initial`.
  - The CSS-wide keywords are kept. A value with `var()` is kept as text, with its shorthand if it came through one, for substitution at computed-value time (U1.3). Custom properties keep their text.
- **Stylesheets** (`CssStyleSheet.cs`): style rules with compiled selectors and typed declarations in source order; style attributes; at-rules reported and ignored.
- **User-agent stylesheet** (`UserAgentStyleSheet.cs`): the WHATWG rendering rules for U1's elements, inside the subset. Lists are blocks without markers for now.
- **Tests:** 134 in `4-apps/ui/tests/UiTests`, of which 94 are U1.2's. They cover the tokenizer's cases, the parser's recovery with locations, every selector kind and combinator matched on a parsed page, every initial value through its own grammar, the values and shorthands, and the invalid ones with their reasons. The user-agent sheet and every reference page's stylesheet parse with no diagnostics at all.
- **For U1.3:** the engine's initial `font-family` is the family Liberation Sans, and monospace text has the same 16 px default as any other. The harness sets Chromium's font preferences to match (U1.3), rather than the engine copying Chromium's 13 px default for `monospace`, a legacy of browsers.

**U1.3 result (done, 2026-11-28; the budget is missed and stays open).** The style engine computes every element's style as Chromium does on the reference pages, but takes 3.4 times its budget to style the spike's page from cold.

- **Oracle** (part 1, `b69030c`):
  - The harness also dumps Chromium's `getComputedStyle` for every registry longhand of every element (`NAME.style.json`).
  - Chromium's profile now sets the engine's font defaults: Liberation Sans for unstyled text, and 16 px for monospace like any other text.
- **Harness bug, found and fixed.** `--dump-dom` gave the page 143 px less height than `--screenshot` (browser chrome), so a page's geometry and screenshot came from viewports of different sizes. The harness now measures that offset, sizes the window to match, and refuses any dump whose viewport differs. Only `04-panel`'s fixed footer moved, to where its screenshot shows it.
- **Engine** (`4-apps/ui/engine/OsNet.Ui/style`):
  - **Rule set:** buckets by id, class and tag, plus a universal list.
  - **Ancestor filter:** exact counts per atom.
  - **Cascade:** user-agent normal < author normal < style attribute < author important < style attribute important < user-agent important; specificity, then order.
  - **Custom properties** inherit. `var()` is substituted with fallbacks and cycle detection; a reference that cannot be resolved makes the value unset, as CSS Variables says. Parsing the substituted text is cached by that text.
  - **Computed values:** em, rem, vw and vh become px; font-size keywords, `smaller` and `larger` are resolved; `bolder` and `lighter` follow the CSS Fonts table; a percentage line height becomes px; border widths are snapped, and zero when the style is none; `display` is blockified for the root, absolute boxes and flex items; overflow follows its pairing rule.
  - **`currentcolor` stays a keyword** (CSS Color 4 §6.4), so the initial border and decoration groups don't depend on the element's colour and can be shared.
  - **Groups:** thirteen small groups, split from eight while tuning, so a style computes only the groups its rules touch. A group without declarations is taken whole from the parent (inherited) or the initial values.
  - **Matched-properties cache:** keyed by the matched rules and the parent's inherited groups, custom properties and flex-ness. Styles with `inherit` on a non-inherited property are not cached. The cache is cleared on a new viewport or root font size.
  - **Restyle** follows the dirty flags and sets layout-dirty on what it restyles.
- **Against Chromium:** every compared computed value of every element of the four reference pages is equal (about 5,800 values). Values whose CSSOM resolved value is a layout result are left for U1.5–U1.6 to check against geometry. The test serializer handles Chromium's resolved-value rules: `min-width`/`min-height: auto` reported as `0px` outside flex layout, `align-content: flex-start` as `flow-start`, and `currentcolor` resolved.
- **Tests:** 147. Besides the comparison, they cover:
  - the cascade order;
  - `var()`, with fallbacks, cycles and shorthands;
  - the CSS-wide keywords, relative units and blockification;
  - the ancestor filter and the cache, each on and off, changing nothing on any page;
  - group sharing;
  - restyling only what is dirty.
- **Budgets** (§7), on the spike's 2,852-element page (`htmlspike 4 25 style`; the host busy with other work):

  | | Guest, warm code cache | Stock .NET | Budget | Prototype, stock |
  |---|---:|---:|---:|---:|
  | Parse the stylesheet | 0.54 ms | 0.57 ms | ≤ 0.5 ms with the index | 0.20 ms |
  | Style every element, cache cold | 5.1 ms | 4.3 ms | ≤ 1.5 ms | 1.05 ms |
  | Restyle 178 elements | 0.125 ms | 0.082 ms | ≤ 0.1 ms | 0.06 ms |

  - Tuning took style-all on stock from 7.9 to 4.3 ms and its allocation from 6.7 to 2.6 MiB per pass. It reused group values in scratch, split the groups, keyed the cache on inherited values, kept `currentcolor` unresolved, and cached substitutions by text.
  - The remaining cost is the model: every computed group is a generic array of values that is specified, computed, compared and copied. The prototype computed a handful of typed fields.
  - The spike's random page is also the cache's worst case: 58 hits in 2,853 elements. Real pages repeat components.
  - Typed groups generated from the registry are the next step. The decision is in §10 and comes before U1.9's budget review.

**U1.4 result (done, 2026-11-29).** The text library (`4-apps/ui/engine/OsNet.Ui.Text`) reads, shapes, breaks and rasterises Latin text as Chromium's own libraries do. The oracles are the host's HarfBuzz 15.0, ICU 78 and FreeType 2.14, called through `ctypes` by `4-apps/ui/tests/tools/text_reference.py` (nothing of them is linked into os.net).

- **Font reader** (`Font.cs`):
  - The tables it reads: `head`, `hhea`, `OS/2` (with the use-typo-metrics rule), `maxp`, `hmtx`, `cmap` formats 4 and 12, and `name` (family).
  - Outlines come from `glyf`, with composites offset and scaled, drawn as HarfBuzz walks TrueType contours.
  - Every glyph id, advance, extent and outline step of 206 characters in all four fonts equals HarfBuzz's.
- **Shaper** (`Shaper.cs`, `Kerning.cs`):
  - Characters to glyphs and advances, then pair kerning: GPOS `kern` (formats 1 and 2, extension lookups, `latn` then `DFLT`), else the `kern` table.
  - The vendored fonts have no default ligatures, so that is all their default shaping does (§10's feature question is settled).
  - The reference pages' texts and the kerning probes shape as HarfBuzz shapes them, glyph for glyph, in all four fonts.
- **Line breaking** (`LineBreaker.cs`, `4-apps/ui/engine/tools/gen-unicode.py`):
  - The data: the Line_Break class and the other properties UAX #14 tests, generated from the UCD 17.0 as ICU carries it.
  - The rules LB1–LB31 in order, including Unicode 15.1's number rules and 16's HH class.
  - All 6,122 cases agree with ICU, which Chromium breaks lines with: every pair of classes with 0–2 spaces, the pages' texts, and probes.
  - South East Asian scripts, which ICU breaks with dictionaries, wait for complex scripts.
- **Rasteriser** (`GlyphRasterizer.cs`):
  - Exact area coverage by font-rs's accumulation method, with FreeType's 16.16 scale, 26.6 coordinates rounded as `FT_MulFix` rounds, and its quarter-pixel curve subdivision.
  - Mask boxes equal FreeType's unhinted smooth masks in all 99 cases (3 fonts, 11 glyphs, 3 sizes). Coverage differs by 0.3/255 on average; a few curve pixels differ by up to 16/255.
- **Atlas** (`GlyphAtlas.cs`):
  - 8-bit pages packed in shelves with a pixel of space around each mask, a dirty rectangle per page for the renderer to upload, and 4 subpixel positions per glyph.
  - When every page is full it starts again empty and bumps a generation.
- **Matching** (`FontSet.cs`): CSS Fonts §5.2. Families come in order, generic ones map to the vendored faces, then style, then the weight order; a bounded cache holds shaped runs.
- **Text port:** the interface the core's layout calls is defined with layout in U1.5, which is its consumer. These are the pieces it wraps.
- **Speed** (stock .NET, the spike's 100 paragraphs of 100 characters; the guest at U1.9):

  | | Engine | SixLabors.Fonts (spike) |
  |---|---:|---:|
  | Shape 10,000 characters | 0.36 ms, 0 B | 0.82 ms, 2 KiB |
  | Find their line breaks | 0.34 ms, 0 B | — |
  | Rasterise 94 glyphs at 16 px | 0.11 ms | 0.06 ms (outlines only) |

- **Tests:** 170 in `4-apps/ui/tests/UiTests`.

**U1.5 result (done, 2026-11-29).** Block, inline, positioned and inline-block layout produce Chromium's geometry exactly, in 1/64 px, on every page without flex.

- **Box tree** (`4-apps/ui/engine/OsNet.Ui/layout/BoxTreeBuilder.cs`): from display. Anonymous blocks wrap inline runs beside blocks; white space alone generates nothing; an inline-block with inline content lays out lines.
- **Block layout** (`BlockLayout.cs`):
  - widths from the containing block, with auto margins, min and max sizes, and box-sizing;
  - heights from content;
  - margin collapsing between siblings, through parents and through empty boxes, stopped by formatting contexts;
  - relative offsets.
- **Inline layout** (`InlineLayout.cs`):
  - The items are text runs, inline box edges, atomic inlines and forced breaks. White space is processed per CSS Text 3, and each run is shaped once through the text port.
  - Breaking is greedy over positions in the container's text, at UAX #14 opportunities; trailing spaces are removed.
  - Line boxes come from each inline box's ascent, descent and half-leading. Lines are aligned by `text-align`, and inline-blocks sit on their last line's baseline.
- **Positioning** (`PositionedLayout.cs`): absolute and fixed boxes after flow, in their containing block, from their insets or static position. Inline-blocks and absolute boxes shrink to fit from min- and max-content widths.
- **The text port** (`ITextPort.cs`): matching, metrics, shaping and breaks, defined by layout, its consumer, and implemented by `OsNet.Ui.Text.TextPort`.
- **Chromium's rounding, found by probing it** (a page of line heights and font sizes):
  - font metrics are whole pixels;
  - a text run's width rounds up to 1/64 px;
  - half-leading rounds down to whole pixels, so a 0.5 px leading goes nowhere at the top and −0.5 becomes −1.
- **Against Chromium:**
  - `01-boxes` and `02-text` match exactly: every element box and every text fragment, including wrapping, kerning, mixed faces, alignment, line height, `white-space: pre` with its zero-width break fragment, and `nowrap` overflow.
  - On `04-panel` everything outside its flex rows matches: the centred panel in vw and rem, the absolute badge, the fixed footer, the shrink-to-fit chips on their baselines, and the clipped paragraph's lines. The rest waits for U1.6.
- **Not yet:** `vertical-align` other than baseline; blocks inside inline elements; floats (none of the pages needs them).

**U1.6 result (done, 2026-11-29).** Flex layout produces Chromium's geometry exactly on all five reference pages, including a new page of the algorithm's corner cases.

- **Not a Taffy port.** Taffy and its fixtures are not available offline, so the algorithm (`4-apps/ui/engine/OsNet.Ui/layout/FlexLayout.cs`) was written from CSS Flexbox 1 §9 and checked against Chromium. The fixtures remain worth adding when a download is approved. The Taffy port stays an option if later pages show gaps; the current code is about 400 lines.
- **What it covers:**
  - rows and columns, reversed or not;
  - `nowrap` and `wrap`, with `row-gap` and `column-gap`;
  - flex base sizes from `flex-basis`, the main size, or max-content;
  - hypothetical sizes clamped by min and max sizes, including the automatic minimum size;
  - flexible lengths resolved with freezing, with shrinking weighted by base size;
  - cross sizes from layout at the resolved main size;
  - `stretch`, `align-self`, and auto margins on both axes;
  - all `justify-content` and `align-content` distributions.
- **Intrinsic widths:** a flex container has its own intrinsic widths. A row's are its items side by side (a wrapping row's minimum is its widest item); a column's are its widest item's. Every box's min- and max-content contributions are now clamped by `min-width` and `max-width` (CSS Sizing 3 §5.2).
- **Chromium's arithmetic, found by probing it:**
  - A flexed size adds its share of the free space rounded to the nearest 1/64 px (`LayoutUnit::FromFloatRound`).
  - Distribution truncates the space before the first item to a layout unit. The space between items is kept fractional and rounded at each position, so 3 units over 2 gaps go 2, then 1.
  - Reversed lines are placed from the physical start, last item first, which decides which item a rounding favours.
  - The alignment properties' `flex-start` and `flex-end` read back as `flow-start` and `flow-end`.
- **New reference page:** `05-flex-cases` covers:
  - `row-reverse` with `space-around`;
  - every `align-self`;
  - wrapped lines with `space-between` and `center`;
  - auto margins on the main and cross axes;
  - max and min freezing;
  - percentage and fixed bases;
  - centred and reversed columns;
  - weighted shrinking against an unbreakable word;
  - `space-evenly`.
- **Not yet:**
  - `baseline` alignment, which acts as `flex-start`;
  - `wrap-reverse`, which acts as `wrap`;
  - `order`;
  - a column container's min and max heights while its lines are resolved.
- **Tests:** 179 in `4-apps/ui/tests/UiTests`.

**U1.7 result (done, 2026-11-29).** Painting turns the laid-out page into a display list in CSS 2.1 Appendix E's order. The list's backgrounds land exactly on Chromium's boxes snapped to pixels.

- **The display list** (`4-apps/ui/engine/OsNet.Ui/paint/DisplayList.cs`):
  - **Commands:** filled rectangles, gradients, border rings, glyph runs, clips and layers. Each command carries its rectangle and corner radii, with side arrays for borders, gradient stops and glyphs.
  - **Contents:** resource ids only. Fonts are text-port ids, and glyphs are ids with whole-pixel origins.
  - **Partitions:** one per stacking context, each a range of the list nested in its parent's.
  - **Reuse:** the arrays are reused across builds. A clip or layer that ends up holding nothing is dropped with its push.
  - **Images:** the image command comes with its first producer, in U1.9.
- **The painter** (`Painter.cs`):
  - **Order:** in each stacking context, its background and border come first, then negative z-index layers. Next come block backgrounds and borders, then inline content with atomic boxes painted whole. Positioned descendants and z-index 0 follow, in tree order, and positive z-index layers come last.
  - **Atomic boxes:** inline-blocks and flex items are painted whole in their parent's foreground phase, which is where Chromium paints them.
  - **Stacking contexts:** opacity, and a z-index on a positioned box or flex item, make one. A translucent inline box gets a layer around its pieces and text.
  - **Clipping:** `overflow` other than `visible` clips content to the padding box, with the inner radii. A layer escapes the clips of boxes outside its containing block.
  - **The canvas:** it takes the root's or the body's background.
  - **Radii and gradients:** radii are scaled down where adjacent ones would overlap. A gradient line runs through the box's centre, corners resolved per CSS Images 3, and stop positions are fixed up.
- **Pixel snapping happens here, once** (the §4.8 open detail), as Chromium snaps:
  - box edges round to the nearest pixel, and sizes follow from the rounded edges;
  - glyph origins round to whole pixels, since the references are rendered without subpixel positioning.
- **Layout changes:**
  - Text fragments now carry their glyphs, font, size and baseline.
  - Fragments and inline-box pieces are kept on their own boxes, so painting needs no lookups.
  - The text port names fonts (`FontName`), because font ids depend on the order of first match.
- **Dump format** (`DisplayListDump.cs`): one command a line, indented in clips and layers, fonts by name, then the partitions. The snapshots are `4-apps/ui/tests/UiTests/snapshots/*.paint.txt`, rewritten with `OSNET_UPDATE_SNAPSHOTS=1` and reviewed by diff.
- **Against Chromium:** on all five reference pages, every block-level element with a background colour fills exactly Chromium's border box rounded to pixels. Glyph placement is checked against the screenshots in U1.8.
- **Speed** (stock .NET on a busy host, the spike's page of 2,852 elements, `htmlspike 4 25 layout FONTDIR`):

  | Stage | Median | Minimum | Allocated | Notes |
  |---|---|---|---|---|
  | Paint | 2.5 ms | 2.0 ms | 10 KiB | 6,259 commands, 33,529 glyphs, 1,048 partitions |
  | Layout | 14.8 ms | 9.5 ms | 13 MB | |

  - **Paint against its 1 ms budget:** reading the style values dominates. Each read is four bounds-checked loads and a 32-byte copy, the cost the typed-groups decision (§10) addresses. Glyph placement costs about 20 ns a glyph.
  - **Layout against its 3 ms budget:** layout allocates per call (inline work state, items, line lists). U1.9 profiles both in the guest before the budgets are revised.
- **Not yet:**
  - text decorations;
  - border styles other than solid, which the renderer decides;
  - positioned descendants of a z-index-auto positioned box or an atomic box, which paint within it rather than in the enclosing context;
  - positioned inline boxes, which paint in flow.
- **Tests:** 190 in `4-apps/ui/tests/UiTests`. Layout and paint tests share one text port and run as one collection, because the port, like the engine, belongs to one thread.

**U1.8 result (done, 2026-11-29).** The renderer draws the reference pages on lavapipe close to Chromium's screenshots: at most 0.104% of a page's pixels differ by more than 32 of 255. RADV draws the same frames within 1 level.

- **The renderer** (`4-apps/ui/engine/OsNet.Ui.Vulkan/UiRenderer.cs`):
  - **Instances and draws:** the display list becomes per-kind instance arrays in storage buffers. Batches are cut where the kind changes, and a frame is one instanced draw per batch.
  - **Two pipelines:**
    - Quads cover fills, linear gradients and border rings, with coverage from signed distances to the rounded box. Corners are elliptical, the inner radii follow the border widths, and per-side colours split at the corners.
    - Glyphs read one pixel of the atlas per pixel of the target (`texelFetch`).
  - **Buffers:** host-visible and mapped, three slots in flight, grown by replacement.
  - **The atlas:** the pages go into one R8 array image. New pages are uploaded whole and changed ones by their dirty rectangle, through a staging buffer per slot.
  - **Shaders:** GLSL, compiled at build time by the samples' `Shaders.targets`, whose class name is now a property.
  - **Simplifications:**
    - a clip is its rectangle, its radii ignored;
    - a layer multiplies its content's alpha, which is exact while that content does not overlap;
    - borders are solid whatever their style.
- **Glyphs:** the core defines the glyph port (`IGlyphCache`), and the text library implements it (`GlyphCache`) over the atlas.
- **Targets** (`UiTargets.cs`) are the public face over the samples' Vulkan glue, which stays internal and is shared as source:
  - **`UiDevice`:** can prefer a device by name, such as llvmpipe.
  - **`UiOffscreen`:** renders a frame and reads it back.
  - **`UiScreen`:** presents through the `VK_KHR_display` swapchain only when asked. It polls the display's size and makes the swapchain anew when the size changed.
  - **Device loss** surfaces as `VulkanException.DeviceLost`.
- **The viewer** (`4-apps/ui/apps/HtmlView`):
  - **What it does:** parses, styles, lays out, paints and renders a file. On the screen it draws a frame only for the first view and after a size change, so an idle page submits nothing.
  - **Off screen:** it renders at `--size` or the page's own viewport, and `--dump` writes a PPM.
  - **Device loss:** a lost device is made anew once, from the page.
  - **Not yet run:** the screen path in the guest. U1.9 puts the viewer on the disk and in the harness. On the host there is no `VK_KHR_display` display, and the viewer says so and renders off screen.
- **Chromium, found by comparing frames:**
  - **Hinting:** Chromium takes hinting from fontconfig, not from `--font-render-hinting`, and fontconfig's default hints. FreeType's v40 interpreter snaps only vertically, so the references had glyphs moved up to a pixel.
    - The harness's fontconfig now asks for unhinted greyscale glyphs, as the engine renders them.
    - The references were made again. Their geometry is identical; only text pixels changed.
  - **Subpixel positioning:** glyphs are placed at quarter-pixel x positions despite `--disable-font-subpixel-positioning`.
    - Glyph origins in the display list are now whole pixels plus a quarter-pixel phase, which picks the rasterisation.
    - The dump writes the phase as `.25`, `.5` or `.75`.
  - **Baselines:** a descent that rounds down takes a pixel from the ascent (Blink's `SimpleFontData`), so baselines sit a pixel higher. Text rectangles keep their height, which is why U1.5's geometry could not see it.
    - The text port now does the same.
    - A new reference page, `06-baselines`, marks baselines with empty inline-blocks.
- **Bold italic:** Chromium synthesised bold on the italic face, which the engine cannot. Liberation Sans Bold Italic is now vendored, the same Fedora 2.1.5 file as the other faces. Synthetic bold and oblique are not done yet.
- **Against Chromium** (`RenderTests`, lavapipe, `OSNET_RENDER_DUMP=1` writes the frames and their differences to `.tmp/ui-render`):

  | Page | Pixels off by more than 8 | Pixels off by more than 32 | Worst |
  |---|---|---|---|
  | `01-boxes` | 0.067% | 0.003% | 51 |
  | `02-text` | 1.606% | 0.104% | 57 |
  | `03-flex` | 0.301% | 0.019% | 55 |
  | `04-panel` | 0.650% | 0.083% | 65 |
  | `05-flex-cases` | 0.339% | 0.002% | 36 |
  | `06-baselines` | 0.085% | 0.001% | 48 |

  - **Budgets:** 2% over 8 and 0.2% over 32.
  - **The residue:** anti-aliasing of thin rounded rings (the chips) and per-glyph rasterisation detail. No text block is offset as a whole.
- **Tests:** 204 in `4-apps/ui/tests/UiTests`. Without Vulkan, the render tests pass and say why.

**U1.9 result (done, 2026-11-29, apart from the style-speed decision below).** The viewer shows the reference pages in the guest and has images. Budgets were measured in the guest and profiled with the nucleus's sampling profiler.

- **Viewer in the guest** (part 1, `9a53c81`):
  - `htmlview` and the engine's assemblies are on the data disk, with the fonts (`/disk/fonts`) and the reference pages (`/disk/pages`).
  - The GPU harness gains four page scenes: `page-text`, `page-flex`, `page-panel` and `page-images`, laid out at 640×400. Their swapchain, scanout and off-screen frames in the Venus guest are bit-identical to host RADV.
  - An idle page submits nothing: each run shows one frame.
- **Inflate** (part 2, `08c3f15`): `System.IO.Compression`'s native zlib shim is in `OsNet.Platform`, for every app, as the user decided (§10).
- **Images** (part 3, `8e1752a`):
  - PNG (every colour type and depth, palettes, tRNS, Adam7), decoded off the UI thread before the first layout.
  - `img` as a replaced box.
  - An image pipeline with premultiplied textures.
  - The reference harness now measures geometry on `load`.
  - The new page `07-images` is within the render budget on lavapipe.
- **Guest measurements:** KVM, 4 CPUs, warm code cache; the spike's page of 2,852 elements (`4-apps/ui/tests/spikes/u1-html/HtmlSpike/run-guest.sh`, `KEEP=1`); the viewer's `--frames N` for steady frames.

  | Stage | Target | Measured (median) | |
  |---|---|---|---|
  | Parse markup | ≤ 0.5 ms | 0.52 ms (min 0.48) | about met |
  | Parse CSS and build the index | ≤ 0.5 ms | 0.53 ms | about met |
  | Style every element | ≤ 1.5 ms | 5.05 ms | missed: decision pending |
  | Restyle a subtree of 178 elements | ≤ 0.1 ms | 0.147 ms | missed |
  | Lay out the page | ≤ 3 ms | 5.2 ms (was 18.8 ms), 4.2 MB allocated | missed |
  | Build the display list | ≤ 1 ms | 0.57 ms, 8 KiB allocated | met |
  | Record, submit and present a frame (panel) | ≤ 0.2 ms CPU | 0.10 ms | met |
  | Record, submit and present a frame (images page) | ≤ 0.2 ms CPU | 0.34 ms (one descriptor bind per image) | missed |
  | Steady frame: paint plus instances | — | 0.03–0.05 ms | |
  | Allocated per frame once warm | 0 B | 1 B on average (≈300 B over 300 frames) | about met |
  | Idle page | 0 submissions | 0 | met |
  | File to first frame, warm | ≤ 50 ms | about 45 ms (`04-panel`: load 33 ms, style 1.6, layout 5.6, paint 1.1, instances 0.9, present 3.7) | met |
  | First use in a process | ≤ 100 ms | about 290 ms on the first run after boot | missed (JIT) |

- **Layout, fixed by profiling** (18.8 → 5.2 ms):
  - **Line-break classes:** `Array.BinarySearch<int>` goes through a generic comparer that os.net's JIT does not devirtualise, and it was ~24% of layout. It is now a direct table below U+3000 and a written-out search.
  - **Text-port caches:** shaping, line breaks, font matching and metrics are now cached by their inputs. Shaping and breaks use span-keyed alternate lookups, so a hit allocates nothing.
  - **Font tables:** fonts keep their table memory, plus a glyph table for the first code points.
  - **Inline layout:** workers, items and line entries are pooled, and prefix sums and source offsets live in shared buffers. Allocation went from 13.5 MB to 4.2 MB.
- **Where layout's time goes now:** reading computed values (`ComputedStyle` indexer, ~7%), rebuilding the box tree every pass (incremental layout is U3), and the glyph arrays kept per text item.
- **Style, profiled for the decision** (§10):
  - ~15% is value computation (`ComputeValues`, `GroupValues`), and ~13% selector matching (`MatchesSimple`, `MatchesFrom`).
  - ~5% is allocation, and ~4% the ancestor filter (`AncestorsMayMatch`).
  - The rest is cascade and custom properties.
  - Typed groups address value computation and the reads in layout and paint, but not matching. On their own they are estimated to reach about 3 ms, not 1.5 ms.
- **Found along the way:**
  - **Blob scanout:** in the Venus guest, the second show of a blob scanout never completes, for the samples too (`run triangle`), so continuous presents hang in acquire. The copy present path (`gpu present copy`) works: 120 frames at 16.6 ms. It was seen while the host GPU was fully busy with other work. It needs a run on a quiet host before it is called a bug of the front end or of QEMU's blob path. Single-frame scenes, which is all the harness shows, are unaffected.
  - **Paint:** layer sorting no longer uses `List.Sort` with a comparer, which allocated a delegate each paint.
- **Tests:** 212 in `4-apps/ui/tests/UiTests`; the render tests now also check that a renderer draws the same frame again through its other slots. 11 in `3-system/common/tests` for the shim.

**U1.10 interim result (2026-11-29).** Typed groups are done and matching is tuned. The 1.5 ms style budget is not reachable by tuning, so the budget goes back to the user.

- **Part 1, compact typed groups** (`801cb25`):
  - **Storage:** groups store an 8-byte `CompactValue` per property, with objects (font lists, gradients) beside them, and compare as memory.
  - **Accessors:** generated typed accessors (`ComputedStyle.g.cs`) give constant-slot reads, and layout and paint read only those.
  - **Guest results:** layout 5.2 → 4.3 ms, paint 0.57 → 0.46 ms with nothing allocated. Style-all 5.05 → 4.9 ms, with allocation 2.7 → 1.9 MB.
- **Part 2** (`0a87455`):
  - a 64-bit ancestor signature, so most filter rejections take one AND;
  - important passes that skip rules with no `!important`;
  - cache keys that allocate only to insert. Restyling a subtree now allocates nothing.

  Style-all is within the host's noise, 4.8–5.5 ms.
- **Part 3, tried and reverted: a cache of computed groups.** Each group was keyed by the rules that declare into it and its inputs: the parent's group, the font size, the custom properties and the flex parent.
  - It hit about 7,500 groups a pass, about 2.6 per element.
  - Measured A/B in one guest process, which the host's load cannot skew, it was slower: 5.1 ms without it, 5.4–5.6 ms with it. Building and looking up the keys cost more than the values it saved.
  - The whole-style cache, by contrast, hits only about 2% of the spike page's elements.
- **Where style's time goes:** the guest profile is flat, with no function above 12% of the pass. Value computation is about 12%. Selector matching is about 25% across `MatchesFrom`, the filter, `MatchesSimple` and class lookups. The cascade's `Apply` is about 6%, and allocation (styles, group arrays, cards) about 8%. That is about 1.8 µs an element.
- **Conclusion:** halving any one part moves the total by less than the host's noise. Reaching 1.5 ms would take a different design, such as the U1 spike prototype's typed declarations applied straight into typed groups, with no generic values in the cascade. That is not tuning.
  - Restyling a subtree, the interactive path (U3), takes 0.12–0.13 ms against its 0.1 ms target, with nothing allocated.
  - The budget is for the user to revise, or the design to change.

**U1.10 result (closed, 2026-11-29).** The user revised the budgets on U1.10's numbers: style-all ≤ 5 ms, restyle ≤ 0.15 ms, layout ≤ 5 ms (§7).
- The cascade redesign that 1.5 ms would need is Tech-Debt S43.
- Continuous presents through blob scanout hanging in the Venus guest is S44.
- With that, U1 is done: static HTML and CSS from a file shown full screen by the managed engine on Vulkan, matching Chromium's references.

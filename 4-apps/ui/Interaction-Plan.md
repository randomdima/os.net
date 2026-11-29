# Interaction plan: U3, interactive HTML without script

This plan details U3 of [UI-Plan.md](UI-Plan.md): everything static HTML and CSS do on their own once a person can point and type.

- **What works without app code:** hover and focus styles, keyboard focus traversal, links between documents on disk, scrolling of overflowing boxes, form controls with their native behaviour, text selection and editing in inputs, and CSS transitions and animations.
- **How it runs:** at the display's rate on Venus, with nothing allocated per frame, and with input shown without the FIFO's queued frames (UI-Plan §2).

It builds on U1's engine ([UI-Engine-Plan.md](UI-Engine-Plan.md)) and U2's input port ([Input-Plan.md](../../3-system/input/Input-Plan.md)). U4's C# control logic and U6's script will sit on the event model and the element behaviours chosen here, so these are shaped for them, while U3's feature set is its own.

Each section fixes a direction and its constraints. Details better decided with the code at hand are listed as open details.

## 1. Starting point

What exists, as of U2's close (2026-11-29):

- **Dirty state exists but only style reads it.**
  - Nodes carry `StyleDirty`, `ChildStyleDirty`, `LayoutDirty`, `ChildLayoutDirty` and `PaintDirty` (`4-apps/ui/engine/OsNet.Ui/markup/Nodes.cs`). Mutations set them: insert, remove, text data, attributes.
  - `StyleEngine.Style` restyles only flagged subtrees. Layout and paint never read the flags.
- **Layout is from scratch:** `LayoutEngine.Layout` builds a new box tree and drops every used value on each call. No measurements are cached.
- **The display list is partitioned by stacking context** (`DisplayPartition`), ready for splicing. The painter still clears it and repaints everything.
- **The renderer rebuilds all instances** on `SetDisplayList`, and clears and redraws the full target each frame.
  - Clips are rectangles carried per instance; layers only multiply alpha.
  - Positions are baked into instances, so a scroll offset or transform cannot be applied without a rebuild.
- **Presentation:** `UiScreen` can ask for MAILBOX. `htmlview` asks for FIFO and draws only when the screen's size changes.
  - Continuous presents through blob scanout hang after the first show in the Venus guest (Tech-Debt S44). The copy path works.
- **Selectors:** `:hover`, `:focus`, `:active`, `:focus-within`, `:focus-visible`, `:link`, `:any-link`, `:visited`, `:checked`, `:disabled`, `:enabled` and `:target` parse to a diagnostic ("comes with U3") that drops the rule. There is no element state.
- **No events, no element behaviours** beyond `img`, no form controls (`input`, `button`, `textarea` and `label` are atoms only), no navigation (`a[href]` is only coloured).
- **No time:** no transition or animation properties, no time units, no `transform`.
- **Input (U2):** `IInputQueue` delivers keys with text and pointer events in screen pixels. `SetCursor` sets the pointer's image. `LayoutEngine.ElementAt` hit-tests in document order, without paint order, clipping or z-index.
- **Budgets (UI-Engine-Plan §7, revised):** style every element ≤ 5 ms, restyle a 200-element subtree ≤ 0.15 ms, lay out the 3,000-element page ≤ 5 ms. The cascade's redesign is Tech-Debt S43.

## 2. Goal and success criteria

- **States:** a page with `:hover`, `:active` and `:focus-visible` rules shows them under the injected pointer and keyboard, matching Chromium's rendering of the same state within U1's tolerance.
- **Focus:** Tab and Shift+Tab walk the focusable elements in document and `tabindex` order. Enter and Space activate them as HTML says.
- **Links:** clicking a link, or pressing Enter on it, loads another document from disk. Fragment links scroll their target into view. Back returns to the previous document at its scroll position.
- **Scrolling:** boxes with `overflow: auto` or `scroll`, and the page itself, scroll with the wheel, the keyboard and their scrollbars. A scrolled frame is drawn without restyle or relayout.
- **Forms:** text inputs and text areas edit with a caret, selection by pointer and keyboard, and the usual editing keys. Buttons, checkboxes, radio buttons (grouped by name) and labels behave natively. `:checked`, `:disabled` and `:enabled` style them.
- **Motion:** `transition` and `@keyframes` animations of colours, opacity, lengths and 2D transforms run at the display's rate on Venus, and stop asking for frames when they end.
- **Cost:**
  - Once warm, a frame of motion allocates nothing.
  - A hover change on the 3,000-element page is restyled, laid out as needed, painted and submitted within a budget proposed after U3.0's measurements (§8).
  - Input is shown in the next frame the display takes, not after two queued ones.
  - An idle page still submits and presents nothing.

**Not goals:** script, network, `select` drop-downs (open decision, §8), IME, a system clipboard shared with other apps, accessibility trees, right-to-left editing, smooth-scroll physics beyond a simple curve.

## 3. Options and recommendations

### 3.1 How much of the pipeline becomes incremental

- **A. Keep full passes and make them faster.** Simple, and the pass results stay trivially consistent. But layout alone is budgeted at 5 ms for the big page: a frame of hover or animation would spend it every time, and scrolling would relayout for nothing.
- **B. Dirty-driven incremental stages throughout,** as UI-Engine-Plan §3.3 and §4.7 planned: box tree kept and rebuilt per dirty subtree, measurements cached by constraints, partitions repainted and spliced, instances rewritten per partition. Fast in every case, and the largest change, with the most room for stale results.
- **C. Classify each change by what it affects, and skip whole stages.** Motion and scrolling never reach style or layout: they change a partition's offset, transform or opacity in the renderer. A restyle compares the old and new computed groups. A change only to paint groups (colours, backgrounds, borders' colours, opacity) skips layout and repaints only the affected partitions. A change to layout groups runs layout.
- **Recommendation: C first, then B's layout caching only where measurements ask for it.** C is what browsers' "repaint only" and "composite only" paths are, and covers hover styles, scrolling and most animations. Layout incrementality is then a measured decision: if a hover that changes a size (a common case for focus rings or bold text) on the big page misses the budget, the box tree and measurement caches come next.

### 3.2 Scrolling and transforms in the renderer

- **A. Bake offsets into instances,** as today, and rebuild a partition's instances on every scroll step. Simple, and costs work in proportion to the scrolled content per frame.
- **B. A transform per partition:** instances refer to a small table of 2D affine transforms and clips, written per frame. Scrolling, transforms and their animations change one entry. Instance data stays as built.
- **C. Cached layers:** a scrolled or animated subtree is drawn once into an image, and motion recomposites the image. The cheapest per frame for heavy content, and it costs memory, a second pass, and quality issues under scaling.
- **Recommendation: B, with C for the cases measurements show need it** (UI-Plan §4.3 already says "where it pays"). B is also what correct hit testing needs: the same transforms map a point back into a subtree.

### 3.3 The event model

- **A. Engine-internal callbacks,** with each behaviour reacting to raw input. Least code, but U4 and U6 would need a second model.
- **B. DOM-shaped events:** pointer, mouse-compatible click, key, focus, input and change events, dispatched along the target's path with capture and bubble phases and cancellable default actions. Events are structs from a pool; listeners are U4's concern, so U3 has only the engine's own default actions as listeners.
- **Recommendation: B, minimal.** It is the model U4's handlers and U6's bindings need, and default actions (activation, focus, editing, scrolling, navigation) are expressed in it once. U3 keeps the set to what its behaviours use.

### 3.4 Form controls

- **A. Controls painted by code** as special replaced elements. Quick to draw, and impossible to style with CSS.
- **B. Controls built from boxes the user-agent stylesheet styles,** with internal anonymous content: a text input is a box holding an editable line, a checkbox a box with a check mark. This is how Ladybird and Blink's shadow trees work, here without exposing the shadow tree.
- **Recommendation: B.** Pages, and later U5's interface, style controls with ordinary CSS; the internal content is the engine's and never part of the document's API.

### 3.5 Presentation for motion

- **The blob scanout path hangs on continuous presents in the Venus guest (S44),** and motion is continuous presentation.
- **Options:** fix S44 before motion; run motion on the copy path (one more copy per frame, which V4 measured as acceptable at 1280×800); or both.
- **Recommendation: investigate S44 at the start of the motion stage, with the copy path as the fallback** so U3 does not wait on it. MAILBOX is used for motion, as UI-Plan §4.3 says.

## 4. Key design decisions and constraints

### 4.1 The UI thread's loop

- **One loop on the UI thread** waits for the earliest of: input, a frame wanted (a change, a running transition or animation), a timer (the caret's blink), a resource finishing, or a stop request.
- **A frame runs the stages in order over what is dirty:** events, style, layout if needed, paint of dirty partitions, the renderer's update, submission.
- **Input events are coalesced per frame** where HTML allows it: pointer moves collapse into one, keys and buttons never do.
- **Time is the frame's time,** one monotonic timestamp per frame that every animation reads, so animations stay in step and tests can drive a fake clock.

### 4.2 Element state and invalidation

- **Element state** (hovered, active, focused, focus-visible, checked, disabled, link) lives in flags on the element, set by input routing and behaviours, never by the document's API.
- **Interactive pseudo-classes become simple selector tests** that read those flags (UI-Engine-Plan §4.4).
- **Invalidation sets:** the stylesheet's feature index records which states, ids, classes and attributes any selector tests, and whether in the subject or an ancestor or sibling position. A state change then marks only the elements whose style can change.
  - A change tested only in subject position dirties that element.
  - A change tested in an ancestor position dirties the subtree.
  - A sibling position dirties the following siblings.
  - The current attribute path, which does not dirty siblings, gets the same treatment.
- **Style changes are classified** by comparing computed groups: paint-only, layout, or box-tree (`display`, content). That classification decides which stages run (§3.1).
- **Hover follows the pointer through hit testing,** and the hover chain is every ancestor of the hit element, as CSS says.

### 4.3 Hit testing

- **Hit testing walks paint order backwards:** stacking contexts by `z-index`, positioned descendants, then normal flow. It respects clips and scroll offsets, and maps the point through each partition's transform.
- **`pointer-events: none`** is in the subset, so overlays can pass clicks through.
- **The result is an element and a point in its coordinates,** which editing (caret placement) and scrollbars need. `LayoutEngine.ElementAt` (I5) is replaced, not extended.

### 4.4 Focus and activation

- **Focusable:** links with `href`, form controls not disabled, and elements with `tabindex`. Order: positive `tabindex` first, then document order, as HTML says.
- **`:focus-visible`** follows the keyboard heuristic: focus moved by the keyboard shows it, focus by pointer does not, except in text inputs.
- **Activation:** a click, or Enter (links, buttons) and Space (buttons, checkboxes), runs the element's default action. A label forwards activation to its control.
- **Focus rings** come from the user-agent stylesheet through `outline`, which joins the property subset.

### 4.5 Documents and navigation

- **The viewer hosts a document session:** the current document, a history list with each entry's scroll positions, and loading of another document by URL relative to the current one (`file:` under `/disk`, UI-Engine-Plan §4.10).
- **Loading a document** replaces the style engine, layout state and display list, and keeps the renderer, its pipelines and the glyph atlas.
- **Fragment links** (`#id`) scroll the target into view and set `:target`.
- **Back and forward** are keyboard shortcuts in the viewer (Alt+Left and Alt+Right), not page content.
- **Linked stylesheets** (`<link rel="stylesheet">`) load through the resource port, since multi-document sets share them.

### 4.6 Scrolling

- **Scroll containers** are boxes with `overflow: auto` or `scroll` (and the root's viewport). Each has a scroll offset kept outside layout, clamped to its scrollable overflow.
- **Scrolling changes the container's partition transform only** (§3.2). Content stays laid out and painted.
- **Input:** the wheel scrolls the innermost container under the pointer that can move in that direction, else its ancestors. The arrows, Page Up/Down, Home/End and Space scroll the focused or hovered container when focus is not in a text control. Scrolling a focused element into view uses the same path.
- **Scrollbars are the engine's,** drawn as classic bars inside the container's border box, hit-tested and draggable. Their look is a user-agent default, styled later.
- **Smooth scrolling** is a short animation on the frame clock; wheel steps are not animated by default (open detail).

### 4.7 Text editing

- **Editable text** lives in `input` (text types) and `textarea`. It is a value string with a caret and a selection, laid out as an inline box, a single line for `input`.
- **Editing keys:** characters from the input port's text, Backspace and Delete, the arrows with and without Shift, Home and End, Ctrl with the arrows for words, Ctrl+A. Dead keys already arrive composed (I4).
- **Pointer selection:** a press places the caret, dragging extends the selection, and a double click selects a word, with word boundaries from UAX 29's word rules or the line breaker's (open detail).
- **The caret blinks** on a timer that asks for frames only while the control is focused, and stops after a while, as platforms do, so an idle focused input goes idle.
- **Clipboard:** cut, copy and paste within the engine's process (Ctrl+X/C/V). A system clipboard is OS work, not U3's.
- **The selection in normal content** (outside inputs) is not in U3 (UI-Plan §5 lists "text selection and editing in inputs").

### 4.8 Transitions and animations

- **CSS Transitions Level 1 and the parts of CSS Animations Level 1 that need no script:** `transition-*` and their shorthand; `@keyframes`; `animation-*` and their shorthand. Timing functions are the keywords, `cubic-bezier()` and `steps()`.
- **Animatable in U3:** colours, opacity, lengths and percentages of the box model and offsets, and `transform`.
- **`transform` joins the subset as 2D only:** translate, scale, rotate and matrix, with `transform-origin`. It creates a stacking context and a partition transform, so transform and opacity animations never relayout.
- **Animated values are applied after the cascade** as an animation layer over the computed style, as CSS orders it. Which stages a frame runs follows from what is animated: opacity and transform composite only, colours repaint, lengths relayout.
- **The time units `s` and `ms`, and `deg`, `rad` and `turn`,** join the value parser.

### 4.9 Rendering for interaction

- **Partition updates:** the renderer rewrites the instances of changed partitions only, in place where they fit, and keeps a transform and clip table per partition (§3.2).
- **Damage:** a frame redraws only the union of damaged rectangles over a persistent target, scissored, and passes them on where the front end can. A hover that changes one button redraws that button.
- **Cached layers** for scrolled content and animated transforms come when measurements show B alone is not enough (§3.2).
- **Presentation for motion is MAILBOX** while anything moves, and the latest frame is shown when the display is ready (S41).
- **Rounded clips** (for `overflow` with `border-radius`) and real layer groups for opacity over overlapping content come with the first page that needs them, not before.

### 4.10 The cursor

- **CSS `cursor`** joins the subset (`default`, `pointer`, `text`, `move`, `not-allowed`, the resize arrows, `none`). The engine maps the hovered element's cursor to images it ships and sets them through `IInputQueue.SetCursor`.
- **A display without a hardware cursor** gets the pointer drawn by the engine as the topmost partition (UI-Plan §4.7). That is a fallback, not the path on virtio-gpu.

### 4.11 The supported subset grows explicitly

- **Every addition is listed:**
  - selectors: the interactive pseudo-classes of §1, `:not()` with a simple argument;
  - properties: `outline`, `cursor`, `pointer-events`, `transform`, `transform-origin`, `transition-*`, `animation-*`, `caret-color`, `accent-color` (if controls use it), `user-select` (inputs only);
  - at-rules: `@keyframes`, `@media` (§4.11.1);
  - `touch-action` (`auto`, `none`, `pan-x`, `pan-y`, `manipulation`), for touch: which pans a touch may make, intersected from the touched element up to the scroller that would move (Pointer Events §9); a drag it may not make reaches the page as pointer events;
  - units: `s`, `ms`, `deg`, `rad`, `turn`.
- **Anything else stays a diagnostic,** as in U1.

#### 4.11.1 `@media`

Added for uidemo's adaptive layout: one page that suits a desktop window, a narrow one and a phone either way up.

- **Subset of Media Queries Level 4:**
  - the media types `all` and `screen` (`print` and others never match); `not` and `only`;
  - the features `width` and `height`, with `min-`/`max-` or the range forms (`<`, `<=`, `>`, `>=`, `=`, either way round), in `px`, `em` or `rem` (an em is the initial 16 px);
  - `orientation`;
  - features joined by `and`, queries by commas; `@media` nested in `@media`.
- **Outside the subset:** a query is reported and matches nothing, as the spec has an unknown one. That covers `or`, `hover`, `pointer`, `aspect-ratio` and resolution.
- **Cascade:** a rule inside `@media` keeps its place in source order. The rule set holds only the rules whose media match the viewport. It is rebuilt when a new viewport size changes what matches, and a resize already restyles the whole document.

## 5. Stages

Each stage is a commit with its own tests, and results go into §9.

| Stage | Content | Proof |
|---|---|---|
| U3.0 | The UI loop and change classification: the loop of §4.1 in `htmlview`, style changes classified by computed groups, paint-only changes skipping layout, partitions repainted and spliced, the renderer rewriting changed partitions only; measurements of each path on the big page | incremental result equals a full pass (display lists and frames) after scripted changes; an idle page does nothing; budgets measured in the guest |
| U3.1 | Events, state and hit testing: hit testing in paint order with clips; the event model and dispatch; hover and active state; interactive pseudo-classes with invalidation sets; CSS `cursor` | synthetic event sequences on stock .NET give the expected targets, paths and states; a hover page in the guest matches Chromium's forced-state references |
| U3.2 | Focus and navigation: focusable elements, Tab order, `:focus` and `:focus-visible`, activation, `outline`; the document session, links, fragments, history, linked stylesheets | Tab order and activation unit tests; in the guest, a click and Enter on links load the next document, Back restores it |
| U3.3 | Scrolling: scroll containers and offsets, partition transforms in the renderer, wheel and keyboard scrolling, scrollbars, scroll into view; fragment links scroll | scrolled frames match Chromium's scrolled references; a scroll frame runs no style or layout and allocates nothing |
| U3.4 | Form controls: user-agent styles and internal content for button, checkbox, radio, text input, text area and label; their state and default actions; `:checked`, `:disabled`, `:enabled` | controls render like Chromium's within tolerance; clicks and keys change state as HTML says; radio groups |
| U3.5 | Text editing: caret, selection by keyboard and pointer, editing keys, the in-process clipboard, the caret timer | editing sequences on stock .NET give the expected value, caret and selection; typing in the guest through QMP shows the text |
| U3.6 | Transitions and animations: properties and `@keyframes`, the animation layer over computed style, the frame clock, `transform` and `transform-origin`; MAILBOX while moving; S44 investigated, the copy path as fallback | animations sampled at fixed times on a fake clock match expected values; in the guest an animation runs at the display's rate with nothing allocated per frame |
| U3.7 | Damage and measurement: damage-limited redraw over a persistent target; cached layers if U3.3 or U3.6 measured a need; input-to-shown latency and frame times recorded as baselines; the result section | latency, frame-time and allocation numbers recorded on a quiet host; budgets met or revised with the user |

- U3.0 comes first: every later stage relies on its loop and its partial updates.
- U3.2 and U3.3 can overlap after U3.1.
- U3.4 needs U3.2's activation; U3.5 needs U3.4's text input.
- U3.6 needs only U3.0 and can start in parallel with U3.1.

## 6. Risks and failure modes

- **Stale results from partial updates.** Every skip (layout skipped, partitions kept, instances kept) can leave something old on screen. Mitigation: the "incremental equals full" check after every scripted change, on stock .NET, from U3.0 on.
- **Invalidation misses:** sibling combinators and `:focus-within` reach beyond the subject. Mitigation: the feature index records positions, and tests cover each combinator with each state.
- **The cascade's speed (S43).** A hover that restyles a large subtree on the big page may miss the frame. Mitigation: invalidation sets keep subtrees small; S43 becomes a gate if U3.0's measurements say so.
- **Layout cost for layout-affecting hovers.** Change classification does not help when the change is a size. Mitigation: measured in U3.0, with box-tree and measurement caching (§3.1 B) as the next step.
- **Continuous presentation (S44).** Motion may hang on blob scanout. Mitigation: the copy path (§3.5).
- **Venus frame times move with the host's GPU load.** Mitigation: frame rates and latencies are judged on a quiet host only, as the GPU baselines are.
- **Text editing's long tail** (word boundaries, grapheme clusters, selection across wrapped lines). Mitigation: Latin text and single-line inputs first, text areas after; the set of keys is listed, not "everything platforms do".
- **References for states.** Chromium can force `:hover`, `:focus` and `:active` through its DevTools protocol, and scroll and focus through page script in the reference tool only. Mitigation: `4-apps/ui/tests/tools/ui_reference.py` gains state scripts per reference page. Where Chromium's native control look differs from ours by design, controls are compared by geometry, not pixels.
- **Scope creep:** `select`, IME, drag and drop, context menus. Mitigation: §2's not-goals; each needs a decision.

## 7. Test intentions

- **On stock .NET, in `make check`:**
  - incremental equals full: display lists and lavapipe frames after scripted mutations, state changes, scrolls and animation steps;
  - hit testing against expected targets on pages with stacking, clipping, scrolling and transforms;
  - event paths, default actions and their cancellation, on synthetic sequences;
  - focus order and activation;
  - editing sequences: value, caret and selection after each key or pointer action;
  - animation values at fixed times on a fake clock, and transitions started and reversed mid-way.
- **References:** Chromium renders each interactive reference page in its states (forced pseudo-classes, scroll positions, focus, filled inputs), and our frames compare with them as U1's do.
- **In the guest, with QMP injection and VNC readback:**
  - hover and click on a page change its look;
  - Tab and Enter navigate;
  - the wheel scrolls;
  - typing edits an input;
  - an animation runs.

  Each step checks the frame and the counters: frames, submissions, allocations.
- **Measured and recorded:**
  - restyle, relayout, paint and update times after a hover change on the big page;
  - frame times while scrolling and animating;
  - input-to-shown latency (an injected event's timestamp to the present that shows it);
  - allocation per frame.

  All judged on a quiet host.

## 8. Open decisions

- **`select`:** in U3 (a list box, then a drop-down drawn as a top-layer partition) or deferred to U5, where the OS interface needs it.
- **Layout incrementality:** whether the box tree and measurement caches (§3.1 B) are needed in U3, decided by U3.0's and U3.1's measurements.
- **Cached layers:** whether scrolling or animation needs them (§3.2 C), decided by U3.3's and U3.6's measurements.
- **Word boundaries for editing and double click:** UAX 29 tables generated like the line breaker's, or the line breaker's opportunities as an approximation.
- **Smooth scrolling:** whether wheel steps animate, and the curve.
- **Scrollbars:** classic or overlay, and whether `scrollbar-width` and `scrollbar-color` join the subset.
- **History UI:** shortcuts only, or a minimal viewer bar (it is the viewer's, not the engine's).
- **The event model's surface for U4:** which events and properties U3 already exposes publicly, and which stay internal until U4 designs its handlers.
- **The budget for a hover frame** on the big page (restyle, layout when needed, paint, update, submit), proposed after U3.0's measurements and set with the user.

## 9. Results

**U3.0 result (done, 2026-11-29).** Style changes are classified, and a paint-only change skips layout. A view with nothing dirty does nothing. htmlview draws only when the page changed.

- **Classification:**
  - `properties.txt` marks the paint-only properties: colours, backgrounds, radii, opacity, visibility, z-index, text decoration. The generator turns them into a mask per computed-style group.
  - `ComputedStyle.Compare` says what a restyle changed (`StyleChange` None, Paint or Layout), comparing groups by reference and then slot by slot.
  - `StyleEngine.Style` marks an element for layout, for paint only, or for nothing, and reports the largest change.
  - `NodeFlags` gained `ChildPaintDirty`, so the document's flags tell a frame which stages to run.
- **`DocumentView`** (in `OsNet.Ui`) runs a frame's stages over a document: style what is dirty; lay out on a layout change or a new viewport; otherwise re-point the boxes at their elements' new styles (`LayoutEngine.RefreshStyles`) and keep layout's results; then paint. htmlview's page runs through it, and its loop presents only when something changed.
- **Tests:** `IncrementalTests` apply each change to a laid-out view and to a fresh one before its first pass, and compare the display lists, on all seven reference pages. The changes are paint-only properties on every third element, layout properties, an inherited colour reaching text and anonymous boxes, and a text change. They also check that nothing dirty, or a restyle to the same values, changes nothing, and that a new size lays out again.
- **Measured** with `htmlview --changes N --target ID` on the spike's page (2,852 elements; `htmlspike 4 1 page PATH` writes it), changing the style attribute of the `toggle` section, which has a few hundred descendants. Venus guest under KVM, on the screen, warm, mean of 100 changes:

  | Change | Style | Layout | Paint | Instances | Frame | Allocated |
  |---|---|---|---|---|---|---|
  | Paint-only (background) | 0.51 ms | — | 0.52 ms | 0.07 ms | 0.06 ms | 130 KB |
  | Layout (padding) | 0.48 ms | 4.78 ms | 0.49 ms | 0.07 ms | 0.08 ms | 4.5 MB |

  - A paint-only change costs about 1.2 ms of the UI thread; a layout change about 5.9 ms, within a 60 Hz frame but nowhere near free.
  - The restyle includes parsing the style attribute, so it is above the 0.15 ms class-toggle budget.
- **Decided by these numbers:**
  - **Partition splicing and partial instance updates are not needed yet.** Repainting the whole list costs about 0.5 ms, and the renderer culls to the viewport (16 quads and 272 glyphs here), so its update costs 0.07 ms. They stay with U3.7 for when damage-limited redraw needs them.
  - **Layout's allocations are the open cost.** A layout change allocates 4.5 MB, because the box tree and its used values are built anew. That is acceptable for a hover, and not for animating a length every frame: §3.1 B (keeping the box tree, caching measurements) comes back at U3.6 if animations of lengths are to run without collections.
- **The hover-frame budget (§8), proposed:** at most 2 ms of the UI thread for a paint-only change and at most 8 ms for a layout change, on this page in the guest. It is to be confirmed with the user.

**U3.1 part 1 result (2026-11-29).** Element state, the interactive pseudo-classes with invalidation, hit testing in paint order, and pointer interaction in the engine and in htmlview.

- **State:** `ElementState` flags on elements (Hover, Active, Focus, FocusVisible, FocusWithin). `:hover`, `:active`, `:focus`, `:focus-visible` and `:focus-within` are selector tests that read them. The other interactive pseudo-classes still drop their rule, with a diagnostic pointing at the later stages.
- **Invalidation:** the rule set indexes every compound that tests a state. `StyleEngine.StateChanged` marks only the elements that such a compound matches when its state tests are ignored.
  - A subject or ancestor position marks the element, whose restyle reaches its subtree.
  - A sibling position marks the following sibling, or all of them.
  - A hover with no rule that can match restyles nothing; `.tip:hover + .note` restyles only the note.
- **Hit testing:** the painter records hit regions in paint order: border boxes, inline pieces, and text fragments marked as text. Each carries the clip in effect. `DisplayList.HitTest` takes the last region holding the point, so z-index, positioned layers and overflow clips decide as they do when painting.
  - `pointer-events: none` and `visibility: hidden` make no regions; `pointer-events` joined the subset.
  - Rounded clips hit as rectangles.
  - `LayoutEngine.ElementAt` (I5) is gone.
- **`Interaction`:**
  - Pointer moves, presses and releases are hit-tested. The hover chain and, for the primary button, the active chain move with them, and the style engine hears of each state change.
  - A click goes to the nearest common ancestor of the press and the release.
  - The resolved `cursor` (`auto` is `text` over text, else `default`) is exposed. `cursor` joined the subset, and the user-agent sheet gives `a[href]` the pointer.
  - Events are reported through `Dispatched`; listeners and default actions come with U3.2.
- **htmlview:**
  - Input-port events go to the interaction, with moves coalesced to the last of each batch. Hover and active styles redraw through `DocumentView`, and clicks are printed as before (`click Left at 100,30 on div.row.fixed` in the Venus suite).
  - The cursor's image follows the CSS cursor: a hand for `pointer`, an I-beam for `text`, hidden for `none`, the system arrow otherwise.
- **Tests:**
  - `HitTestTests` covers the deepest box, padding, the canvas, relative offsets, z-index against tree order, overflow clips, `pointer-events: none`, hidden boxes, and text.
  - `InteractionTests` checks four things:
    - A hovered card equals the same rule written as a class, repainted without layout.
    - A state change restyles only what can match.
    - Active state and click targets follow the press and release.
    - The cursor follows the hovered element.
  - The Chromium style dumps were regenerated for the two new properties.
- **Left for part 2:** Chromium references for the states and the guest check through VNC. The reference tool drives Chromium's command line, which cannot force `:hover`, so it will render state variants with the page's state selectors rewritten to an attribute it sets on the chain.

**U3.1 result (done, 2026-11-29).** Part 2 adds Chromium references for interaction states and the check in the guest.

- **References for states:** a page names its states with `<meta name="osnet-state" content="NAME STATES #ID">`. `4-apps/ui/tests/tools/ui_reference.py` renders each as `PAGE.NAME.png`, with the page's `:hover` and `:active` rewritten to attribute selectors and a script setting the attributes on the element and its ancestors. That is what those pseudo-classes match, since the command line cannot force a pseudo-class. The manifest records each state's digest, and `check` compares them.
- **`08-states.html`** covers four states:
  - a card hovered, with a descendant restyled through it;
  - a bar whose hover restyles the next sibling;
  - a button held down (`:active` over `:hover`);
  - a link hovered.
- **`RenderTests.StatesMatchChromium`** reaches each state through `Interaction`: the pointer just inside the element's border box, and the button pressed for `:active`. It renders on lavapipe and compares with Chromium within U1's budgets: 0.48–0.53% of pixels differ by more than 8 and 0.02–0.08% by more than 32, against 2% and 0.2%.
- **Venus suite:** htmlview shows `08-states.html` at 1280×800, and the tablet moves through QMP. Read back through VNC:
  - the card's padding goes from white to its hover colour;
  - the button takes its hover colour, then its `:active` colour while the left button is held;
  - releasing it prints the click on `div#button.button`.

  All pixels are exact.

**U3.2 result (done, 2026-11-29).** Focus, activation and links, in the engine and in the viewer.

- **Focus (`Interaction`):**
  - Tab and Shift+Tab walk the sequential order: positive `tabindex` first, then document order, skipping negative `tabindex` and what is not rendered. Past the last element the focus leaves the document; the next Tab starts again.
  - A press focuses the nearest focusable element, or clears the focus.
  - Keyboard focus is `:focus-visible`; a press's is not. `:focus-within` follows on the ancestors.
  - Focusable means links with `href`, `button`, `input`, `textarea` and anything with a `tabindex`; `disabled` comes with U3.4.
- **Activation:**
  - A click, or Enter on a focused link or button, runs the default action. Space activates a focused button on its release, as HTML does.
  - Following a link raises `NavigationRequested` with the `href`. A fragment of this document sets `:target` instead (scrolling it into view is U3.3's).
  - Listeners, and with them cancellation, are U4's.
- **Selectors and properties:**
  - `:target` is a state.
  - `:any-link` and `:link` match `a` and `area` with an `href`. `:visited` parses and never matches, so lists naming it keep their other selectors.
  - `outline-style`, `outline-width`, `outline-color`, `outline-offset` and the `outline` shorthand are paint-only. The painter draws outlines after all the content of their stacking context (Appendix E step 10), following the border radii grown by the offset.
  - The user-agent sheet gives `:focus-visible` a 2 px solid ring. Chromium's `auto` ring differs by design, so references style their own.
  - Chromium keeps `outline-width` when the style is `none` (CSS UI 4 no longer zeroes it), and so does the engine.
- **The viewer's session (htmlview):**
  - It keeps a history of documents. A link loads its target relative to the current document, along with that document's `<link rel="stylesheet">` sheets. Alt+Left and Alt+Right go back and forward.
  - Pages share the text port and glyph cache. The renderer stays, swapping only its images (`UiRenderer.SetImages`).
  - A URL's fragment sets `:target` on load.
  - Keys from the input port reach the interaction.
- **Tests:**
  - `FocusTests` covers Tab order with `tabindex`, unrendered elements and wrapping; focus-visible and focus-within with the repaint they cause; focus on press; links by click and Enter; fragments and `:target`; Space on a button; `:link` and `:visited` lists.
  - `08-states.html` gained a keyboard-focus state, and `RenderTests` reaches it by Tab and matches Chromium: 0.48% of pixels over 8, 0.03% over 32.
  - The Venus suite runs htmlview on `08-states.html` and, with the virtio keyboard and tablet, does three things, each load seen in its output:
    - Tab and Enter follow the link;
    - Alt+Left comes back;
    - a click follows it again.

**U3.3 part 1 result (2026-11-29).** Scrolling in the engine: offsets, painting, the wheel, keys and scrolling into view.

- **Offsets** (`ScrollState`, held by `DocumentView`) are whole pixels per scroller, kept apart from layout. A scroller is the root, for the viewport, or a box with `overflow` auto or scroll. Changing an offset marks the document for paint only, and every layout clamps the offsets to the new ranges.
- **Ranges** (`LayoutEngine.ScrollRange`) come from the scrollable overflow:
  - descendants' boxes, inline pieces and text fragments;
  - a clipping descendant as its border box;
  - fixed boxes not at all;
  - the end padding after them.

  The viewport's range covers the root's margin box and its overflow.
- **Painting moves a scroller's content by its offset** inside its clip. The viewport's offset moves the document, but not fixed boxes: they take their place from layout. Layer clips are found through scrolled ancestors, and hit regions follow automatically.
  - **Measured decision:** a scroll repaints the list (about 0.5 ms on the big page, U3.0) rather than moving partitions through a transform table (§3.2 B). That table waits for U3.7, if its measurements ask for it.
  - Absolute boxes whose containing block is outside a scroller still move with it, a simplification.
- **`Interaction`:**
  - The wheel (60 px a notch) scrolls the innermost scroller under the pointer that can still move that way, then those further out.
  - Arrows (40 px), Page Up/Down (the client height less 40 px), Space and Shift+Space, Home and End scroll the focused element's scroller, else the hovered one's, else the viewport. A focused button keeps Space, and a text field its keys.
  - `ScrollIntoView` aligns a fragment target's top (`SetTarget`) and brings keyboard focus into view by the least scroll, innermost scroller first.
- **htmlview** passes the wheel on and applies a loaded page's fragment once the page is laid out.
- **Tests:** `ScrollTests` covers six cases:
  - ranges;
  - the wheel chaining from a box to the viewport, with only a repaint;
  - hit tests following the offsets;
  - fixed boxes staying put;
  - Page Down, End, Home and arrows on the hovered box;
  - fragments to the top, focus into view, and clamping after content shrinks.
- **Left for part 2:** overlay scrollbars (drawn while the pointer is over a scroller, draggable). **Part 3:** Chromium references for scrolled states and the guest check.

**U3.3 part 2 result (2026-11-29).** Overlay scrollbars.

- **Overlay, not classic (§8):** a scroller under the pointer shows a rounded, translucent black thumb, 8 px thick and 2 px inside its padding edge, for each direction its content overflows. The viewport's thumb sits at the screen's edge.
  - Thumbs take no layout space, so they match Chromium's references, which hide scrollbars.
  - They show only on hover, so still frames without a pointer have none.
  - They are painted with the outlines, after their stacking context's content. A scroller's hover change repaints it even when no selector tests `:hover`.
  - A thumb's length is in proportion to what shows, at least 20 px (`ScrollState.Thumb`).
- **Dragging:** a thumb is a hit region of its own (`HitPart.VerticalThumb`, `HorizontalThumb`). A primary press on it captures the pointer: moves set the offset in proportion to the track, wherever the pointer goes, until the release. It neither focuses, activates nor clicks.
- **Test:** `ScrollTests` covers three things:
  - the thumb appears on hover;
  - a drag of 20 px moves the offset by 20 × range ÷ (track − thumb), and one far outside clamps;
  - leaving the box removes its thumb, while the viewport's shows.

**U3.3 result (done, 2026-11-29).** Part 3 adds Chromium references for scrolled states and the check in the guest.

- **References:** a state `NAME scroll #ID X Y` (or `scroll viewport X Y`) renders the page with that element, or the viewport, scrolled.
  - An element is scrolled by a script (`scrollTo`).
  - The viewport is not: headless `--screenshot` paints nothing after `window.scrollTo`. The tool moves the root relatively (`top: -Y`) instead, which shows the same picture: the document moves, fixed boxes and the canvas stay, and layout does not change.
- **`09-scroll.html`:** a fixed header, a list scrolling in a 160 px box, and a page taller than the viewport, with a list state and a page state.
  - Its layout, styles and frame match Chromium like every page.
  - `RenderTests` sets the same offsets through `ScrollState` and matches Chromium's scrolled screenshots: 0.32% and 0.19% of pixels over 8, 0.02% and 0.01% over 32.
- **Venus suite:** htmlview shows `09-scroll.html` at 1280×800. Read back through VNC:
  - one wheel notch through the tablet moves the list 60 px: a pixel on the third row is then on the fourth;
  - End, with the pointer off the list, brings the page's green end into view.

  All pixels are exact.

**U3.4 part 1 result (2026-11-29).** Form controls in the engine: their boxes, state and activation.

- **State (`FormControl`, on the element):**
  - A control's value and checkedness start from its attributes (a text area's from its text, less a leading newline) and then follow the person.
  - `:checked` is an element state; `:disabled` and `:enabled` read the `disabled` attribute of `button`, `input` and `textarea`.
  - Controls are made when a `DocumentView` is, so the `checked` attributes count from the first style.
- **Boxes (§3.4 B):** controls are atomic boxes the user-agent sheet styles, with internal content the document never sees.
  - A text field or text area holds its value as an anonymous text box, or its placeholder while empty, painted `#757575`. An `input` button holds its value as its label.
  - Checkboxes and radio buttons are empty 13 px boxes. With `appearance: auto` (the user-agent sheet's, on controls; `none` initially, as in Chromium) a checked one gets a mark: a filled square or a dot in Chromium's accent colour. With `none` its look is the page's.
  - Hidden inputs make no box.
- **Sizes:** a field with an auto width is `size` (20) columns wide and a text area `cols` (20), measured in "0"s (the `ch` unit; HTML uses the font's average character width). A text area is `rows` (2) lines high.
- **The user-agent sheet's controls** are close to Chromium's defaults:
  - fonts of 13.333 px;
  - inset 2 px borders and 1 px × 2 px padding on text controls;
  - outset buttons on `#efefef`;
  - `white-space: pre` and clipping on fields;
  - monospace, pre-wrapped and scrolling text areas.
- **Activation (`Interaction`):**
  - A click on a checkbox toggles it; on a radio button it checks it and unchecks the others of its name. Each raises `Change`.
  - A label passes its click, and the focus, on to its control (named by `for`, else the first inside), once even when the click was on the control itself.
  - Space, on its release, activates buttons, checkboxes and radio buttons; Enter activates input buttons too.
  - Disabled controls take no focus and get no click.
  - A text control shows its focus even when pressed, and keeps its keys: no scrolling with them.
- **htmlview** prints each change (`change on input#box: checked`).
- **Tests:** `FormTests` covers:
  - sizes by `size`, `cols` and `rows`;
  - value, placeholder and text area text;
  - checkbox toggling by click and by Space's release, with `:checked + span` and the marks (none for `appearance: none`);
  - radio groups;
  - labels by `for` and by nesting;
  - disabled controls out of Tab and clicks;
  - a field's focus and keys.

  The Chromium style dumps gained `appearance`.
- **Left for part 2:** Chromium references for controls the page styles (`appearance: none`) and the guest check. Typing into fields is U3.5's.

**U3.4 result (done, 2026-11-29).** Part 2 adds Chromium references for controls the page styles, the layout they needed, and the check in the guest.

- **`10-forms.html`:** text fields (one with a placeholder), a text area, a checkbox, radio buttons with labels, and two buttons (one disabled), all `appearance: none` and styled by the page. States `check-terms` and `check-large` come from a new state kind, `NAME check #ID`: Chromium checks by script, the test by a click.
- **Matching Chromium took:**
  - **User-agent rules:**
    - labels `cursor: default`; text controls `cursor: text`;
    - fields `overflow: clip`, checkboxes and buttons `visible`;
    - control fonts Arial at 13.3333 px;
    - buttons `border-box`;
    - `appearance` initially `none`, and `auto` only on controls.
  - **White-space:** a field's computed `white-space` stays `normal`, as in Chromium, while its internal text is laid out `pre` (`LayoutBox.WhiteSpace`).
  - **`checked` attributes** reach the state at the style engine's first pass, so every user of the engine sees them.
  - **`vertical-align` on atomic inlines**, which U1 lacked:
    - `middle` puts the box's midpoint half the parent's x-height above the baseline. The x-height is OS/2's `sxHeight`, newly in `FontMetrics`; Chromium rounds the half to the nearest 1/64 px.
    - `text-top`, `text-bottom` and lengths are supported. `top`, `bottom`, `sub` and `super` stay on the baseline.
  - **The inline-block baseline:** an inline-block that clips its overflow (a text area) has its baseline at its bottom margin edge (CSS 2.1 §10.8.1); text fields keep their text's.
- **Results:**
  - Geometry matches Chromium exactly on all ten reference pages. 08 and 09 now join the exact-geometry test too.
  - The forms frame and both checked states differ from Chromium by 0.44% of pixels over 8 and 0.02% over 32. The worst pixel is Chromium's text-area resize grip, which the engine does not draw.
- **Venus suite:** a tablet click on the checkbox turns it from white to the page's `:checked` blue, read back through VNC, and a click on the "Large" label checks its radio button. Both changes are printed. The suite's other htmlview steps pass alongside it.

**U3.5 part 1 result (2026-11-29).** Editing text by keyboard: the model, the keys, the caret and selection, the blink.

- **Model (`FormControl`):**
  - A selection from an anchor to a focus, in UTF-16 positions that never split a surrogate pair.
  - `Insert` replaces the selection; a field drops line breaks. `Delete` removes the selection, a character, or a word.
  - Word steps are runs of letters, digits and underscores (§8's open decision, decided simple: not UAX 29). Lines are between line breaks in a text area and the whole value in a field.
- **Keys (`Interaction.KeyDown`, which now takes the key's text):**
  - Text replaces the selection. Enter breaks a text area's line.
  - Backspace and Delete remove a character, or a word with Ctrl.
  - Left and Right move the caret (collapsing a selection first), by words with Ctrl, extending with Shift.
  - Home and End go to the line's ends, the text's with Ctrl. Up and Down keep the column in characters, line to line in a text area.
  - Ctrl+A, C, X and V select all, copy, cut and paste, through `Interaction.Clipboard`: one string for the process (§4.7).
  - Each edit raises `Input`; `Change` comes when an edited control loses the focus, as HTML commits it. Tab into a field selects its text.
- **Painting:**
  - The selection is a highlight (Chromium's focused colour) behind the glyphs.
  - The caret is a 1 px line in the text's colour, in the fragment that holds its position, else the one ending there.
  - A field's text moves by the least that keeps the caret in view (`FormControl.ScrollX`, worked out as the field is painted after a move) and never shows empty space past its end.
- **The blink:** `Interaction.Tick` turns the caret on and off every 500 ms for 10 s after the last key or move, then leaves it on. It returns how long the viewer may wait, so an idle focused field goes idle. htmlview waits no longer than that, and passes keys' text on.
- **Tests:** `EditingTests` covers:
  - Tab's selection replaced by typing, with `Input` events, glyphs and the caret;
  - character and word moves, deletes and selection;
  - the clipboard between fields;
  - a text area's lines, Enter, Up and Down;
  - the blink on a fake clock;
  - `Change` on blur only after an edit;
  - a narrow field scrolling to the caret and back;
  - a surrogate pair as one character.
- **Left for part 2:** the caret and selection by pointer (press, drag, double click), and the check in the guest.

**U3.5 result (done, 2026-11-29).** Part 2 adds the caret and selection by pointer, and the check in the guest.

- **A press** in a text control puts the caret at the character boundary nearest the point. The line is the one under the point, or the nearest above or below the text. The point is mapped through the control's painted region and its scrolled text: a field's `ScrollX`, or a text area's scroll offset.
- **A drag** with the primary button extends the selection, captured until the release.
- **A double click** (two presses within 500 ms and 4 px) selects the word there, or the run of other characters.
- **Tests:** `EditingTests` covers a press at a boundary, a drag past the start, a double click on a word, and a press on a text area's second line.
- **Venus suite:** a tablet click at the end of `10-forms.html`'s Name field, then " Jr" typed on the virtio keyboard (Shift for the capital) and Tab, which commits it: htmlview prints `change on input#name.field: value 'Jane Doe Jr'`.

**U3.6 part 1 result (2026-11-29).** CSS transitions and animations in the engine, for colours, opacity, lengths and numbers.

- **Values:**
  - New kinds: times (`s`, `ms`, as seconds); timing functions (the keywords, `cubic-bezier()`, `steps()` with every position); comma-separated lists (`ValueList`, compared item by item, so equal lists share groups).
  - The `transition-*` and `animation-*` longhands are lists, in a `motion` group of their own.
  - `transition` and `animation` expand comma-separated items in any order: a first time is the duration, a second the delay, and an animation's name is whatever identifier nothing else takes.
  - `transition-property` names longhands or shorthands (expanded); unknown names are kept and match nothing.
- **`@keyframes`:** `from`, `to` and percentage offsets, several per keyframe. Animation properties inside are ignored, and a later rule of a name wins. Other at-rules are still reported and ignored.
- **`Animations`:** the animation layer, one per `DocumentView`.
  - A restyle (`StyleEngine.Restyled`) starts a transition for each property that changed, is listed in `transition-property`, has a duration or delay, and interpolates. It starts and stops animations by `animation-name`.
  - Each frame, `Apply` writes the values at the frame's time into the element's shown style: a private copy of its cascaded style in which only the animated groups are its own. Frames therefore allocate nothing.
  - Paint-only properties then repaint, others lay out again. An inherited property restyles the descendants in a second style pass, so they inherit the animated value.
  - Transitions apply over animations, as the cascade orders them. Delays and fill modes are kept, along with iteration counts (fractional and infinite) and the four directions. A keyframe interval is eased by the animation's timing function.
  - Colours mix in premultiplied sRGB. Lengths, percentages and numbers interpolate linearly. Other values flip halfway in animations and do not transition.
  - An interrupted transition restarts from where it is (no reversing shortening).
- **`DocumentView.NeedsFrames`** says something moves. htmlview then draws frame after frame, paced by presentation, and waits for input again once everything has ended or holds.
- **Tests:**
  - `AnimationTests` covers shorthands into lists, keyframes, invalid times, easing curves, a colour and a delayed width transition (repaint, then layout), an alternating animation with fill modes, an inherited colour reaching a child, and zero bytes allocated per animated frame once warm.
  - The Chromium style dumps gained the motion longhands, and they match.
- **Left:** `transform` and `transform-origin`, which need the renderer to draw transformed primitives (part 2); presentation for motion with MAILBOX and S44 or the copy path, and the check in the guest (part 3).

**U3.6 part 2 result (2026-11-29).** 2D transforms through the whole pipeline.

- **CSS:**
  - `transform` takes `none` or translate, translateX, translateY, scale, scaleX, scaleY, rotate and matrix. Angles can be given in deg, rad, grad or turn.
  - `transform-origin` takes one or two positions: keywords, lengths or percentages.
  - Lengths compute to px; percentages stay, for the box.
  - Both properties are paint-only.
  - Chromium's computed `transform` (the functions composed, as `matrix(...)`) matches. `transform-origin`, which Chromium resolves against the box in px, joins the layout-resolved properties the style test skips.
- **Paint:**
  - A transformed box is a stacking context (CSS Transforms 1 §3). Its context is painted inside `PushTransform`/`PopTransform` with its matrix: its functions about its origin, composed with any enclosing transform (`Affine`).
  - Clips pushed inside a transform are in its coordinates. The transform keeps the target clip in force where it was pushed; nested transforms keep the outermost's, a simplification.
  - Hit regions record their transform and are tested through its inverse.
- **Renderer:**
  - Instances carry a transform index into a new table (binding 5): matrix, inverse, scale and outer clip. Entry 0 is the identity, which takes the shaders' old path exactly, so untransformed frames are unchanged.
  - A transformed quad covers its transformed rectangle with a pixel's margin and computes its distances in its own coordinates, scaled to pixels.
  - A transformed image samples through the inverse.
  - A transformed glyph samples its mask bilinearly, unless the transform only scales uniformly and translates. Then the glyph is rasterised at the scaled size and placed untransformed, as browsers rasterise text at its final scale. That took a hovered card's ×1.1 from 0.203% to 0.148% of pixels over 32 against Chromium.
- **Animation:** transforms interpolate function by function when their functions match, and `none` becomes the other side's functions at their identity. A transform's frame allocates its interpolated list: it is the one animated value with an object.
- **Geometry references:** the reference tool reads computed styles first, then switches transforms off while it measures boxes, because the engine's geometry is layout's.
- **`11-transforms.html`:** translated, rotated, scaled and combined boxes with text, a rounded one and a rotated border ring, and a hover state that scales a card.
  - Geometry matches exactly and styles match.
  - Frames differ from Chromium by 0.75% (0.78% hovered) of pixels over 8 and 0.14% (0.15%) over 32, within the budgets. The differences are transformed edges and rotated text.
- **Tests:** a hit through a 90° rotation; a transform transition interpolating `none` to `translateX(100px) rotate(90deg)` with only a repaint.
- **Fixed on the way:** list and transform grammars now copy the parser's component list before splitting a function's arguments into it.

**U3.6 result (done, 2026-11-29).** Part 3 covers motion in the guest: frames at the display's rate and what they allocate.

- **No allocation per animated frame, transforms included:**
  - A running transform writes into a list of its own, rewritten in place each frame.
  - Keyframe values are computed once per element and kept until it restyles.
  - A transition's `none` side is expanded once, at its start.
  - `AnimationTests` checks a spinning `rotate()` at 0 B a frame once warm. An xunit assertion inside the measured loop had allocated, so the check counts and asserts after the loop.
- **`motion.html`** (in `4-apps/ui/tests/motion`, on the guest's disk, not a reference page since its picture depends on the time) spins, pulses and cycles colours forever.
- **Venus guest, FIFO, blob scanout:** 244 frames in 4 s, 242 shown at 16.65 ms (sd 0.50), present to shown 33 ms, 0 errors. The Venus suite runs it.
  - S44's hang after the first show did not recur.
  - The render-and-present path alone allocates 4 B a frame (`--frames 120`).
  - htmlview's loop allocates 192 B a frame after its first second. These are its two input-port calls a frame, whose revocable proxies switch `App.Current`, an `AsyncLocal` (Tech-Debt S49). htmlview reports the figure after the first second, past first-use costs.
- **MAILBOX** (`htmlview --mailbox`) hangs after the first frame when htmlview draws continuously (Tech-Debt S48), while the triangle's mailbox check passes. Motion stays on FIFO until S48 is fixed: it runs at the display's rate, with two frames queued, which costs present-to-shown latency (33 ms) rather than frame rate. §2's "input shown without the FIFO's queued frames" waits on S48.
- **§3.5's choice:** blob scanout works for motion, so the copy path was not needed.

**U3.7 result (done, 2026-11-29).** Measurements, the baselines, and why damage-limited redraw waits.

- **htmlview reports:**
  - each frame's app-thread time, from bringing the page up to date to the present call's return;
  - for frames that show input, the time from the oldest such input's timestamp (when the input service took it) to that present.

  Both go into arrays made up front, so measuring allocates nothing. The states and motion steps of the Venus suite check that the figures are printed.
- **Venus guest under KVM** (host GPU not idle, so these are indications, not baselines to judge against):

  | Scene | App thread per frame | Input to presented | Present to shown |
  |---|---|---|---|
  | `08-states.html`: hover, press | median 0.85 ms, p90 1.9 ms | 7–15 ms | 3–4 ms |
  | `10-forms.html`: typing, clicks | median 0.26 ms, p90 1.6 ms | median 9.7 ms, max 18.4 ms | 9 ms (max 20) |
  | `motion.html`: continuous | 16.9 ms, mostly FIFO's wait in present | — | 33 ms (two frames queued) |

  An interaction is therefore on the screen 10–30 ms after the input service takes it.
- **Damage-limited redraw, partition splicing and cached layers are not done (Tech-Debt S50):** no measurement asks for them. A whole frame costs the app thread under 2 ms; motion holds 60 frames a second; a full repaint of the 2,852-element page is 0.5 ms (U3.0). S50 says what would bring them back: the GPU's time per frame on a heavy page, or on the native backend.

**U3 closed (2026-11-29).** Interactive HTML without script runs in the engine and on Venus:

- hover and active styles with minimal restyles;
- hit testing in paint order;
- focus, Tab order and activation;
- links between documents, with history;
- scrolling with the wheel, keys and overlay scrollbars;
- form controls, and text editing with a caret, selection and an in-process clipboard;
- CSS transitions and animations;
- 2D transforms.

Each part matches Chromium where Chromium can render the state (reference pages `08`–`11`, within U1's budgets) and is driven through QMP in the Venus suite.

- **Open:**
  - **S48:** MAILBOX hangs with continuous frames, so §2's "input shown without the FIFO's queued frames" holds when idle (3–9 ms present to shown) but not during motion (33 ms).
  - **S49:** an app's calls into the host allocate, 192 B a frame in htmlview's loop.
  - **S50:** damage-limited redraw.
  - **The hover-frame budget** proposed in U3.0 (paint-only change ≤ 2 ms, layout change ≤ 8 ms on the 2,852-element page) was adopted by the user on 2026-11-29. Both are met: paint-only 1.27 ms, layout 5.9 ms, and a click handler's paint-only change 1.56 ms (Components-Plan.md U4.5).
- **Simplifications to revisit when a page needs them:**
  - transitions restart rather than reverse-shorten;
  - nested transforms keep the outermost clip;
  - rounded clips hit as rectangles;
  - `vertical-align: top`, `bottom`, `sub` and `super` on atomic inlines stay on the baseline;
  - `select`, IME, and selection outside text controls are not in U3.

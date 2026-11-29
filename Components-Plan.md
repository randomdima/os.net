# Components plan: U4, .NET control logic

This plan details U4 of [UI-Plan.md](UI-Plan.md): an app written in C# builds and updates its UI as HTML elements and handles their events, with no script anywhere (UI-Plan §2).

It builds on U3's engine ([Interaction-Plan.md](Interaction-Plan.md)): the DOM, style, layout, paint, rendering, element state and default actions. U5's OS interface and its apps are the first real users.

Each section fixes a direction and its constraints. Details better decided with the code at hand are listed as open details.

## 1. Starting point

What exists as of U3's close (2026-11-29):

- **A document API the engine uses itself:**
  - creating and inserting elements and text (`Document.CreateText`, `InsertBefore`, `RemoveChild`);
  - attributes (`SetAttribute`, `RemoveAttribute`; ids and classes are reflected);
  - text data.

  Every mutation sets dirty state, and `DocumentView.Update` redoes only what is needed (U3.0). There is no `CreateElement` for code, and no convenience for classes or inline style.
- **Events reach no app code.** `Interaction` dispatches pointer, key, focus, click, input and change events to its own default actions (focusing, following links, toggling controls, editing). It reports them through one `Dispatched` callback. There are no listeners, no propagation path, and no way to cancel a default action (U3.2 left that to U4).
- **Hosting is htmlview's.** The loop that opens the screen and the input port, applies input, updates, renders, presents and blinks the caret lives in `apps/HtmlView/Program.cs` with its `Page`, `PagePointer` and `Session` classes. An app that wants a UI has to copy it.
- **Razor components** (`Microsoft.AspNetCore.Components`) ship with the SDK's shared framework. The guest disk carries the ASP.NET assemblies the web app needs (`build/disk-aspnet.list`), not yet Components.
- **Costs to keep in mind:**
  - an app's call into a host service allocates about 96 B (Tech-Debt S49);
  - interface calls and reflection are dearer on os.net than on stock .NET (UI-Plan §4.2);
  - the engine's frames allocate nothing.

## 2. Goal and success criteria

- **An app in C# alone** builds a document from code, or from a markup file plus code, updates it in response to events, and runs full screen through a host that the engine provides, not one copied from htmlview.
- **Events reach the app's handlers** with DOM semantics: a capture phase, the target, a bubble phase, `stopPropagation`, and `preventDefault` that cancels the engine's default action (a link not followed, a checkbox not toggled, a key not typed).
- **Two authoring styles, layered (UI-Plan §3.6):**
  - a direct C# API over the DOM;
  - Razor components rendered into the same DOM, if the measurements of §5's spike stage allow.
- **Sample apps** written both ways (a settings panel, a list with filtering and editing) behave alike, and run in the Venus guest driven through QMP.
- **Cost:**
  - updating from an event is a change in the U3.0 sense: restyle and paint, and layout only where needed;
  - a handler's update allocates in proportion to what it changes, and the frame after it allocates nothing;
  - a Razor re-render's cost (diff, edits, engine update) is measured and stated, as are its first-render costs in the guest.

**Not goals:** script; two-way bindings beyond what Razor's `@bind` gives; a component library beyond what the samples need; U5's multi-app document.

## 3. Options and recommendations

### 3.1 The event model

- **A. Listeners on elements, DOM-shaped:** `AddEventListener(type, handler, capture)`. Events dispatched along the composed path with capture and bubble phases. Event objects carry type, target, current target, coordinates, keys and modifiers, plus `PreventDefault` and `StopPropagation`. Default actions run after dispatch unless prevented, as HTML orders them.
- **B. Callbacks per element kind** (`OnClick` properties). Simpler, but it is not what Razor's event handling or U6's script bindings expect, and it would need A underneath anyway.
- **Recommendation: A.** Interaction's default actions move behind dispatch, which U3 already organised them for. Events are pooled objects or structs passed by reference, so dispatch allocates nothing when no handler allocates.

### 3.2 The direct C# API

- **A. The DOM API as it is, plus conveniences:** `CreateElement`, classes, inline style, text, attributes, events.
- **B. A builder on top** (element factories with children and handlers, as in fluent UI libraries). Concise for code-built UI, but a second vocabulary.
- **Recommendation: A, with a small builder only if the samples show the need.** A is the engine's surface in any case (UI-Engine-Plan §4.2), and it is what Razor's renderer applies its edits through.

### 3.3 Razor components

- **How it would work:** Razor compiles `.razor` files to C# at build time. A `Renderer` subclass (as BlazorWebView and bUnit do) receives render batches: frames and edits. It applies them to the DOM through §3.2's API, maps element references, and gives the renderer the engine's events through `DispatchEventAsync`. Its `Dispatcher` runs on the UI thread.
- **For:** official source with a component model, diffing, lifecycles, `@bind`, keys and error boundaries; struct frames from pooled arrays on its hot path (UI-Plan §3.6).
- **Against:**
  - a dependency on the ASP.NET shared framework in UI apps;
  - reflection when components are created and parameters set, a cost os.net pays more for;
  - Components' web-oriented parts (navigation, JS interop) need stubs or must stay out.
- **Recommendation:** spike it before committing to it (§5, U4.3). Measure first render and re-render in the guest, and what they allocate. Make it the second layer if the numbers fit the budgets of §4.6, and otherwise keep the direct API and record why. The decision is the user's, informed by the spike (§8).

## 4. Key design decisions and constraints

### 4.1 One UI thread, one loop

- **A UI host** (`OsNet.Ui.App` or similar, a library beside the renderer) owns the loop htmlview has: screen, input port, document view, renderer, caret, animations, presentation.
- **Apps hand it a document and handlers.** htmlview becomes its first user.
- **Everything that touches the document runs on the UI thread.** Other threads post work through the host's dispatcher, which Razor's `Dispatcher` wraps.

### 4.2 Dispatch and default actions

- **The path** is computed at dispatch: the target and its ancestors.
- **Listeners** run in registration order per phase. A listener added during dispatch does not run in it.
- **Default actions run after dispatch unless prevented:** focusing on press, following links, toggling controls, typing, scrolling. Preventing a press's default prevents its focusing, as browsers do.
- **Event types:** the U3 set (pointer down, up, move, click, key down and up, focus and blur, input, change, wheel), with DOM names, plus `pointerenter`/`pointerleave` and `pointerover`/`pointerout` from the hover chain. No `mouse*` aliases unless Razor's event names need them (open detail).

### 4.3 Updating

- **Handlers mutate the document; they never render.** The host's next frame runs `DocumentView.Update`, so several mutations in one handler cost one frame.
- **Mutations keep U3.0's classification:** a class or attribute change restyles what selectors say; text and structure relayout.

### 4.4 Razor's renderer, if adopted

- **Edits map one to one onto DOM calls:** insert, remove, set attribute, remove attribute, update text, move (`PermutationList`).
- **Element and component references** live in arrays indexed by the renderer's frame ids, not dictionaries keyed by objects.
- **Event handler ids** map to the renderer's dispatch; `@bind` uses the engine's `input` and `change` events and a control's value.
- **Components' web parts** (JS interop, navigation, `HeadOutlet`) are stubbed or left out; a sample that needs one says so.

### 4.5 Packaging

- **UI apps reference the engine's assemblies** from `/disk/shared`, as htmlview does.
- **Razor apps also reference `Microsoft.AspNetCore.Components`:** the disk list gains it, and its dependencies, if the spike passes.

### 4.6 Budgets (proposed with U4.1's measurements, set with the user)

- **A click handler that toggles a class** on the 2,852-element page: dispatch plus one U3.0 paint-only frame, so within U3.0's proposed hover budget.
- **A Razor re-render of a changed list item:** diff plus edits plus frame, within a 60 Hz frame on the guest.
- **First render of the samples:** reported, judged against UI-Engine-Plan §7's file-to-first-frame budget.

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| U4.0 | Events with listeners: dispatch path, phases, `preventDefault`/`stopPropagation`, default actions behind dispatch; enter/leave and over/out from the hover chain; `CreateElement`, class and style conveniences | unit tests on stock .NET: phases and order, cancellation of each default action, a handler mutating the document is shown in the next update; U3's tests unchanged |
| U4.1 | The UI host: htmlview's loop as a library, its dispatcher; htmlview on it; a first direct-API sample app (a settings panel) | the sample in the Venus suite: clicks and keys through QMP change the document, read back through VNC; frames allocate nothing once warm |
| U4.2 | The direct API in use: a second sample (a filterable, editable list); a builder only if the samples ask for it | the samples' behaviour on stock .NET and in the guest |
| U4.3 | Razor spike: a minimal renderer applying batches to the DOM and dispatching events; one sample component; measurements on stock .NET and in the guest (first render, re-render, allocation) | numbers recorded; the authoring decision taken with the user (§8) |
| U4.4 | (If adopted) the full renderer: components, keys, `@bind`, error boundaries; Components on the disk | the samples rewritten in Razor behave like the direct-API ones, on stock .NET and in the guest |
| U4.5 | Measurements and result: handler-to-presented latency, re-render costs, allocations; U4's result section | budgets met or revised with the user |

U4.3 can start once U4.0 is done, in parallel with U4.1 and U4.2.

## 6. Risks and failure modes

- **Razor on os.net:**
  - the first render may pay seconds of JIT and reflection (SixLabors.Fonts' first call took 1.8 s in the spike);
  - diffing allocates per render.

  Mitigation: the spike measures before anything depends on it, and the direct API stands alone.
- **Async handlers:** Razor's handlers are often `async`. Continuations must come back to the UI thread through the host's dispatcher, or they race the frame. Mitigation: the dispatcher is the only way in, and tests cover a continuation's mutation.
- **Default actions moving behind dispatch** could change U3's behaviour. Mitigation: U3's interaction, focus, form, editing and scroll tests stay green unchanged.
- **Proxy costs (S49):** an app that calls host services per frame allocates. Mitigation: the host keeps per-frame calls to a minimum, and S49 is the fix.
- **Scope creep:** a widget toolkit. Mitigation: §2's not-goals; the samples say what is needed.

## 7. Test intentions

- **On stock .NET:**
  - dispatch order across phases;
  - every default action cancelled by `preventDefault`;
  - enter/leave versus over/out;
  - handlers' mutations reaching the next update, with U3.0's classification;
  - a Razor renderer's edits against the DOM they should produce (as bUnit's markup comparisons do);
  - `@bind` round trips.
- **In the guest:** each sample driven through QMP (clicks, typing), with its state read back through VNC and its printed events; frames' allocation and the latency figures U3.7 added.
- **Measured:**
  - handler-to-presented latency;
  - Razor's first render and re-render, against the direct API doing the same;
  - allocation per interaction.

## 8. Open decisions

- **The authoring model (UI-Plan §8):** direct API only, or Razor layered on it, decided with the user from U4.3's numbers.
- **Event names and objects:** DOM names only, or Razor's names where they differ; struct or pooled class events.
- **The host's name and assembly**, and whether htmlview keeps its own session (history, links) or the host offers it to every app.
- **A builder for the direct API:** only if the samples need it.
- **How far `@bind` goes:** text, checkbox and radio values, or also numbers and dates.

## 9. Results

**U4.0 result (done, 2026-11-29).** Listeners and dispatch, with the engine's default actions behind them, and DOM conveniences for code.

- **Listeners:** `Element.AddEventListener(type, handler, capture)` and `RemoveEventListener`.
  - They are kept in arrays replaced on change, so a dispatch runs the listeners there when it began.
  - The document counts them, so dispatch costs nothing where there are none.
- **Dispatch (`Interaction`):** along the target's path, capturing from the root down, then at the target (capturing listeners first), then bubbling up, until one calls `StopPropagation`.
  - The event object (`UiEventArgs`) carries the type, target, current target, phase, point, button, key, text, modifiers and wheel deltas. There is one object per dispatch depth, reused, so a dispatch inside a listener (a focus caused by a click handler) has its own.
  - Focus, blur, `pointerenter` and `pointerleave` do not bubble.
  - Presses, releases, clicks, keys and the wheel are cancelable.
- **Default actions run only when no listener prevented them:**
  - **A press:** focusing, placing the caret, starting a selection.
  - **A click:** activation (links, checkboxes, radio buttons, labels).
  - **A key:** Tab's focus move, editing, Enter and Space activation, scrolling keys.
  - **The wheel:** scrolling.

  U3's tests pass unchanged.
- **Hover events:** `pointerout` on the old target, `pointerleave` up its chain from the inside out, `pointerover` on the new target, `pointerenter` down its chain from the outside in (Pointer Events §4.1.3).
- **Conveniences for code:**
  - attributes by name (`GetAttribute`, `SetAttribute`, `RemoveAttribute` with strings);
  - `HasClass`, `AddClass`, `RemoveClass` and `ToggleClass`;
  - `TextContent`, whose setter replaces the children with one text node.

  `Document.CreateElement` and `AppendChild` were already there.
- **Tests:** `EventTests` covers:
  - phase order, with the current target;
  - a listener added during dispatch not running in it;
  - `StopPropagation` while capturing;
  - each default action prevented: a link, a checkbox, a press's focusing, a typed key, the wheel, Tab;
  - a handler's class toggle shown by the next update as a repaint, and a text change as a layout;
  - the hover events' order;
  - focus not bubbling but captured.

**U4.1 result (done, 2026-11-29).** The UI host as a library, htmlview on it, and a first app in C#.

- **`OsNet.Ui.App`** (`ui/OsNet.Ui.App`, on the guest's disk with the engine's assemblies) holds:
  - htmlview's page (`UiPage`), loaded from a file or from markup an app gives as if it were a file, so linked sheets and images resolve beside it;
  - the input bridge (`UiInput`) and its cursor images;
  - the document session (`UiSession`), the frame timings and the stop token;
  - `UiHost`. `UiHost.Run(app, page, seconds)` makes the device, renderer and screen (a device lost once is made anew) and runs the loop: input, navigation, update, present on change or every frame while something moves, the caret's blink, and the timings at the end. `UiHost.Show` is the loop on a screen already made, which htmlview uses with its measurements after the first frame.
- **htmlview** keeps only its options, the off-screen path and its dumps.
- **`Document.GetElementById`** joins the conveniences.
- **`apps/Settings`** (`settings`) is a settings panel: markup for its structure, and C# for a theme checkbox (a class on the root), buttons that resize a preview, and Save, which reads the form and prints what it saved.
- **Venus suite:** `run settings 5` driven by the virtio keyboard alone:
  - Tab and Space switch the dark theme on;
  - Tabs and Space make the text larger;
  - Tab into the name selects it, and "Ann" is typed over it;
  - Tab and Enter save.

  The app prints `saved Ann, 18 px, dark, notifications on`, and VNC reads the dark background.
- **Fixed on the way:** Space's release activated nothing. The bridge knew Space by its text, which a release does not carry, so it now knows it by its usage. htmlview had the bug too; U3's guest steps clicked rather than pressed Space.

**U4.2 result (done, 2026-11-29).** A second app on the direct API, and what it found in the engine.

- **`apps/TaskList`** (`tasklist`; `tasks` is taken by the runtime's async test app in the ramdisk) is a task list whose items the code makes:
  - Enter in the new-task field, or Add, appends one;
  - the filter makes the list anew as it is typed (`input` events);
  - each item's × removes it.

  Every change prints what is shown.
- **Venus suite:** `run tasklist 5` by keyboard: "buy milk" added with Enter, "bu" typed into the filter (two shown), and the first shown task's × pressed with Enter. Both the settings and tasklist steps pass.
- **The engine fixes it needed:**
  - **A control's state exists from its first use** (`Element.Control`), not only from the first style pass. An app reading its filter field before the first frame got null.
  - **An element a handler removes loses the focus, hover and press** (HTML's focusing fix-up). Focus falls back to none, and Tab starts again from the start.
  - **Tab brings layout up to date first** (`DocumentView.EnsureLayout`: style and layout at the last frame's size, painting left to the next frame), so elements made since the last frame count as rendered. Keys arrive in batches between frames: the filter's new × buttons had no boxes yet, and Tab skipped them.
- **The direct API was enough for both samples:** `CreateElement`, `AppendChild`, `RemoveChild`, `TextContent`, the class helpers, `GetElementById` and listeners. No builder was needed (§8's open detail: not now).

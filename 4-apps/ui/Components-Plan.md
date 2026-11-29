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
- **Hosting is htmlview's.** The loop that opens the screen and the input port, applies input, updates, renders, presents and blinks the caret lives in `4-apps/ui/apps/HtmlView/Program.cs` with its `Page`, `PagePointer` and `Session` classes. An app that wants a UI has to copy it.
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

- **The authoring model (UI-Plan §8):** decided with the user from U4.3's numbers: Razor layered on the direct API (U4.3 result).
- **A first run after install without a code-cache unit** (81.5 ms for `razortasks`): building app units ahead of time, as the boot unit is built, is not planned yet.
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

- **`OsNet.Ui.App`** (`4-apps/ui/framework/OsNet.Ui.App`, on the guest's disk with the engine's assemblies) holds:
  - htmlview's page (`UiPage`), loaded from a file or from markup an app gives as if it were a file, so linked sheets and images resolve beside it;
  - the input bridge (`UiInput`) and its cursor images;
  - the document session (`UiSession`), the frame timings and the stop token;
  - `UiHost`. `UiHost.Run(app, page, seconds)` makes the device, renderer and screen (a device lost once is made anew) and runs the loop: input, navigation, update, present on change or every frame while something moves, the caret's blink, and the timings at the end. `UiHost.Show` is the loop on a screen already made, which htmlview uses with its measurements after the first frame.
- **htmlview** keeps only its options, the off-screen path and its dumps.
- **`Document.GetElementById`** joins the conveniences.
- **`4-apps/ui/apps/settings/Settings`** (`settings`) is a settings panel: markup for its structure, and C# for a theme checkbox (a class on the root), buttons that resize a preview, and Save, which reads the form and prints what it saved.
- **Venus suite:** `run settings 5` driven by the virtio keyboard alone:
  - Tab and Space switch the dark theme on;
  - Tabs and Space make the text larger;
  - Tab into the name selects it, and "Ann" is typed over it;
  - Tab and Enter save.

  The app prints `saved Ann, 18 px, dark, notifications on`, and VNC reads the dark background.
- **Fixed on the way:** Space's release activated nothing. The bridge knew Space by its text, which a release does not carry, so it now knows it by its usage. htmlview had the bug too; U3's guest steps clicked rather than pressed Space.

**U4.2 result (done, 2026-11-29).** A second app on the direct API, and what it found in the engine.

- **`4-apps/ui/apps/tasks/TaskList`** (`tasklist`; `tasks` is taken by the runtime's async test app in the ramdisk) is a task list whose items the code makes:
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

**U4.3 result (spike done, 2026-11-29; the authoring decision is the user's, §8).** Razor components rendered into the engine's DOM.

- **`OsNet.Ui.Components`** (`4-apps/ui/framework/OsNet.Ui.Components`, on the guest's disk with the engine's assemblies) holds:
  - `DomRenderer`, a `Renderer` subclass that applies each render batch to the DOM. It keeps a logical tree beside the DOM, because components and regions have no element of their own. It handles inserts, removals, attribute and text updates, markup, keyed permutations, and a field's `value`.
  - Event handler attributes as engine listeners: `onclick`, `oninput`, `onchange`, `onkeydown`, `onfocus`, `onblur`, with the matching `MouseEventArgs`, `ChangeEventArgs` (with the field info `@bind` needs) or `KeyboardEventArgs`.
  - `UiDispatcher`, which runs work inline on the UI thread and queues it from others. The host drains that queue before each frame (`UiPage.BeforeFrame`).
- **`4-apps/ui/apps/tasks/RazorTasks`** (`razortasks`) is `tasklist` as a Razor component: `@bind` with `oninput` on the new-task field, Enter by `@onkeydown`, a filter by `@oninput`, and `@foreach` with `@key`. Components comes from the ASP.NET shared framework already on the disk.
- **Venus suite:** `run razortasks 6`, with the same keys as `tasklist`. It prints the same lines, and both steps pass.
- **Measurements:**

  | | Stock .NET (host) | Guest (KVM) | `tasklist`, direct API, guest |
  |---|---|---|---|
  | First render (component into the DOM, cold: includes the Components JIT) | 19.5 ms, 87 KiB | 81.5 ms, 6,269 KiB | — |
  | First frame on the app thread | — | 7.9 ms | 21.4 ms (builds its DOM in that frame) |
  | Add an item (handler, re-render, diff, DOM edits) | 0.87 ms, 5,408 B | — | — |
  | A filter keystroke | 0.021 ms, 1,440 B | — | — |
  | Remove an item, the last event | — | 1.02 ms, 3,376 B | — |
  | The frame after it, on the app thread | — | 1.11 ms | 1.13 ms |
  | Input to presented, one sample | — | 45.6 ms | 20.0 ms |

- **Against §4.6:**
  - **A re-render of a changed list:** about 1 ms of handler, diff and edits, plus a 1.1 ms frame. That is well within a 60 Hz frame. Met.
  - **First render:** cold, it is 81.5 ms against UI-Engine-Plan §7's 50 ms, which is set after first-use costs. The cost is the JIT and first use of Components and the renderer. It allocates about 6 MiB, mostly at first use; the host allocated 87 KiB. Warm first render was not measured separately.
  - **Input to presented** of 45.6 ms is a single sample, so it shows when the display presented rather than the event's cost. The event's own cost is the 1.02 ms above.
- **Decision (user, 2026-11-29): Razor is layered on the direct API, once its cold first render is within budget.** The persistent code cache (OS-Plan P8) does that already. The first run writes the app's unit (`/disk/cache/apps/razortasks.jitcache`), and later launches are measured on that disk:

  | | First render | First frame on the app thread |
  |---|---|---|
  | No unit yet (the run above, and the first run after install) | 81.5 ms, 6,269 KiB | 7.9 ms |
  | The app's unit on the disk, first launch in the boot | 38.1 ms and 39.9 ms (two boots), about 5,000 KiB | 5.0–5.2 ms |
  | The second launch in the same boot | 2.5 ms, 338 KiB | 3.5 ms |

  With the unit, the first render is within UI-Engine-Plan §7's 50 ms. A profile of that launch spends it mostly in the type system and metadata (about 41% of busy samples), not in the JIT, and its allocations are mostly type loading's. The first run after install stays at 81.5 ms. Building the app's unit ahead of time (a training run like the boot unit's) would remove that, and is left open (§8).
- **Not in the spike:** error boundaries, `NavigationManager`, JS interop (not applicable), `@ref` to elements, and the other event types. Those belong to U4.4 if Razor is adopted.

**U4.4 result (done, 2026-11-29).** The renderer completed, and both samples in Razor.

- **`DomRenderer` now handles:**
  - **Markup frames.** Razor compiles static HTML to markup strings, and the spike showed `<h1>Tasks</h1>` as text. They are now parsed into nodes by the strict parser's new fragment mode (`MarkupParser.ParseFragment`: any number of elements and text, no doctype). Markup that does not parse is shown as text, with the parser's diagnostic printed.
  - **`value` and `checked` as the control's state,** as the browser renderer sets them as properties. They are set on first use, and removing them clears the state.
  - **`@on…:preventDefault` and `@on…:stopPropagation`,** applied to the engine's event while it is dispatched, with or without a handler.
  - **`@ref`:** `DomRenderer.ElementOf(ElementReference)` gives the element, and forgets it when the element is removed.
  - **More events:**
    - `onmousedown`/`up`/`move` and `onpointer…` map to the pointer events;
    - `onmouseover`/`out`/`enter`/`leave` and their `onpointer…` names map to the hover events;
    - `onkeyup` and `onwheel` are added (a wheel notch is three lines, `DOM_DELTA_LINE`);
    - DOM `key` names are given, with `" "` for Space;
    - modifiers are carried on mouse and wheel events.
  - **Async handlers are not waited for.** The UI thread goes on. `UiDispatcher`'s synchronization context is current while components run (`Enter`), so an await continues through its queue, on the UI thread, at the next pump. Previously the spike blocked on the handler's task.
  - **Error boundaries:** `ErrorBoundary` shows its error content, and the rest of the component lives on. The default services carry an `IErrorBoundaryLogger` that prints (`AddUiComponents`).
  - **Components by id in a list,** not a dictionary (§4.4). `@ref` ids are the renderer's strings, so they stay keyed.
- **`RazorHost.Run<T>(app, shell, seconds)`** runs a Razor app full screen: the shell page, the root component in it, the renderer pumped before each frame, and the first render's and last event's costs printed.
- **`4-apps/ui/apps/settings/RazorSettings`** (`razorsettings`) is `settings` as one component. The theme and the text size are component state, and the form is read through `@bind`, with `@bind:after` for the theme. The theme's class sits on a full-height wrapper, because a component owns only its container. `razortasks` now runs on `RazorHost`.
- **Venus suite:** `run razorsettings 6` uses `settings`'s keys (`drive_settings`). It prints the same lines, and VNC reads the same dark background. `razortasks`, `settings` and `tasklist` pass beside it.
- **The engine fixes it needed:**
  - **An input whose `type` changes becomes that control.** The control state was made on first use and kept, so the renderer, which sets attributes one by one, made a text field of a checkbox by reading its control before `type` was set. The control is now made again, and laid out again, on its next use.
  - **`FormControl.Checked` can be set from code,** without an event, as in HTML. Its radio group follows. The style engine hears of it through the document (`Document.StateChanged`), so `:checked + label` restyles as it does for a click. Interaction's toggling uses the same path.
- **Tests on stock .NET** (a Razor test project now, with test components):
  - static markup becomes elements;
  - a bound checkbox follows the user and the component;
  - `preventDefault` keeps a link from being followed;
  - `stopPropagation` keeps the outer handler from running;
  - `@ref` names its element;
  - an awaiting handler renders at its await and finishes at the pump;
  - an error boundary shows its content;
  - the Razor settings panel behaves by keyboard as the guest step drives it;
  - checking from code restyles sibling selectors and fires nothing;
  - a `type` change makes the new control.

  The suite has 341 tests; 340 pass and one is skipped.
- **Found in the guest (Tech-Debt S33, which predates this):** a trusted app's second run in one boot fails to set a component parameter whose type is the app's own (`Action<RazorBench>`): "Unable to set property 'Ready'". The reflection stack's type for the new run is the first run's. Razor sets parameters by reflection, so child components with parameters of app types meet it too. The samples pass parameters to none, and run once per boot in the suite.

**U4.5 result (done, 2026-11-29).** Measurements in the Venus guest under KVM, on the screen, warm unless stated.

- **A click handler's paint-only change on the 2,852-element page:**
  - **Measured by** `htmlview --changes N`'s new third case: a press and release over `section#toggle`, dispatched to a listener on it that toggles its background, mean of 100.
  - **Cost:** dispatch (hit test, hover and press states, the click, the handler) 0.040 ms; update (style, paint, instances) 1.44 ms; frame 0.079 ms. That is 1.56 ms on the app thread, within the 2 ms paint-only budget proposed in U3.0. Dispatch adds no allocation: the 136,640 B per click is the restyle's and repaint's, as for the same change made directly.
- **A Razor re-render of one changed row of 1,000** (`razortasks --bench 200`, medians of 200, two runs):

  | | Re-render, diff, edits | Update (a layout change: text) | Allocated per change |
  |---|---|---|---|
  | Razor | 0.19 ms | 1.80 ms | 2,883 KB |
  | Direct API (the text set) | — | 1.80 ms | 2,859 KB |

  With the frame, it is about 2.1 ms: within a 60 Hz frame. Razor's own share is the 0.19 ms and about 24 KB, which is a diff over all 1,000 rows. The rest is the engine's layout from scratch, which rebuilds the box tree for any text change (new Tech-Debt S51).
- **Input to presented** (the samples' guest steps, now with ten "y" typed and deleted in the filter, 120 ms apart, so each key has its own frame; 24 samples per app):

  | | Median | Max (the first keys) | Frame on the app thread (median, p90, 33 frames) |
  |---|---|---|---|
  | `tasklist` (direct API) | 3.2 ms | 23.1 ms | 0.64 ms, 0.86 ms |
  | `razortasks` (Razor) | 5.0 ms | 55.6 ms | 0.61 ms, 0.81 ms |

  Each filter key makes the list anew: 1 task shown, then 4. Razor's handler, re-render and edits cost 1–4 ms per event (4.3 ms, 8,152 B for the last). That is the 1.8 ms median difference.
- **First render:** see U4.3. The first run after install costs 81.5 ms. With the app's code-cache unit it costs 38–40 ms (within 50 ms). It costs 11 ms when another Razor app ran earlier in the boot, and 2.1–2.5 ms on a relaunch.
- **Against §2 and §4.6:**
  - the click handler's frame: met, within the hover budget (adopted by the user after U4 closed);
  - a Razor re-render within a 60 Hz frame: met;
  - first render: met with the code cache, not on the first run after install (§8);
  - "a handler's update allocates in proportion to what it changes": met for paint-only changes. Not met for layout changes, which allocate in proportion to the page (S51). Within budget, so recorded rather than fixed.

**U4 closed (2026-11-29).** Apps are written in C# against the DOM, directly or as Razor components layered on it, and they run full screen on `UiHost`. Their events have DOM semantics, and their changes are classified as U3.0's are.

Open:
- **Tech-Debt:**
  - S51: layout from scratch;
  - S33 and C34 (a Razor app's relaunch, and the GC's unload panic): fixed afterwards. Reflection unified named types without their type handle and served a rerun the previous run's types. Razor apps also stayed loaded until `RazorHost` disposed its renderer;
  - S48, S49, S50: as at U3's close.
- **First runs after install** pay the JIT of Components (81.5 ms); building app units ahead of time is not planned.
- **The hover-frame budget** was adopted by the user (paint-only ≤ 2 ms, layout ≤ 8 ms).


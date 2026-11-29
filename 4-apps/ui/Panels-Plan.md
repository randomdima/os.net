# os.net — App panels plan (System-UI-Plan U5.7, stages U5.8–U5.12)

Apps put UI of their own into the system UI's document: a panel that the desktop shows, routes events to, and removes when the app stops. Decided with the user on 2026-11-29 (System-UI-Plan §8): **panels through exports**, trusted apps first, planned here on their own.

## 1. Problem: what exists, and what is missing

- **One document, one owner.** The desktop (`4-apps/ui/apps/Desktop`) owns the system UI's document, its UI thread, the screen lease and the input. An app that wants to be seen either takes the whole screen (U5.3's hand-off) or shows nothing. There is no way to add, say, a media control, a download list or a build monitor to the desktop.
- **The DOM cannot simply be shared.** `OsNet.Ui*.dll` sits in `/apps` and loads into each app's own load context (Makefile `DISK_UI_DLLS`), so one app's `Element` is a different type from another's. Even if it were shared, an app holding the desktop's elements, or the desktop holding the app's delegates, would keep the app from unloading (P6) and would call into the app on the desktop's UI thread.
- **What crosses today.** `IServiceExports` (OS-Plan §3.11) exports and imports interfaces of shared assemblies as revocable proxies, cut when the exporting app stops (`Revocable<T>`). Isolated apps (P9) get copying proxies, which carry primitives, strings, lists and generator-known records (`Cross.cs`). ASP.NET Core's assemblies are shared (`/disk/shared/Microsoft.AspNetCore.App`), but a `RenderBatch` refers to component instances and delegates, so it cannot cross as it is.
- **What there is to build on:**
  - `DomRenderer` renders Razor into any `Document`;
  - `Interaction` dispatches events to elements;
  - form controls keep their state on the element (`FormControl`);
  - `Document` already reports state changes to an observer (`StateObserver`), but not tree or attribute changes.

## 2. Goal and success criteria

- **An app contributes a panel** by importing a contract the desktop exports and registering a source. The desktop shows the panel in a panel area, styled by the panel's own sheet, and the app updates it while it runs.
- **Interaction works as on any desktop element:** pointer, keys and focus, and typing into the panel's fields with caret and selection drawn by the desktop. The app's Razor handlers run on the app's own thread and see the values typed.
- **Ownership is clean:**
  - the desktop owns every element it shows;
  - the app owns its state and logic;
  - nothing of the app's types is referenced by the desktop, so a stopped panel app unloads as any app does (U5.0's unload checks, U5.6's flat memory after relaunches).
- **Failure is contained:**
  - a panel app that stops, crashes or hangs loses its panel and nothing else;
  - a desktop that stops or restarts loses the panels' views, and the apps carry on and can register again;
  - a fast or flooding panel cannot stall the desktop's frames.
- **Costs:**
  - a panel change reaches the screen within U3's budgets for the kind of change (paint-only ≤ 2 ms, layout ≤ 8 ms on the desktop's UI thread), plus the crossing;
  - the crossing adds less than 1 ms from the app's render to the desktop's queue for a typical change (tens of edits);
  - an idle panel costs nothing.
- **Isolated apps later:** the contract carries only data, so P9's copying proxies can carry it. Supporting isolated apps is a stage of its own, after trusted ones work.

## 3. Options considered

### 3.1 What crosses between the app and the desktop

- **A. Shared DOM.** Move `OsNet.Ui` into `/disk/shared` and hand the app a proxy to a subtree of the desktop's document.
  - For: no new format.
  - Against:
    - every DOM call becomes a cross-app call on the wrong thread;
    - object identity crosses, which the proxies forbid (private objects only through `Wrap`);
    - an app could hold the desktop's elements past its stop;
    - isolated apps could not take part at all.
- **B. Razor render batches as data.** Serialize Blazor's `RenderBatch`, as Blazor Server does over SignalR, and apply the batch in the desktop with a data-driven twin of `DomRenderer`. Events go back by handler id.
  - For: a proven model; the batch is already a minimal diff.
  - Against:
    - it ties the contract to Razor's frame model, which can change between releases (the RenderTree types carry an analyser warning, BL0006);
    - the writer Blazor Server uses is internal, so it would be rewritten;
    - panels not written in Razor would have to fake frames.
- **C. DOM edits as data (recommended).** The app renders its panel into a private, detached document of its own (its `DomRenderer`, unchanged). A mirror turns that document's changes into an edit stream of plain data: insert element or text, remove, set or remove an attribute, set text. The desktop applies the stream to the subtree it owns. Events go back as data (target node id, event kind, arguments, the control's value), and the mirror dispatches them on the private document's element, so Razor's handlers, `@bind` and default actions run as they do today.
  - For:
    - the contract is the DOM's, which the engine owns, so it outlives Razor changes;
    - any authoring model (Razor, the direct API of U4.1) works;
    - it is data only, so isolated apps fit later;
    - `DomRenderer` and `Interaction` are reused as they are.
  - Against:
    - a mutation feed is new engine work;
    - the app keeps a second, unpainted copy of its panel's DOM. That costs memory, not frames, and panels are small.

**Recommendation: C.** Its cost is a mutation feed and an applier, both small and testable on stock .NET. B is the fallback if the feed proves expensive.

### 3.2 Who finds whom

- **The desktop exports a panel host, and apps register with it (recommended).** An app imports the host by a well-known name and registers its source, wrapped (`IServiceExports.Wrap`) so the desktop holds only a revocable proxy. No running desktop means no host, and the app does without a panel.
- **Apps export panel sources, and the desktop discovers them.** This needs enumeration of, or notification about, exports, which `IServiceExports` lacks. It would be added to the host for this one use.

### 3.3 Styles

A panel brings a style sheet. It must not restyle the desktop, and the desktop's rules should reach into a panel only through what the desktop sets on the panel's frame: inherited properties such as colour and font, and CSS custom properties if the engine gains them.

- **Recommended:** the engine parses a panel's sheet scoped to the panel's container. Every selector matches only inside it, and `:root`/`html`/`body` selectors map to the container. This is the engine's own rule, not a text rewrite, so diagnostics keep the panel's source positions.
- **Alternative:** prefix the selectors in text before parsing. That is cheaper to build, but more fragile with lists, `:root` and complex selectors.

## 4. Key design decisions and constraints

- **The desktop owns the elements; the app owns the logic.** The desktop never calls app code on its UI thread. Every call into the app is a queued delivery that returns at once, and the app's work runs on its own dispatcher.
- **Edits are batched per app frame.** The app's renderer settles, and the mirror sends one batch. The desktop queues batches per panel and applies them at its next frame, all at once, so a burst coalesces as the terminal's output does (U5.4).
- **Node identity is the app's.** Each mirrored node has an id the app assigns, stable for the node's life. The desktop maps ids to its elements in a per-panel table that it drops with the panel.
- **Control state flows both ways:**
  - typing happens in the desktop's control (caret, selection, IME later), and input and change events carry the value back;
  - the app setting a value sends an edit;
  - when both change at once, the newer change wins, as in a browser with Blazor.
- **Focus and keys stay with the desktop's `Interaction`.** A panel's elements take part in the desktop's Tab order as their own elements would.
- **Bounded queues.** A panel that sends more than the desktop applies in a frame is coalesced. A panel whose queue stays over its bound is cut off, with its frame showing that it stopped answering. The desktop's frame time never depends on a panel.
- **Lifecycle comes by events, not polling:**
  - the app's stop revokes its proxies;
  - the desktop learns it from `IAppManager`'s change wait, or from the first revoked call, and removes the panel;
  - the desktop's own stop revokes the host, and apps learn it from their next call.
- **Resources:** panels start text-and-boxes only. Images, fonts and links that load are an open decision (§7). Links inside a panel do not navigate the desktop.
- **Trust:** trusted apps first (P9's default). Nothing in the contract may require a shared reference type beyond the abstractions' records.

## 5. Stages

| Stage | Content | Proof |
|---|---|---|
| U5.8 | Engine: a DOM mutation feed (tree, attributes, text, control state) and style sheets scoped to an element | UiTests on stock .NET: a document replayed from its feed equals the original after random edit sequences; a scoped sheet matches only inside its container, with `:root` mapped; costs per edit measured |
| U5.9 | Contracts and the two halves: the panel host and source contracts in `OsNet.Abstractions`; a mirror that runs a component headless and streams batches, and an applier that keeps a subtree, both in `OsNet.Ui.Components` | UiTests over in-process fakes: a Razor panel mirrored into a second document, events back, `@bind` values round-trip, the subtree removed on revoke |
| U5.10 | The desktop's panel area, and a sample panel app (for example a stopwatch or a build monitor) | Venus step: the sample registers, shows in the desktop (VNC), takes keys and clicks, updates on its own, and disappears when stopped from the desktop; the sample unloads |
| U5.11 | Failure and load: crash mid-batch, a hung panel, a flooding panel, desktop restart with apps registering again, several panels at once | HostTests or UiTests for each order of events; Venus step with a crashing and a flooding sample; the desktop's frame times unchanged |
| U5.12 | Measurements and result; then U5 closes | Panel change to presented latency, cost of the crossing per batch, allocation, memory after panel apps are relaunched; budgets met or revised with the user; this plan's results and System-UI-Plan's U5 closing note |

Isolated apps' panels, through copying proxies, are a stage to add when P9's isolated apps are used for UI (§7).

## 6. Risks and failure modes

- **The mutation feed costs every app,** panel or not. Mitigation: the feed is off unless a mirror subscribes, and has one branch on the hot path when off. Measured in U5.8 against U1's and U3's numbers.
- **Large panels resend much.** A list re-rendered by `@key`-less Razor turns into many edits. Mitigation: the edit stream is Razor's diff applied to the DOM, so it is no larger than what `DomRenderer` does today; batches are measured in U5.12.
- **Event round trips feel slow.** A click's handler runs on the app's thread, and its result comes back one batch later. Mitigation: default actions (checking a box, typing, focus) happen in the desktop at once. Only the handler's own changes wait for the round trip, which is measured as input to presented.
- **Stale ids.** Events for nodes the app has since removed are dropped by the mirror, not dispatched.
- **Style leaks.** Inherited properties and `!important` cross the scope as CSS says they do. The desktop sets the panel frame's font and colour on purpose, and tests pin what leaks.
- **Proxy allocation per call (S49).** It is paid once per batch and once per event, not per edit.
- **S51 (layout from scratch).** A panel change lays out the whole desktop page, as every other change does today. Panels make S51 more pressing. U5.12's numbers decide whether to do S51 before more panels.

## 7. Open decisions

- **Contract shapes** (names, the batch encoding, whether batches are records or a packed buffer): implementation, guided by what copying proxies can carry.
- **Where a panel shows:** a column, a dock or a grid in the desktop, and whether the user can move, collapse or close panels. To show the user in U5.10.
- **The size budget of a panel,** and what happens to content past it (it scrolls inside the panel frame, which is the likely default).
- **Images and fonts in panels:** none at first; later bytes in the batch, or paths under the app's base directory read by the desktop.
- **Discovery by export enumeration** (§3.2's alternative): only if registering proves awkward, for example for panels of apps started before the desktop.
- **Isolated apps' panels:** when, and whether the copying proxies need a packed batch type to stay cheap.
- **A panel's own focus scope and shortcuts** (keys the panel claims while focused): after U5.10's usage shows the need.

## 8. Test intentions

- **On stock .NET (UiTests):**
  - the feed replays to an equal document under random edits;
  - scoped sheets match only within their container;
  - a mirrored Razor panel equals its private document after every event;
  - `@bind` values typed in the desktop reach the app;
  - events for removed nodes are dropped;
  - revocation removes the subtree, and the desktop's other elements, focus and Tab order are untouched;
  - a flooding source is coalesced and then cut off.
- **In the guest (Venus suite):**
  - the sample's panel shown and read through VNC;
  - keys and clicks reaching it;
  - its own updates;
  - stopping it from the desktop removes the panel, and the app unloads;
  - a crashing panel app leaves the desktop running;
  - the desktop restarted, and the sample registered again.
- **Measured:**
  - mutation feed cost when off and on;
  - batch size and crossing time;
  - input to presented through a panel handler;
  - desktop frame times with panels idle and busy;
  - memory after relaunching panel apps.

# os.net — App panels plan (System-UI-Plan U5.7, stages U5.8–U5.12)

Apps put UI of their own into the system UI's document: a panel that the desktop shows, routes events to, and removes when the app stops. Decided with the user on 2026-11-29 (System-UI-Plan §8): **panels through exports**, trusted apps first, planned here on their own.

The engine and framework halves (a document mirrored as data, and scoped style sheets: stages U5.8 and U5.9's mirror and applier) moved with the engine to Blazor Native's `docs/Mirror-Plan.md` on 2026-11-29. This plan keeps os.net's side: the contracts, the desktop's panel area, failure and load, and the measurements.

**Superseded in part (2026-12-04):** the desktop's half, U5.10–U5.12, is replaced by [Desktop-Plan.md](Desktop-Plan.md). A panel became a tab's view, shown full size: each app is a stock Blazor app on the desktop's site, shown in an `iframe` through Blazor Native's nested documents and mirror (its Mirror-Plan N1–N6, which did U5.8–U5.9's work), not a source registered through exports. U5 closes after Desktop-Plan's last stage. This plan stays as the record of the decision and its reasons.

## 1. Problem: what exists, and what is missing

- **One document, one owner.** The desktop (`4-apps/ui/apps/Desktop`) owns the system UI's document, its UI thread, the screen lease and the input. An app that wants to be seen either takes the whole screen (U5.3's hand-off) or shows nothing. There is no way to add, say, a media control, a download list or a build monitor to the desktop.
- **The DOM cannot simply be shared.** `BlazorNative*.dll` sit in `/disk/apps` and load into each app's own load context (`DiskUi`: `4-apps/layer.targets`, and `OsNetImage` of the os.net platform's project), so one app's `Element` is a different type from another's. Even if it were shared, an app holding the desktop's elements, or the desktop holding the app's delegates, would keep the app from unloading (P6) and would call into the app on the desktop's UI thread.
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

Options and reasons in Blazor Native's `docs/Mirror-Plan.md` §3.1. **Recommendation: DOM edits as data.** The app renders its panel into a private document, a mirror streams that document's changes as plain data, the desktop applies them to a subtree it owns, and events go back as data. Razor's render batches as data are the fallback; a shared DOM was rejected.

### 3.2 Who finds whom

- **The desktop exports a panel host, and apps register with it (recommended).** An app imports the host by a well-known name and registers its source, wrapped (`IServiceExports.Wrap`) so the desktop holds only a revocable proxy. No running desktop means no host, and the app does without a panel.
- **Apps export panel sources, and the desktop discovers them.** This needs enumeration of, or notification about, exports, which `IServiceExports` lacks. It would be added to the host for this one use.

### 3.3 Styles

A panel's sheet is scoped to its container by the engine (Blazor Native's `docs/Mirror-Plan.md` §3.2). The desktop's rules reach into a panel only through what it sets on the panel's frame: inherited properties and custom properties.

## 4. Key design decisions and constraints

- **The desktop owns the elements; the app owns the logic.** The desktop never calls app code on its UI thread. Every call into the app is a queued delivery that returns at once, and the app's work runs on its own dispatcher.
- **Edits are batched per app frame.** The app's renderer settles, and the mirror sends one batch. The desktop queues batches per panel and applies them at its next frame, all at once, so a burst coalesces as the terminal's output does (U5.4).
- **Node identity, control state, focus** are the mirror's and the applier's (Blazor Native's `docs/Mirror-Plan.md` §4).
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
| U5.8 | In Blazor Native (Blazor Native's `docs/Mirror-Plan.md`): a DOM mutation feed and style sheets scoped to an element; then a package version pinned here | Blazor Native's tests on stock .NET |
| U5.9 | The panel host and source contracts in `OsNet.Abstractions`, carrying the mirror's batches and events as plain data; the mirror and the applier themselves in Blazor Native's `BlazorNative.Components` (Blazor Native's `docs/Mirror-Plan.md`) | Blazor Native's tests for the two halves; here, tests over in-process fakes: a panel registered through the contracts, events back, the subtree removed on revoke |
| ~~U5.10~~ | Superseded by Desktop-Plan.md (DT1–DT4: the tabbed desktop, views in tabs). Was: the desktop's panel area, and a sample panel app (for example a stopwatch or a build monitor) | — |
| ~~U5.11~~ | Superseded by Desktop-Plan.md (DT8: failure and load). Was: crash mid-batch, a hung panel, a flooding panel, desktop restart with apps registering again, several panels at once | — |
| ~~U5.12~~ | Superseded by Desktop-Plan.md (DT8: measurements; U5 closes after DT9). Was: measurements and result; then U5 closes | — |

Isolated apps' panels, through copying proxies, are a stage to add when P9's isolated apps are used for UI (§7).

## 6. Risks and failure modes

- **The mirror's own risks** (the feed's cost, large resends, event round trips, stale ids, style leaks) are in Blazor Native's `docs/Mirror-Plan.md` §6.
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

- **On stock .NET:** the feed, scoped sheets and the mirror's round trips in Blazor Native (Blazor Native's `docs/Mirror-Plan.md` §8). Here (HostTests, DesktopTests):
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
  - batch size and crossing time;
  - input to presented through a panel handler;
  - desktop frame times with panels idle and busy;
  - memory after relaunching panel apps.

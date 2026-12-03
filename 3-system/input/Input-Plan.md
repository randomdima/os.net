# Input plan: U2, mouse and keyboard in the OS

This plan details U2 of [UI-Plan.md](../../4-apps/ui/UI-Plan.md). Keyboards and mice in QEMU deliver key events and pointer events to the app holding the screen, and the console keeps working.

- **Key events** carry modifiers, extended keys and a keyboard layout.
- **Pointer events** carry motion, buttons and the wheel.

U3, interactive HTML, is the first consumer. The event model is shaped for it and for U6's browser, while U2's feature set is its own.

Each section fixes a direction and its constraints. Details better decided with the code at hand are listed as open details.

## 1. Starting point

Verified in the tree, 2026-11-29.

- **One keyboard, in the nucleus.**
  - **The driver:** `1-boot/devices/legacy/Ps2Keyboard.cs` decodes set 1, US layout only. It tracks Shift, Ctrl and Caps.
  - **What it drops:** releases and every E0-extended key (the arrows, Home, End, Delete, right Ctrl and Alt, the keypad's Enter). It does not recognise Pause (E1).
  - **What it hands on:** characters only, into `ConsoleInput`'s ring of 256.
  - **Its gaps,** from Keyboard-Input-Path.md:
    - fake shifts;
    - no Caps Lock LED;
    - Caps toggling on typematic repeat;
    - no self-test;
    - the config byte written while the port is live.
- **The host reads lines, not keys.**
  - `OsNetHost_ConsoleRead` feeds `Terminal.ReadLine`'s line editor, which the host shell and apps' stdin (`ConsoleDescriptor`) both use.
  - `Console.ReadKey` has no key mode: `IsATty` is 0 (Tech-Debt S27).
- **No other input device.**
  - QEMU gets no virtio-input or USB device (`common/tools/qemu`, `common/tests/system`); only q35's i8042 is present.
  - Tests inject keys with HMP `sendkey` only.
- **Virtio drivers have a pattern.**
  - The parts: `VirtioPciTransport`, `Virtqueue`, a receive thread on an MSI-X `InterruptLine`, and an `IPciDriver` registered as a keyed singleton.
  - `VirtioNet`'s receive side is the model for an input driver.
  - There is no virtio-input code (device id 0x1052).
- **Screen ownership.**
  - `IScreen.TryAcquire` gives one `IScreenLease`, and disposing it shows the console again.
  - Vulkan swapchains lease through `ScreenService` directly.
  - virtio-gpu has a 64×64 hardware cursor (`UpdateCursor`, `MoveCursor`).
- **A conflict between plans.**
  - UI-Plan §3.5 and §4.7 move the PS/2 keyboard into the host.
  - Interrupt-Path-Plan.md (optional; no stage starts without a request) keeps it in the nucleus for the boot log and the recovery shell. It makes a host PS/2 driver depend on its S3, a mask-and-unmask INTx/ISA line capability, with the nucleus driver kept as a fallback.

## 2. Goal and success criteria

- **QEMU's devices deliver events to the screen's holder,** tested with injected input:
  - a virtio keyboard, mouse and tablet;
  - the PS/2 keyboard.
- **Key events** carry:
  - the physical key (a layout-independent code);
  - the logical key after the layout;
  - the text it produces, if any;
  - the modifiers, press or release, and repeat.

  Every key of a 105-key keyboard is covered, extended keys and Pause included.
- **Pointer events** carry position, buttons and the wheel. Absolute devices (the tablet) and relative ones (the mouse) both give positions in screen pixels. The pointer is drawn with virtio-gpu's cursor.
- **The console's line editor runs over the same events** when no app holds the screen, and gains the editing keys it lacks: arrows, Home, End and Delete.
- **The recovery shell keeps working** with the host down, as it does today.
- **Keyboard layouts are data:** US and one more layout with dead keys, to prove the model.
- **Costs:**
  - An event reaches the holder within a millisecond of its interrupt, measured under KVM.
  - Delivery allocates nothing once warm.

## 3. Options and recommendations

### 3.1 The PS/2 keyboard

- **(a) Host driver over Interrupt-Path-Plan S3.** The nucleus driver stays as the boot and recovery fallback and hands the device over as the framebuffer is handed over.
  - For: UI-Plan's direction; driver logic in JIT host code.
  - Against: it starts an optional plan's stage, and it needs a new hardware capability (INTx/ISA lines, ports 0x60–0x64).
- **(b) The nucleus stays the driver but reports raw key events.**
  - What changes: the set-1 decoder becomes a scancode-to-event step (presses, releases, E0, E1), and the events go into a ring the host reads. The host owns layouts, modifiers and repeat policy.
  - For: no new capability, the recovery path unchanged, and the gaps fixed in one small place.
  - Against: a little driver logic stays in the nucleus.
- **Recommendation: (b) for U2.** Option (a) stays Interrupt-Path-Plan's S3, done only on request. The event format is the same either way, so (a) can replace (b) later without touching consumers.

### 3.2 Pointer devices

- **virtio-tablet** (absolute) and **virtio-mouse** (relative) first. The tablet tracks QEMU's window without grabbing the host pointer.
- **PS/2 mouse:** deferred by default (UI-Plan §8's open decision), since virtio covers QEMU. It is an open decision here too.
- **USB HID through xHCI** came with the first real machine (Hardware-Plan.md H2): keyboards, mice and tablets behind hubs, through `3-system/common/OsNet.Drivers/Usb`, into the same sink. They are read in report protocol through their report descriptors (§9, "USB report protocol"), and boot keyboards and mice fall back to the boot protocol.

### 3.3 Where events go

- **A host input service** merges all devices and routes each event:
  - to the screen's lease holder when there is one;
  - to the console otherwise.

  Routing follows the lease: when the holder disposes it or stops, the console gets input back.
- **Apps receive events through a port.**
  - In-process apps get it as a DI facade, as `IScreen` is given, tied to the lease, so only the holder receives.
  - Delivery suits the engine's UI thread: a queue the app drains, with an awaitable signal, and no callbacks into app code from driver threads.
- **Physical codes follow the USB HID usage table,** which virtio-input's Linux codes and PS/2 scancodes both map to. The logical key and the text come from the layout service.

## 4. Key design decisions and constraints

- **Events are small value types** in a ring, and delivery allocates nothing once warm. Text is one code point per event; a sequence, such as a dead key with its base, is consecutive events.
- **Layouts are generated data,** not code: tables from physical code and modifier state to logical key and text, including dead keys. One file per layout.
  - The source format is an open detail. XKB's or Windows' layouts are possible sources if their licences allow (OS-Plan §5.4); otherwise the tables are written by hand for the two layouts.
- **Repeat is the host's.** Devices' own typematic repeat is filtered: PS/2 sends repeated makes, and virtio-input sends value 2. The host repeats at configured rates, so every device repeats alike, and Caps Lock never toggles on repeat.
- **Modifiers and lock state** live in the input service, per seat (one seat in U2). LEDs are driven from them: a virtio-input status queue, or the PS/2 LED command through the nucleus.
- **The cursor** is the display's hardware cursor: virtio-gpu's, or DCN's on the 780M (GPU-Device-Plan.md §10, "R12's follow-up"). The image and hotspot are set by the holder (default: an arrow), and the position follows the pointer. A display without a cursor leaves drawing to the engine (U3). **Images are in device pixels** for a ratio they name (`PointerCursor.Scale`, 2026-12-03): the holder draws its shapes for the ratio it renders at, as Wayland's buffer scale and Windows' per-monitor cursors do, since it can draw a shape crisply at its own ratio while a system enlarging 1× art can only blur it; the host draws its arrow, and resamples an image drawn for another ratio (`PointerCursor.ScaledTo`, an area mean, within 64 × 64), for the system's display scale (`IDisplaySettings.Ratio`).
- **The console's editor** keeps its behaviour and gains keys. `Console.ReadKey`'s key mode (Tech-Debt S27) comes with it: an app that asks for keys gets them, not lines.
- **QEMU and tests:** the devices are attached in `common/tools/qemu` (`QemuMachine`), which the system test shares (`common/tests/system`). Injection moves from `sendkey` to QMP `input-send-event`, which can send keys by HID code, absolute and relative motion, buttons and the wheel. A test app records what it receives.

## 5. Stages

Each stage is a commit with its own tests, and results go into §9 as UI-Engine-Plan does.

| Stage | Content | Proof |
|---|---|---|
| I0 | QEMU devices (virtio keyboard, mouse, tablet) attached; QMP injection helpers in the system test (`common/tests/system`) | devices enumerate (`devices`), keys and pointer injected without effect yet |
| I1 | The event model and the input port in `3-system/common/OsNet.Abstractions`; the host input service with lease-following routing | unit tests on routing and the ring; an app that holds the screen receives synthetic events |
| I2 | virtio-input driver: config queries (name, supported event bits, absolute ranges), the event queue, the status queue for LEDs | injected keys, motion, buttons and wheel arrive at a recording app with the right codes and screen positions |
| I3 | PS/2 through the nucleus as raw events (option b); its known gaps fixed; the console's editor over the port with the editing keys; `Console.ReadKey` key mode | every key of the 105-key set injected by `sendkey` arrives as press and release with the right physical code; the shell edits with arrows; the recovery shell unchanged |
| I4 | Layouts: US and one with dead keys; host repeat; modifiers and LEDs | text produced per layout matches tables checked against a reference; repeat timing; Caps behaviour |
| I5 | The cursor: virtio-gpu cursor image and position following the pointer; `htmlview` showing the pointer and reporting clicks, which U3 builds on | the scanout shows the cursor where the injected pointer is (VNC readback) |

The PS/2 mouse is not a stage unless the open decision adds it.

## 6. Risks and failure modes

- **QEMU device differences.** virtio-tablet's absolute range (0–32767) must map to the current mode, which changes on resize. A mode change while the pointer moves must not misplace it.
- **The PS/2 event ring is shared between nucleus and host.**
  - It must not lose releases when full: drop oldest presses first, or report an overflow that resets the host's key state, so no key sticks down.
  - The recovery shell's char path must keep working.
- **Routing races:** a key pressed while one app holds the screen and released after it drops the lease. The service sends releases for held keys when the holder changes.
- **The cursor plane under Venus and blob scanout.** The hardware cursor is a 2D virtio-gpu command beside a Venus swapchain; it is tested on both present paths (S44, the blob path's hang, closed on 2026-11-30).
- **Event latency** depends on the host's interrupt path (a 21 µs wake round trip). Measured, not assumed.

## 7. Test intentions

- **Unit tests** (host tests):
  - the scancode-to-event decoder over recorded byte streams (E0, E1, fake shifts, Pause, repeat);
  - layout tables;
  - routing when leases change;
  - the ring's overflow policy.
- **System tests in the guest,** with QMP injection: a recording app prints events, and the test compares them with what was sent, for each device.
- **Console:** the shell's line editing with arrows and Delete. The recovery shell's existing steps stay green.
- **Pointer:** cursor position on the scanout through VNC.
- **Cost:** the time from injection to receipt (timestamps), and zero allocation per event once warm.

## 8. Open decisions

- **PS/2 keyboard driver placement:** (b), nucleus raw events, as recommended, or (a), Interrupt-Path-Plan S3. (a) needs the user's explicit request, since that plan is optional.
- **PS/2 mouse:** in U2 or deferred (default deferred).
- **The second layout:** which one (German is the default proposal, for its dead keys and AltGr), and the layout source format.
- **Repeat rates:** where they are configured (a host setting, per user later).
- **Seats:** one in U2. Several keyboards merge into one modifier state.

## 9. Results

**I0 result (done, 2026-11-29).** Every QEMU the tools start has a virtio keyboard, mouse and tablet beside the PS/2 keyboard. They enumerate as `1af4:1052` with classes 09.00.00, 09.02.00 and 09.80.00.

- **Injection:** the system test (`common/tests/system`) talks QMP (`-qmp`) and injects key, relative, absolute, button and wheel events with `input-send-event`. The step `echo input` sends one of each.
- **QMP's `device` argument names a display console, not an input device.** Without a display, QEMU aborts on it (`qemu-fixed-text-console.device` not found). So injection gives no device, and QEMU routes each event kind to its most recently activated handler.
  - That handler is a virtio-input device once the guest enables it, else the PS/2 keyboard.
  - The PS/2 `keys:` step still reaches PS/2 today. Once I2's driver enables the virtio keyboard, keys go there; I3 decides how PS/2 is tested then.

**I1 result (done, 2026-11-29).** The input port and its host service work end to end, with synthetic events.

- **The port** (`3-system/common/OsNet.Abstractions/IInput.cs`):
  - `InputEvent` is a small record struct: kind, timestamp, HID usage, `NamedKey`, text code point, modifiers, repeat, position, button and wheel deltas.
  - `IInput.Open()` gives an `IInputQueue` to read without blocking (`TryRead`) or to wait on (`Wait`). A full queue drops its oldest event and counts it.
- **The service** (`3-system/host/OsNet.Host/input/InputService.cs`):
  - Events go to the newest open queue while the screen is lent (`ScreenService.IsLent`); otherwise they are counted as unrouted, which becomes the console's in I3.
  - A key's release goes only where its press went. A queue that stops receiving gets releases for the keys still down, and their physical releases later go nowhere.
  - Each app gets an `IInput` facade whose queues close with the app.
- **Routing simplification:** U2 routes to the newest queue while the screen is lent, not to the lease's own holder. One app shows UI at a time, and a Vulkan swapchain's lease belongs to the front end. U5 ties them exactly.
- **Shell:** `input` shows the counters; `input send key USAGE [CHAR]` and `input send click X Y` post events to the port directly. Since GPU-Device-Plan.md R12 the virtual HID (`input key|type|move|click|…`, `POST /input`, `osnet-remote key|type|move|click|wheel|input`) delivers through `IInputSink` as a driver does, modifiers, layout and pointer state included (Engineering-Notes.md, "Input").
- **Tests:**
  - **In the guest:** in the GPU suite, `3-system/input/tests/apps/InputEcho` takes the screen, and a key and a click posted from the shell arrive as their five events.
  - **Host tests** (`InputServiceTests`) cover routing, releases on a focus change, and overflow. They caught a stray release reaching the new queue, now fixed.

**I2 result (done, 2026-11-29).** virtio-input works: keyboard, mouse and tablet deliver to the screen's holder.

- **The driver** (`3-system/common/OsNet.Drivers/Virtio/VirtioInput.cs`):
  - At start it reads the device's name, its event types and its absolute ranges from the configuration space. It keeps 64 eight-byte buffers in the event queue, drained by a thread on the queue's MSI-X line.
  - Device key repeat (value 2) is dropped.
  - A report's motion is delivered at EV_SYN, or earlier when a key or button in the same report follows it.
  - The status queue exists, kept for LEDs (I4).
- **Key codes:** Linux key codes become USB HID usages (`3-system/common/OsNet.Drivers/Input/KeyUsages.cs`, shared with I3's PS/2), and keys that produce no text get their names there.
- **The sink:** drivers deliver to `IInputSink`, which `InputService` implements.
  - It keeps the modifier state.
  - It turns the tablet's fractions and the mouse's moves into screen pixels, clamped to `ScreenService.Mode`.
  - It reads the position a move starts from under its lock, since devices report on threads of their own. A relative move read outside the lock had raced the tablet's.
- **Startup:** `InputDevices` starts every device at boot and logs it, for example `keyboard: QEMU Virtio Keyboard`.
- **Ordering:** events of two different devices have no order between them. The test waits for one device's event to arrive before injecting the next device's.
- **Tests:** in the GPU suite, one `inputecho` run gets I1's posted key and click, then from QMP:
  - the tablet at the screen's middle, then the mouse by (5, −3);
  - a click and the wheel;
  - `a`, then Shift+`a`, with modifiers.

  All 16 events arrive as sent.
- **Text:** keys arrive without text until I4's layouts.

**I3 part 1 result (done, 2026-11-29).** The PS/2 keyboard goes through the input service (option b), and keys no app takes reach the console, from any keyboard.

- **The nucleus** (`Ps2Keyboard.cs`, `Console/KeyEvents.cs`):
  - Set 1 becomes HID usages, presses and releases, with the E0 keys and Pause (E1, a press and a release). Fake shifts are left out.
  - The keyboard's own repeat is dropped by a down-state bit per usage, so Caps Lock no longer toggles on repeat.
  - The events go into a ring that the host claims (`OsNetHost_KeyEventsClaim`, `OsNetHost_KeyEventsRead`).
  - An overflow reads as "release every key".
  - While nothing claims the ring (boot, the recovery shell, after `ReturnConsole`), the keyboard types into the console as before.
- **The host:**
  - `Ps2KeyboardService` posts the claimed events to `InputService`.
  - Keys no queue takes type into the console through `OsNetHost_ConsoleType`: text from the US layout (I4 makes layouts data), control characters, and ANSI sequences for the arrows, Home, End and Delete. Pointer events with nowhere to go are dropped.
  - Key events now carry their text, and Caps Lock is a locking modifier.
- **The line editor** (`Terminal.ReadLine`) moves the cursor with the arrows, Home and End, and deletes with Delete, from the same sequences serial terminals send.
- **Which keyboard each suite tests:** QEMU gives keys to the keyboard the guest enabled last, which is the virtio one once its driver runs.
  - The default system suite therefore runs without a virtio keyboard and tests PS/2. The existing `keys:` step passes, and so do two new ones with the arrows, End and Delete.
  - The GPU suites keep the virtio keyboard; key-down events there now carry their text.
  - Full system suite: pass. GPU suite: pass, the recovery shell included.
- **Host tests** (`ConsoleTypingTests`) cover text, Shift, Caps Lock, editing keys, control characters, and release-all after an overflow.
- **Deferred, not part 2:** `Console.ReadKey` key mode stays with Tech-Debt S27. It needs terminal emulation inside .NET's Unix console layer, and U3 does not need it: UI apps read the input port.

**I4 result (done, 2026-11-29).** Layouts are data, dead keys compose, the host repeats keys, and the lock keys show on virtio keyboards' LEDs.

- **Layouts** are text files (`3-system/common/OsNet.Drivers/Input/*.kbd`): per HID usage, what it types plain, with Shift, AltGr, and Shift+AltGr, with `dead:X` for a dead key. US and German ship.
  - They sit in the images' `/system` beside the console font; elsewhere (the host tests) they are read from next to the drivers assembly. They are files, not embedded resources, because `GetManifestResourceStream` gives null in the guest.
  - Without any layout file the service types nothing rather than failing.
  - The layout comes from configuration (`input.layout=de` on the kernel command line) and changes at run time with `input layout NAME`.
- **Dead keys** compose through `compose.kbd` (´ then e gives é; ^ then e gives ê). A space after a dead key types the accent itself, and a key that does not compose with it types alone. A dead key arrives as `NamedKey.Dead`.
- **Caps Lock** shifts letters only, umlauts included; Num Lock is tracked as a locking modifier too.
- **Repeat** is the host's, the same for every keyboard: 500 ms, then every 33 ms, as `KeyDown` with `Repeat` set. Modifiers, lock keys and dead keys do not repeat. The devices' own repeat is dropped (virtio value 2; PS/2 by its down-state bits since I3).
- **LEDs:** a lock change sends EV_LED and a sync on the virtio keyboard's status queue. Only devices that report EV_LED get them: QEMU aborts on LED events to the mouse or tablet, whose buttons also set EV_KEY. PS/2 LEDs are not done (a keyboard command from the nucleus).
- **The shell's `input`** shows the layout, the locks, and per device its events and LED reports.
- **Tests:**
  - Host tests (`LayoutAndRepeatTests`) cover the German layout, AltGr, dead keys, Caps Lock on umlauts, and repeat timing.
  - The GPU suite types `echo yz` and Shift+2 through the virtio keyboard with the German layout, and gets `zy"`. It turns Caps Lock on (one LED report) and off (a second).

**I5 result (done, 2026-11-29).** The cursor follows the pointer, and `htmlview` reports clicks with the element under them.

- **The port:** `IInputQueue.SetCursor(PointerCursor)` sets the pointer's image while that queue is where events go. A `PointerCursor` is at most 64×64, 0xAARRGGBB with straight alpha, and has a hot spot; `PointerCursor.Hidden` hides the pointer, and null gives the system's arrow. `InputService.Cursor` is the holder's image while the screen is lent and the arrow otherwise. The service raises `PointerMoved` and `CursorChanged`.
- **The host** (`PointerCursorService`): virtio-gpu's cursor shows the image at the pointer, from the first pointer event on.
  - A thread of its own sends the commands. It coalesces moves, and when the cursor queue is full it waits and retries, so the last position is never the one lost.
  - It keeps up to 8 images on the device and destroys the oldest.
  - The screen's lending is not watched: a lease taken or returned without a queue change shows on the next move.
- **htmlview** opens an input queue while it is on the screen and prints each click with the element under it, named as a selector (`div.row.fixed`). `LayoutEngine.ElementAt` hit-tests in document order: the deepest border box holding the point, later siblings first, relative offsets included. z-index, the paint order of positioned elements and clipping are U3's. On stock .NET there is no port, and only non-inlined methods name its types.
- **The test, changed from §5:** QEMU's VNC server never sends the cursor's position (`vnc_mouse_set` is empty), screendump leaves the cursor out, and this QEMU's trace backend is dtrace only. VNC readback of the position is therefore not possible.
  - Instead, the VNC client asks for the alpha-cursor pseudo-encoding and checks the image QEMU got: 64×64, hot spot at the tip, opaque outline and inside, transparent around.
  - The position is the host's word: `input` shows `cursor: arrow at X,Y` with the commands sent.
  - GPU suite: after the tablet and mouse moves, the cursor is at 645,197; full suite pass.
  - Venus suite: a tablet click at 100,30 on `01-boxes.html` gives `htmlview: click Left at 100,30 on div.row.fixed`, and the cursor is there.
- **Unit tests:** `CursorTests` (the holder's image, moves in screen pixels, image limits) and `HitTestTests` (the deepest box, padding, a relatively positioned box).

**U2 closed.** Keyboards (PS/2 and virtio), the virtio mouse and tablet, the input port with routing to the screen's holder, layouts as data, the console over the port, and the cursor.

- **Deferred:**
  - The PS/2 mouse (§8's default).
  - PS/2 LEDs (Tech-Debt S46; done 2026-11-30: the Set LEDs exchange runs from the keyboard's interrupt, and the shell's `input` counts the reports it acknowledged).
  - `Console.ReadKey` key mode (S27).
- **Next:** U3 builds on `ElementAt`, the queue's events and `SetCursor`.

**USB report protocol (2026-12-02, Tech-Debt S89).** USB keyboards, mice, tablets and combined receivers are read through their report descriptors: wheels and horizontal wheels, consumer keys, more buttons, and devices without a boot interface now work, and keyboards' LEDs follow the lock keys. Asked for by GPU-Device-Plan R12, which needs the device's mouse and keyboard.

- **The parser** (`3-system/common/OsNet.Drivers/Usb/HidReportDescriptor.cs`, HID 1.11 §6.2.2):
  - short items, long items skipped (§6.2.2.3); the global state with Push and Pop (§6.2.2.7); local usages, usage ranges, 32-bit extended usages, and only the first usage of a delimiter set, as Linux takes them (§6.2.2.8); collections, so each field knows its top-level application.
  - A short usage takes the usage page current at its main item, not at the usage: devices put the page after the usage, and Linux reads them so too.
  - The logical minimum is signed; the maximum is unsigned when the minimum is not negative (§6.2.2.7, read as Linux does, so 255 written in one byte is not −1).
  - With any Report ID item, every report starts with its ID byte, and offsets count per report ID and kind.
  - Linux's limits bound a malformed or hostile descriptor (report size 256 bits, count 12288, reports of 16 KiB, 4096 fields); a refused one says at which byte and why.
- **The reader** (`HidReportDevice.cs`), per report ID:
  - keyboard usages as modifier bits, key arrays or bitmap ("n-key rollover") keyboards; ErrorRollOver leaves the state as it was;
  - consumer keys that have a keyboard-page twin (Mute, Volume Up and Down, Menu, Help, the AC edit keys, Search, Stop), as keyboard usages;
  - inside a mouse or pointer application: X and Y, relative (a mouse) or absolute (a tablet, as fractions of the screen, sent only when they change), the wheel, AC Pan as the horizontal wheel, buttons 1–5.
  - Each report ID keeps its own keys and buttons, so a receiver's consumer report does not release what its keyboard report holds. Events go out in the boot reader's order: motion, wheel, modifiers, releases, presses, buttons. Joysticks, digitizers, system control and vendor pages are left out.
- **The driver:**
  - Every HID interface's report descriptor is read (GET_DESCRIPTOR to the interface, its length from the HID descriptor, §7.1.1) and kept.
  - An interface with keyboard, mouse or consumer usages is read in report protocol. No SET_PROTOCOL is sent: a device comes out of reset in report protocol (§7.2.6), every device is attached right after its port's reset, and Linux's usbhid sends none either.
  - A boot interface whose descriptor gives nothing usable uses the boot protocol as before, and so does every boot interface with `Usb.HidProtocol=boot` on the command line, the way back if a receiver misreads.
  - The lock keys go to every keyboard as SET_REPORT of its LED output report (§7.2.2, with its report ID), also when it attaches. The input service only marks them; the enumeration thread sends them, since it alone makes control transfers.
  - Interrupt transfers stay one packet each, now up to 1024 bytes (a high-speed endpoint's largest).
- **Diagnostics:** a device with nothing os.net drives is listed in the log at attach and in `input` with `no driver`, its device class, and each interface: class, subclass and protocol with the class's name, endpoints, and for HID the report descriptor's length and what came of it. `input usb` lists every device's interfaces and HID report descriptors in hex.
- **Tests:**
  - Unit tests (`3-system/input/tests/unit/HidReportTests.cs`): HID 1.11's own keyboard and mouse descriptors (Appendix E.6, E.10); descriptors written item by item in the layouts of a Logitech Unifying receiver's mouse interface (by report ID: 16 buttons with 12-bit motion, wheel and AC Pan; consumer keys; system control; a vendor report) and of a generic 2.4 GHz combo receiver (16-bit motion, consumer keys, system control, and a bitmap keyboard with LEDs, all by report ID); a tablet; and descriptors built in the test for the late usage page, extended usages, the repeated last usage, Push and Pop, a long item, delimiters and eight malformed descriptors. None is copied from a licensed source.
  - The device-like machine (`dotnet build -t:KernelDevice`) adds QEMU's `usb-tablet` behind the hub; it has no boot interface, so only the report protocol drives it. `input`, typed on the USB keyboard, must list the keyboard, mouse and tablet as `(report protocol)` and the keyboard's LED report, and, after an absolute move through QMP, the tablet's reports. It passes, as do `dotnet build -t:Unit` and `-t:Check`.
- **Left:** reports longer than one packet and output reports through an interrupt OUT endpoint (S89). Logitech receivers' HID++ interfaces have no role (a vendor page). Never run on the device with a keyboard or mouse (S88; Hardware-Plan.md §9, "H2, report protocol", has the check).

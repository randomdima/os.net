# Remote diagnostics plan: driving a running os.net over the network

How the development machine, and an agent working on it, controls a running os.net through its admin service. It covers four needs: running and checking new code on the device, swapping in a new nucleus without the USB stick, an admin page with a shell and the logs, and live logs and errors.

- Hardware-Plan.md needs this for H5, the admin page, and H6, the development loop. This plan replaces H6's "network boot of a fresh image" with an in-place reload of the nucleus (§3.3).
- It runs in QEMU as well. Every stage is proven in a tier on the device-like machine first, then on the device ("Verified on target", OS-Plan.md §7).
- Stage IDs are **A0–A6** (§5).

## 1. Problem and starting point

### 1.1 Why

On the device (Hardware-Plan.md §1.1), every step today goes like this:

1. Rewrite the USB stick.
2. Walk to the machine and pick a Limine entry.
3. Read the screen and photograph it.

There is no serial port, so the screen is the only output, and an agent on the development machine sees nothing. Ethernet works since H3 (Hardware-Plan.md §9), so the network can carry all of this.

### 1.2 What exists (verified in source, 2026-12-01)

| Piece | What it gives | Where |
|---|---|---|
| **Shell sessions over any stream** | `IShell.RunSessionAsync(reader, writer)` runs a session on a host thread. Apps it starts print to that writer. The commands are line-oriented (`status`, `cpu`, `gc`, `profile`, `jitcache`, `devices`, `input`, `net`, `ping`, `ps`, `run`, `start`, `stop`, `ls`, `cat`, `reboot`, `poweroff`, …). There is no file upload and no per-command exit status. | `3-system/common/OsNet.Abstractions/IShell.cs`, `3-system/host/OsNet.Host/shell/ShellSessions.cs`, `ShellSession.cs` |
| **One log stream** | The host's loggers write into the nucleus log (`NucleusLogger`, `info:`/`warn:`/`fail:`/`crit:` prefixes), so one stream holds both layers. The nucleus keeps the last 64 KiB as a history that a reader walks with a position cursor (`Log.ReadHistory`). Without serial, the terminal shows it from there. | `3-system/host/OsNet.Host/core/NucleusLogger.cs`, `1-boot/common/diagnostics/Log.cs` |
| **Network** | TCP in the host's managed stack. Sockets work for apps (`4-apps/web/Httpd` uses `TcpListener` on port 8080). The image's BCL includes `System.Net.WebSockets`, and Kestrel (`4-apps/web/Web`, port 8080) is a disk app. | `3-system/io/network/OsNet.Network`, `2-runtime/layer.targets` |
| **Power** | `IPowerControl` stops the host, then reboots or powers off. | `3-system/host/OsNet.Host/core/PowerControl.cs` |
| **The boot contract** | The nucleus takes exactly ten Limine requests: bootloader info, HHDM, memory map, executable address, command line, TSC frequency, framebuffer, RSDP, modules and MP. It uses no UEFI runtime services. APs wait in Limine's MP parking loop until `GotoAddress` is written. | `1-boot/machine/boot/Limine.cs` (`BootRequests`), `1-boot/machine/x64/Smp.cs` |
| **How test runs end** | The kernel suites run before the host starts, then power off, reboot (`test.end=reboot`) or halt on failure. Nothing remote can read the verdict. | `2-runtime/common/image/KernelMain.cs` (`EndTestRun`) |
| **How tiers judge** | The QEMU runner and the system test read serial, or screendumps on the device-like machine, which has no serial. | `common/tools/qemu`, `common/tests/system` |

ASP.NET Core runs on os.net as a disk app (`4-apps/web/Web`: Kestrel, minimal APIs, stopped by the app manager through `App.Current.Stopping`). Hardware-Plan.md H4 brings it to the device: the stick carries the data disk as a RAM disk, served as `disk0`.

## 2. Goals and success criteria

The user's use cases (2026-12-01):

| | Use case | Done when |
|---|---|---|
| U1 | An agent on the development machine tests and verifies new system code on the device | A command-line client builds nothing itself. It deploys a built image, waits for the boot, runs the kernel suites, and returns their verdict and log with an exit code. No one touches the device. |
| U2 | Swap in a new core (nucleus, runtime, JIT, host) after changing it | A changed nucleus runs on the device within seconds of the build, without the stick and without a firmware reset. Changes above the nucleus (an app, a library) need no reboot at all. |
| U3 | A simple HTML admin page with a shell and the logs | A browser on the development machine opens the device's address. It shows the live log, a shell that runs the console's commands, and the machine's state (devices, CPUs, memory, GC, threads, apps). |
| U4 | Live logs and errors | The log streams as it is written, from boot onwards. Warnings, failures, unhandled exceptions and panics are picked out. The previous boot's tail, including a panic, is still readable after a reload. |
| U5 | No authentication for now | Anyone who can reach the port can use it. Trusted LAN only (§6). |

Turnaround target: from a finished build to the new nucleus's shell answering, measured on the device, well under the 17 s that a firmware reset plus Limine takes today (Hardware-Plan.md §9, H3).

## 3. Options considered

### 3.1 The admin service: an ASP.NET Core system app

**The user's decision (2026-12-01): ASP.NET Core, with no server of our own and no fallback.**

- One HTTP stack in the system instead of two.
- WebSockets, Server-Sent Events, static files and JSON come with it.
- It is official dotnet/runtime source (OS-Plan.md §3.13), and H4 proves it on the device.

The admin service is an app (`4-apps/web/Admin`, or a name chosen at A1). It is started at boot through `Apps:Start` and marked as an os.net system app (OS-Plan.md §3.14), so it may use the host's services:
- `IShell` for the shell, as the Desktop does;
- power control, for reboot and reload;
- the nucleus log's history, through an export it gains in A1.

What this costs, and why it is accepted:
- **It needs `/disk`.** That is the RAM disk on the device (H4), the virtio disk in QEMU, and the NVMe later. An image that cannot mount `/disk` has no admin page. A reset brings back the stick's known-good image and its admin page (§3.6), so this costs a reset, never the device.
- **It starts after the app manager.** A host that breaks before apps start leaves only the screen. A service inside the host would be blind to most of those failures too.
- **Its first start JIT-compiles ASP.NET's closure.** H4 measures how long that takes. The persistent code cache on `/disk` shortens every later start, and a reload keeps it (§3.5).

Rejected:
- A server inside the host, on `HttpListener` or on sockets of its own: a second HTTP stack to keep.
- Kestrel inside the host: ASP.NET's closure in the boot image and on the boot path.

### 3.2 The protocol

- **Plain HTTP for everything an agent calls.** Every action is a `curl` command. Machine state comes back as JSON, logs as text, and a long output streams as it is produced.
- **Live logs use Server-Sent Events.** They are read by a browser's `EventSource` and by `curl -N`. A cursor (the log history's position) lets a client resume without gaps or duplicates.
- **The shell for agents: one request per command line,** answered with that command's output, streamed.
- **The shell in the page: a WebSocket** carrying one session's input and output, which ASP.NET provides at no cost.

### 3.3 Swapping in a new core

| Option | For | Against |
|---|---|---|
| **(a) Firmware network boot**: PXE or UEFI HTTP boot, then Limine over TFTP | Recovers a hung machine when combined with power control; resets every device | Depends on firmware settings that are not yet recorded (Hardware-Plan.md H0); needs DHCP options or a proxyDHCP server on the user's LAN; a full POST each time (about 12 s); QEMU and the device would take different paths |
| **(b) In-place reload ("kexec"). Recommended.** The admin service receives the new image (the nucleus, its modules and a command line). The nucleus stops the host and quiets every device, then starts the new nucleus exactly as Limine would. | Needs no firmware or LAN setup; skips POST; the same code path in QEMU and on the device, so a tier proves it; the previous log can be passed on | Devices are not reset by firmware, so the new nucleus's drivers meet whatever the old one left (§6); a loader to write in the nucleus; cannot recover a machine that is already hung |
| **(c) Swap above the nucleus.** Upload an app or a library into a writable file system and run it. The app manager already unloads apps (`ee.unload_reclaims`). | No reboot at all for app and library work | Covers neither the host nor the runtime |

Recommendation:
- (b) for the nucleus, runtime, JIT and host.
- (c) for apps.
- (a) only later, and only if the firmware offers it. The way back from a failed reload is a reset into the stick (§3.6), not a network boot.

The reload's contract is small and already written down: the ten Limine requests in §1.2. Reproducing them means:

1. Load the new nucleus's ELF.
2. Build its page tables (the HHDM and the executable's mapping).
3. Write each response where the new image's requests point.
4. Hand over the modules and the command line.
5. Pass on the memory map, framebuffer, RSDP and TSC frequency the old nucleus was given.
6. Leave the APs in a parking loop that honours `GotoAddress`, as Limine's does.

### 3.4 Logs and errors

- **The history grows.** 64 KiB does not hold one kernel-suites run. The history becomes large enough for a whole boot plus a test run, measured in MiB: 4 MiB since A2 (§9). A client that falls behind is told how much it missed.
- **Errors come from the stream itself.** The level prefixes the host already writes, plus the nucleus's own markers (`os.net: PANIC`, a failed `[test]`), are recognised in one place. The page and the client use that to filter and count. Unhandled exceptions in apps and services must reach the log with their stack traces; check where they do not.
- **The previous boot survives a reload.** The old nucleus passes the tail of its history, and a panic record if there is one, to the new nucleus as a module. The new nucleus serves it as the previous boot. Whether RAM also survives a firmware warm reset on this device is something to measure, not assume (A6).

### 3.5 After a reload: how the admin service comes back

The new nucleus boots the ordinary way: host, network, then `Apps:Start`, which starts the admin app from `/disk`. Nothing about the admin service is special to a reload. Four things make it come back fast and at a place the client can find:

- **The RAM disk stays where it is.** A reload sends the nucleus and its ramdisk only. The data disk the old nucleus serves as `disk0`, the stick's RAM disk on the device, is handed to the new nucleus in place as a module. ASP.NET, the apps and the persistent code cache survive, and a reload moves about 60 MB instead of 190. A reload can also bring a new data disk when the disk apps themselves changed.
- **The address stays the same.** The old nucleus puts its DHCP lease on the new command line as a hint. The new nucleus asks for that address (DHCP's INIT-REBOOT) instead of discovering from scratch, so it comes back at the same IP, and sooner.
- **Every boot has an ID.** The status endpoint reports it along with whether the boot is on trial (§3.6). The client waits for a new ID at the old address, then confirms the boot.
- **The code cache follows the nucleus.** A changed nucleus has a different fingerprint, so its boot image's cache is refused (Tech-Debt E37) and compiled again. The persistent cache on `/disk` keeps what still matches.

### 3.6 Recovering from a failed reload

Nothing is ever written to the stick or the NVMe: a reloaded nucleus lives only in RAM. Any reset, whatever causes it, brings back the stick's known-good image with its own admin service. Recovery is therefore about making a reset happen, and then learning what went wrong. In layers, cheapest first:

1. **Refused before the jump.** The old nucleus checks the image before stopping anything: a checksum over what arrived, the ELF's form, and every module the boot entry names. A bad image is refused and the old nucleus keeps running.
2. **A trial boot.** A reloaded nucleus starts on trial, with a deadline on its command line. Unless the client confirms it in time, it resets itself, which brings back the stick. This covers "boots, but the network or the admin service is broken", the case no watchdog sees. The default deadline is open (§8); about a minute fits today's boot.
3. **A panic resets.** On a trial boot, or any boot whose command line runs the watchdog, a panic shows on the screen for a few seconds, is recorded for the next boot (§3.4), then resets instead of halting; since A9 from the nucleus's first moments, not only once the watchdog has started (§9, "A9").
4. **A hang resets.**
   - A software watchdog catches most hangs: one CPU's timer checks that the others, and the host, still make progress.
   - The FCH's hardware watchdog catches all of them, including one with every CPU stuck with interrupts off or a stalled memory fabric. A6 built its driver (§9, "A6 on the device"): it runs exactly while the software one runs, and only the software one's passing checks feed it, so it fires only when the software one cannot. On the device it counts and fires but its expiry does not reset the machine, so for now it backs up nothing there (§9, "A9 on the new stick").
   - Either one is armed before the jump and fed only by a healthy boot. The software one cannot outlive the old nucleus: the new nucleus arms it from its command line (a trial turns it on) as soon as its timers run. The FCH watchdog covers the boot before that: the old nucleus gives it 60 s across the jump when the new boot will run a watchdog.
   - Since A7 every boot of the device runs both, and every reset the nucleus starts arms the FCH watchdog first, so a reset way that hangs still ends in a reset (§9, "A7"). A reset stops the FCH watchdog on this machine, so since A9 a guarded boot arms it before its application processors start, not only at `watchdog: on` (§9, "A9").
   - Above the nucleus (A7): the host restarts the admin service when it ends or stops answering, resets the network interface when nothing proves the machine reachable, and resets the machine when that lasts five minutes. A boot that runs but cannot be reached is as lost as a hung one when no one is at the device.
5. **A dead machine.** When none of the above fires, a person at the power button. There is no power control (the user, 2026-12-02: no switchable outlet), so every path into this layer costs a person's visit. A7–A9 exist to make it the rare case: every boot of the device guarded, every reset path backed by the hardware watchdog, and a boot that loses the network resetting itself.

After a reset, the stick's image boots with the stick's own Limine default and comes back up. It looks for the failed boot's panic record and log tail in memory that a warm reset may leave alone. Whether this device's firmware does is measured, not assumed (A6). When it does, the client reads them as the previous boot. A6 built this as the **boot record** (§9): every boot keeps its log's tail in a fixed physical window from early boot on and seals it with a cause and a checksum when it fails or ends, so even a reset nothing in the machine saw leaves the tail, unchecked.

### 3.7 The admin page

- **One static HTML file with a little JavaScript, served by the admin app. Recommended.** It has no framework and no build step. It shows the live log with an errors filter, an interactive shell over a WebSocket, and panels filled from the shell's commands and the status endpoint.
- **On Blazor Native.** OS-Plan.md D65 says every UI is built on Blazor Native, but that engine renders on os.net's screen, and this page is read in a browser on another machine. Whether D65 covers a page served to a remote browser is the user's decision (§8). The recommendation assumes it does not.

### 3.8 The client for the development machine

A C# tool under `common/tools`, a project because it spans files, and the only thing the agent and the tiers call. It covers:
- state;
- the log (`--follow`, `--since`, errors only);
- running a shell command;
- copying a file to the device;
- running an app;
- reloading an image, waiting for the new boot ID and confirming the trial;
- one command that does a whole remote test run and exits with its verdict.

A `dotnet build` tier for the device (Hardware-Plan.md H6) is built on it. The system test's shell steps can use its shell transport instead of serial.

## 4. Key design decisions and constraints

- **Thin over what exists.** Every remote action is a shell command or a host service already, or becomes one: the local keyboard and the network can do the same things. Any new command (upload, reload, the previous boot's log) is added to the shell, and the HTTP side only carries it.
- **The admin service is an app on `/disk`** (§3.1). It needs the app manager and `/disk` up, and nothing beyond what the host already offers apps plus the log export. A failure below that shows on the screen, and recovery is a reset into the stick (§3.6).
- **The stick stays known-good.** Reloads live only in RAM, and nothing in this plan writes the stick or the NVMe. A bad nucleus costs a reset, never the device.
- **One port, not 8080.** The web apps already use 8080. The admin service listens on 8081 (§8, resolved in A1).
- **No authentication (the user's decision, 2026-12-01).** The page says so in its header. The device belongs on a trusted LAN and is never forwarded from outside. Authentication is a later decision of its own, and nothing here should make adding it hard.
- **Machine identifiers stay out of the repository.** The page and the client show the MAC, serials and the LAN address freely. Docs, tests and commits never hold them (Hardware-Plan.md §4).
- **The reload rebuilds the Limine handover and nothing more.** The new nucleus cannot tell it was not started by Limine: it keeps the same requests, the same responses and the same memory types. Memory the old nucleus used is free in the new map, except the new image, its modules, the handover's page tables and structures, and what firmware reserved.
- **Devices are quieted before a reload:**
  - bus mastering is turned off on every PCI function;
  - MSI and MSI-X are masked, and so are the I/O APICs' and LAPICs' sources;
  - the APs go to the parking loop.
  Every driver must reset its controller at start rather than trust its state. Most already must, since firmware leaves controllers in unknown states; each is checked (§6).
- **Remote test runs end in the host.** A suites run started remotely continues to the host after the verdict (`test.end=host`), passed or failed, so the client can read it. The suites run on a boot the client starts by a reload, never from a host that is already up (§8, decided in A5).
- **The same path in QEMU and on the device.** The device-like machine (Hardware-Plan.md H1) reaches the admin service through a forwarded port. Every stage's gate runs there first.

## 5. Stages

| | Stage | Shows | Gate |
|---|---|---|---|
| A0 | This plan | The approach, its options and the open decisions | The user's review |
| A1 | The admin service | The ASP.NET admin app: state as JSON, the log history with a cursor, the live log, and one shell command per request, all from `curl` | Hardware-Plan.md H4; a tier on the device-like machine through a forwarded port; then the device (H5, first half) |
| A2 | The admin page | The live log with an errors filter, an interactive shell over a WebSocket, and the state panels; a larger log history | The page loads and works in a browser against the device-like machine, then the device (H5, second half) |
| A3 | The client and app swap | The development machine's tool: state, log, exec, copy a file, run an app. An app built here runs on the device with no reboot | The tool drives the device-like machine in a tier; on the device, an agent runs an app it just built |
| A4 | Reload in QEMU | The nucleus reloads a new image received over the network, on trial. The RAM disk, the address and the previous boot's log carry over, and an unconfirmed or bad image falls back to the known-good boot | A tier: several reloads in a row, each new boot marked on its command line, suites passing after each, with network traffic during the reload; a bad image refused; an unconfirmed trial reset |
| A5 | Reload on the device and remote test runs | The agent's whole loop: build, reload, suites, verdict. This is Hardware-Plan.md H6's opt-in device tier | The device: a changed nucleus is reloaded and its suites pass with no one at the machine; turnaround measured (§2) |
| A6 | Surviving failures | Panics and hangs reset into the stick; the failed boot's log read after a warm reset; power control | Each item has a measured answer on the device, or a recorded decision not to |
| A7 | Recovery by default | Every boot of the device guarded: the watchdogs on, the reset itself backed by the FCH watchdog, the admin service and the network supervised, and a boot that stays unreachable resetting itself | QEMU shows each layer firing; on the device, the low-risk steps (the watchdogs armed and fed on a trial, the admin app restarted, the reachability check passing) |
| A8 | The golden stick | The stick holds a recovery image that rarely changes; built as §8's choice 2: `status` names the running image and its build, and the client puts the current image back (`osnet-remote ensure`) by a reload on trial, its data disk with it, counting attempts on the development machine and refusing an image that failed. The user writes the stick once more, never again for an update | QEMU: a good current image is taken, a failing one is given up after its attempts, the golden image always answers; on the device from the old stick, then after the user's one write (§9, "A8") |
| A9 | The lost reboot | Why `exec reboot` from a reloaded boot never came back (§9, "A6 on the device: step 1"), found with A7's backstops in place; then A6's remaining measurements, `hang=all` last | Each answered on the device, or narrowed with the evidence; GPU-Device-Plan R6's prerequisite met or not |

**A1: the admin service.**

- The ASP.NET Core system app from §3.1, started at boot through `Apps:Start` on the images that carry `/disk`, the device's among them. It logs where it listens, on the screen as well.
- The host gains what the app needs and does not have yet: an export over the nucleus log's history with its cursor, and a boot ID.
- Endpoints for:
  - state (the boot ID, CPUs, memory, GC, uptime, devices, the network, apps);
  - the log history from a cursor, and the live log as SSE;
  - running one shell command, with its output streamed.
- Its first start and a warm start are measured on the device: the time to listening, and memory.
- The tier boots the device-like machine and calls each endpoint from the runner. It checks that a line logged after subscribing arrives on the live log, and that `status` run remotely answers like the console's.

**A2: the admin page.**

- The page from §3.7: the live log, an errors view, the shell and the state panels.
- The log history grows (§3.4). Errors are recognised in one place, shared with the client.
- Unhandled exceptions in apps and services reach the log with their stacks; find and close any gap.

**A3: the client and app swap.**

- The tool from §3.8, minus reload.
- Upload into a writable file system: `/disk`, a RAM disk on the device since H4, or a RAM file system if that is cleaner. Then `run` or `start` the uploaded app.
- The agent's workflow is written into Engineering-Notes.md: which command does what, and how to read a result.

**A4: reload in QEMU.**

- The nucleus side:
  - receive and check the image (§3.6, layer 1);
  - stop the host;
  - quiet the devices;
  - build the handover;
  - park the APs;
  - jump.
- The image is what Limine would load for the same entry. Its form on the wire is an open decision (§8).
- What carries over (§3.5):
  - the RAM disk, in place, unless the image brings its own;
  - the DHCP lease, as a hint on the command line;
  - the previous boot's log and panic record, as a module.
- The trial boot (§3.6, layer 2): a deadline on the command line, a confirm endpoint, and a reset when the deadline passes. A panic on trial resets too (layer 3). The client waits for the new boot ID and confirms.
- Unit tests build the handover (page tables, responses, memory map) from synthetic inputs, as the ACPI tests do with synthetic tables.

**A5: reload on the device and remote test runs.**

- Run A4's tier against the device with real drivers: xHCI, RTL8125 and the RAM disk.
- Remote suites end in the host, and the client returns the verdict.
- An opt-in `dotnet build` tier drives it all: Hardware-Plan.md H6. Its unattended loop is the gate.

**A6: surviving failures.** §3.6's layers 4 and 5, plus reading the failed boot after a reset.

- The software watchdog, armed before a reload's jump and fed by a healthy boot.
- The FCH hardware watchdog: is it usable on this firmware? Built if it is; recorded if not.
- Does RAM survive a warm reset on this device? If it does, the stick's image finds the failed boot's panic record and log tail, and serves them as the previous boot.
- Power control for a dead machine: a decision, with the firmware's "power on after AC loss" setting recorded. Decided (the user, 2026-12-02): none; recovery is software's (A7–A9).

**A7: recovery by default.** Two sessions on 2026-12-02 left the device dead until a person came (§9): a reloaded boot that stopped answering (S103) and an `exec reboot` that never returned. Neither ran a watchdog. The layers, each with its reason recorded:

- **The watchdogs on every device boot,** the stick's included, not only on trials: the software one and the FCH one beside it. Whether a hang should stay on the screen for a person (§8's earlier choice) is moot without a person nearby.
- **The reset backed by the FCH watchdog.** `Machine.Reboot` arms it with a timeout before trying the reset ways, instead of stopping it, so a reset way that hangs (an SMI handler that never returns, a write that does nothing) still ends in a hardware reset. The timeout and the risk it brings (a reset that leaves the FCH watchdog running into a boot that never feeds it, the old stick's) are weighed in the stage and recorded.
- **Supervision above the nucleus.** The admin app restarted when it exits or stops answering its own health check; the network driver reset when the link or the receive path stalls; and, when the boot stays unreachable for a set time (no DHCP lease, no packet from the gateway, no admin request served), a reset into the stick. Each threshold is chosen against the slow cases measured in A1–A5 and recorded.
- **Every action logged into the boot record first,** so the next boot can say why it was reset, where RAM survives.

**A8: the golden stick.** Today every stick image is a person's work, and the stick was found two versions behind master (§9). The stick becomes a recovery image that changes rarely: on its own boot it reloads, on trial, the current image the client last put on `/disk`; a count of attempts kept on `/disk` stops it from trying an image that failed (an expired trial, a watchdog reset, a panic) more than a set number of times, after which it stays on itself and answers. The client gains a command to install a current image. The stick is never written remotely. Open in the stage: what counts an attempt as failed when RAM does not survive a reset (the count is written before the reload and cleared by the confirm), and how the client learns that the golden image gave up. Before both: on the device `/disk` is RAM and keeps nothing across a reset (§8), so **A8 is built as §8's choice 2**: the stick holds the golden image (A7's build), `status` names the running image and its build, and the client puts the current image back by a reload on trial whenever it finds the golden one, counting attempts on the development machine and giving up on an image that failed a set number of times. A8 as first written waits for a persistent `/disk` (H7).

**A9: the lost reboot.** After A7, so that a failure resets on its own: the suspects in §9 ("A6 on the device: step 1"), each tried alone (a reload without `fch=probe`, then `exec reboot`; then `reboot.via=` each way), then A6's remaining sequence. The stage stops at the first step that loses the device for longer than its backstop, and records it.

## 6. Risks and failure modes

- **DMA after the reload.** A controller still writing into memory that the new nucleus has reused corrupts it silently. The mitigation is to turn off bus mastering before the jump, and for each driver to reset its controller first thing.
  - The RTL8125 driver, the xHCI driver and the virtio devices are each checked for this.
  - A4's tier reloads with network traffic in flight.
  - The IOMMU (IVRS) is off and stays off for now.
- **Interrupts after the reload.** An unmasked MSI or I/O APIC entry from the old nucleus can fire into the new one before it has set up its vectors. Everything is masked before the jump, and the new nucleus programs what it uses.
- **The APs.** If the parking loop or its page tables are wrong, CPUs are lost. The suites check that every CPU comes online after each reload, as they do after boot.
- **Firmware state used only once.** Anything firmware hands over and the nucleus consumes or overwrites can't be handed over twice. The reload must pass on the original values it was given, not what the old nucleus changed them to: the memory map, the ACPI tables in reclaimable memory, the framebuffer's mode.
- **The admin service shares the host's and the app manager's fate.** A panic, a hang, or a `/disk` that does not mount makes the device unreachable. After a reload, the trial boot and the resets of §3.6 bring back the stick. On the stick's own image, only the screen and a person remain until A6.
- **The trial deadline.** Too short, and a slow but healthy boot is rolled back: ASP.NET's first start after a cache-refusing nucleus change is the slow case. Too long, and every failure costs that long. Measure the slow case in A1 and set the default from it.
- **State that carries over.** The RAM disk survives a reload, and so does anything the old nucleus wrote into it, including damage. A reload can always bring a fresh data disk, and a reset into the stick always does.
- **The log history.** A slow client misses lines that have been overwritten; it is told how many. A history large enough for a test run costs memory, which is cheap on this device and set smaller on small QEMU machines.
- **No authentication.** Anyone on the LAN can run commands, reload the nucleus and read everything the machine holds. Accepted for now (U5). Never forward the port.
- **Large uploads.** The image is about 60 MB, plus the RAM disk on the device. Measured in A3 (§9): 109 MiB/s into the device-like machine's RAM disk, checked by SHA-256; only a few MiB/s onto QEMU's virtio disk, where FAT's writes were the cost, 39 to 44 MiB/s since the FAT driver's fix for S97 (§9). On the device the image went at 2 MiB/s from an agent; the device received it without a loss, and the sender's losses are in the agents' container network (§9, "S97 on the device"; S97).
- **ASP.NET's start.** Its closure is JIT-compiled at its first start, which delays the admin page after every boot. The persistent code cache carries over with the RAM disk (§3.5), and A1 measures both the cold and the warm start.
- **The page in front of D65.** If the user decides D65 covers it, A2 changes engine (§3.7).

## 7. Test intentions

- The admin service answers each endpoint on the device-like machine. The live log delivers a line written after subscribing, with no gap or duplicate across a reconnect at a cursor. A remote shell command's output matches the console's.
- An app built on the development machine runs on the device with no reboot, and its output comes back to the client.
- A reload in QEMU, repeated several times:
  - comes up with the new image (a marker on its command line), with every CPU online and all memory accounted for;
  - passes the suites;
  - carries the previous boot's log;
  - keeps the RAM disk, what was written to it, and the address.
- A corrupt or incomplete image is refused, and the old nucleus keeps serving.
- A trial left unconfirmed resets, and the known-good image comes back. In QEMU that is the ISO the machine started from. A panic on trial resets the same way.
- A reload during network traffic corrupts nothing: the suites and a checksum of transferred data agree.
- The handover's builders give the expected page tables, responses and memory map for synthetic inputs (unit tests).
- On the device, the agent's loop of build, reload, suites and verdict completes unattended, and its time is recorded.
- The page works in a browser against the device. This is checked by hand, and only the endpoints it uses are covered by the tier.

## 8. Open decisions

- **D65 and the page:** a plain HTML page (recommended), or Blazor Native. A2 built the plain page, as its brief asked; Blazor Native has no renderer for another machine's browser (it draws through Vulkan on os.net's screen), so the other choice would mean a web backend for it first. Still for the user to confirm that D65 does not cover a page served to a remote browser.
- ~~**The port.**~~ Resolved by A1's implementation: **8081**. It is the next port after the web apps' 8080, so it is easy to remember and taken by no app; it is unprivileged on the development machine too, so an interactive QEMU run forwards the same number (127.0.0.1:8081) and the address reads the same in QEMU and on the device. Port 80 was considered, for a page at the bare address, but QEMU's forward on the development machine could not use it without privileges, so the number would differ between the two.
- **The trial deadline's default,** set from A1's measurement of the slow case. Until then `reload` uses 120 s (A4).
- ~~The reload's image on the wire~~ **decided in A4 (2026-12-01): a directory per boot entry that the build emits** (§9, A4). The client sends it as files; the device reads them from a file system.
- ~~**The log history's size,** and whether it stays text or gains structure (a level and a time per line).~~ Resolved by A2: **4 MiB** (1 MiB below 1 GiB of memory), and it stays text. The level is recognised from the text by the admin service, in one place (§9); a time per line is not needed yet.
- ~~**Remote test runs:** suites first and then the host (a `test.end` value), or the suites runnable from a host that is already up.~~ **Decided in A5 (2026-12-01): suites first, then the host, on a boot the client starts by a reload** (`osnet-remote test`: `reload` with `test test.end=host`). A host that is already up does not run them. Why:
  - The suites test a fresh boot: the nucleus's paging, every CPU coming online, the memory map, the GC and unloading counts, the code cache's counters, isolated universes' teardown. Several start and stop the host themselves (`SystemHostTests`). Inside a running host, beside the admin service and its apps, they would share the machine with what they measure, and a second way to start them (a runner in the host's world) would have to be kept.
  - A reload costs one to two seconds (§9, A4), so a boot of its own is no real cost. An unchanged image sends no files, so the same command also runs the suites on the image the machine already runs.
  - The new boot is what U1 is about: the image just built runs only after a reload.
  - The reload's trial covers a suites run that breaks the boot. A panic resets into the stick, and so does a boot that never answers.
  - **A failed run goes on to the host too** (it used to halt), so the client reads the failures. The verdict comes from the boot's log history (`GET /log`), where the suites' `[test]` lines already are, so no new route was needed.
  - **On failure the boot is left on trial, not rolled back at once.** It stays up so it can be looked at (`log`, `exec`), and the next reload can start from it. It resets into the machine's own image when the trial ends: `exec confirm` keeps it, `exec reboot` resets now. Only a boot that passed is confirmed.
- **Hangs:** the watchdog, a switchable outlet, or a person (A6). Decided for what QEMU can show (A6, §9): **the software watchdog, on for every reloaded boot on trial** (its whole run, not just the trial) and on any boot with `watchdog=SECONDS`; off by default on the stick's own boots, so a hang there stays on the screen for a person until the device's answers are in. **The FCH hardware watchdog runs exactly while the software one does** (decided in A6 on the device, §9): on every reloaded boot on trial and with `watchdog=SECONDS`, fed by the software watchdog's passing checks. Power control: none (the user, 2026-12-02); so the device's boots all run the watchdogs (A7), the stick's included, which settles the earlier question of the stick's entry: the device ISO's entries carry `watchdog=10`, and a reload keeps the boot's own `watchdog=` (§9, "A7").
- ~~**Where the failed boot's record lives across a reset.**~~ Decided in A6: a fixed physical window at 64 MiB (`bootrecord=ADDRESS`), used only when the memory map has it in one usable entry (§9).
- **Authentication:** none for now (the user, 2026-12-01). When and how is a later decision.
- ~~**A8: where the current image waits across a reset.**~~ Decided 2026-12-02 by the orchestrating agent under the user's instruction to proceed with its recommendations (the user may override): **choice 2**, the client puts the current image back; choice 3 follows once a persistent `/disk` exists (H7), and A8's original design then applies unchanged. Choice 2 adds nothing to the device, keeps the stick read-only, and matches how the agents work: every device session starts from a client that can reload first. The gap it leaves, current code running unattended only after a client came by, costs nothing while no app needs to run unattended. What A8 stopped on: A8 assumes `/disk` keeps the installed image and the attempt count through a reset. On the device it keeps nothing: `/disk` is the stick's data disk, which Limine decompresses into RAM at every boot (Hardware-Plan.md H4; Engineering-Notes.md: "Writes are lost at reset"), and the golden flow runs only on the stick's own boot, which always follows a reset or a power-on. Nothing else os.net may write survives one either: the stick has no USB mass-storage driver (Tech-Debt S89) and is never written remotely (§4), the NVMe has no driver before H7 and is not written (§4), RAM is very likely lost (A6 step 1: 0xCF9 resets are cold and the DRAM reset line is driven), and the boot record's window is RAM. So, as specified, a golden boot on the device would never find an installed image and would always stay on itself. The choices:
  1. **The image comes over the network at the golden boot**: the golden image fetches the current one from a server on the LAN, which keeps the attempt count too (or a few CMOS bytes do, firmware's NVRAM, which this project does not otherwise write). It needs a server that the device can reach and that is up whenever the device resets; the agents' container is not reachable from the LAN as it stands.
  2. **The image comes back by the client**: the golden image is a recovery image that answers (with A7's watchdogs and the boot record), `status` says it is the golden one, and the client puts the current image back by `reload` whenever it finds the golden one running, as `osnet-remote test` already does; the attempts are counted on the development machine. Nothing new on the device, and nothing current runs unattended until a client comes.
  3. **A persistent `/disk` first**: H7's data partition on the NVMe, or USB mass storage on a second stick or partition (S89). A8's design as written then works unchanged; it can be built and proven in QEMU now (a virtio `/disk` survives a reset there) and stay inert on the device's RAM disk until then.

## 9. Results

### A1: the admin service (QEMU, 2026-12-01; run on the device 2026-12-02, "A1–A5 on the device" below)

**What was built.**
- `4-apps/web/Admin` (`admin`), an ASP.NET Core app on the data disk, marked as an os.net system app (OS-Plan.md §3.14). `Apps.Start=admin` starts it at boot on the run ISO and the device ISO's default entry; the tiers' images leave it out, so their runs and timings are unchanged.
- It listens on **8081** (§8). The screen and log show `admin: listening on port 8081 (… ms after its start, … ms after boot; boot ID)`, then `admin: http://ADDRESS:8081/` once DHCP answered.
- The routes, all for `curl` (Engineering-Notes.md, "The admin service"):
  - `GET /status`: JSON with the boot ID, uptime, CPUs, memory, GC, the code cache, devices, the network and the apps. It reuses `ISystemStatus`, the app manager's list, and the shell's own `cpu`, `gc`, `jitcache`, `devices` and `net`, run in a session and returned line by line.
  - `GET /log?from=N`: the history as text, with `X-Log-Start`, `X-Log-End` and `X-Log-Missed`.
  - `GET /log/live`: SSE, whole lines, each event's id the position after it; `Last-Event-ID` resumes there. The events `missed` and `reset` report a cursor the history no longer holds and one from another boot.
  - `POST /shell`: the body's command line in a session of the host's shell, its output streamed without banner or prompts. Each command run is logged as `admin: shell: COMMAND`, so remote actions show on the screen.
  - Every answer carries `X-Boot-Id`.
  - Later routes: `/shell/ws` (A2), `/files` (A3), and `/screen`, what the display shows as a PNG ([GPU-Device-Plan.md](../3-system/graphics/GPU-Device-Plan.md) R0, "R0: the screen" below).
- The host gained two things, on the pattern of the app-facing services the Desktop uses:
  - `ILogHistory` (OsNet.Abstractions, served by `LogHistoryService` over `OsNetHost_LogRead`), which reads from a position, says where the text starts so a reader sees what it missed, and treats a position past the end as another boot's;
  - `SystemStatus.BootId`, drawn when the host starts. A host restarted from the recovery shell gets a new one too. No nucleus change was needed.
- The QEMU runner forwards a host port to the guest's 8081 (`QemuMachine.AdminPort`; interactive runs use 127.0.0.1:8081, or `OSNET_ADMIN_PORT`).

**The tier.** `dotnet build -t:KernelDevice`'s host run, on the device-like machine, now also waits for `admin: listening on port 8081` and then (`common/tools/qemu/AdminCheck.cs`):
- calls `/status` and checks the boot ID against `X-Boot-Id`, the CPUs, the address, the devices, the GC lines and the admin app running;
- reads `/log` from 0 and from its end, checking the headers against the text;
- subscribes to `/log/live`, logs a mark through `POST /shell echo …`, reads until it arrives, disconnects, logs a second mark, reconnects with the last event's id, logs a third and reads until it arrives. The two streams together must be exactly the history from where the first began, with each mark once. First run: 102 characters across the reconnect, the marks once each;
- runs `status` through `POST /shell`, types `status` on the USB keyboard, and requires the same line once numbers are set aside. They matched (`up N ms, 16 CPUs, busy N ms; memory N MiB used, … ; network 10.0.2.15`).

**Time to listening.** "After boot" counts from kernel entry (the nucleus's TSC); "after its start" from the app manager starting it, after its assemblies were read from the disk.

| Machine | Start | After its start | After boot |
|---|---|---|---|
| Device-like (16 CPUs, 24 GiB, RAM disk) | cold: no code cache on the RAM disk, as on every boot from the stick | 338 ms | 928 ms |
| Normal QEMU (4 CPUs, 512 MiB, virtio disk) | cold: a fresh data disk | 209 ms | 788 ms |
| Normal QEMU | warm: the persistent cache the cold boot wrote (`shared.jitcache`, `apps/admin.jitcache`) | 64, 66 ms | 467, 466 ms |
| Normal QEMU | coldest: `jitcache=off` and a fresh disk, as after a nucleus change whose boot image cache is refused | 170 ms | 903 ms |

The boot image's own cache covers the host in the first three rows, so "cold" there means ASP.NET's closure compiled at its first start: 4007 methods compiled on the cold boot, 131 on the warm one, with 3449 of the shared cache's 5010 and all 10 of the admin's own linked. The app's own code is small; nearly all of its start is the shared framework's.

**Memory** (normal QEMU, 40 s after boot, `status`): 317 MiB used and a heap of 40 MiB with the admin service started cold, 314 MiB and 30 MiB warm, against 302 MiB and 16 MiB on the system image without it.

**For the trial deadline (§6, §8).** Every boot from the stick is a cold start, since the stick's RAM disk has no code cache; a reload keeps the RAM disk and so the warm cache. Even the coldest case, with nothing cached, listens under a second after kernel entry in QEMU (the app's own share varies by tens of milliseconds between runs, so the rows' order there is noise), so the admin service is not what sets the deadline. The device's numbers are still owed (S93).

**For A2 and A3.**
- The page can be served by the same app beside the routes: `/` is the routes as text today and becomes the page.
- The live log and the history are the routes A2's log view needs; the errors filter is a client of the same text.
- The shell over a WebSocket can reuse `ShellCommands`' session handling with a reader fed from the socket.
- A3's client calls these routes. It keeps the last event's id to resume, and the boot ID to tell a new boot.

### A2: the admin page (QEMU, 2026-12-01; the page in a browser owed on the device, Tech-Debt S93)

**What was built.**
- **The page** (`4-apps/web/Admin/admin.html`): one static HTML file with a little JavaScript, no framework and no build step, served at `/` to a browser (`Accept: text/html`). `curl` still gets the routes there, and always at `/api`. It is compiled into `admin.dll` as a string, as the Vulkan samples' shaders are, rather than kept as a file on `/disk`. That makes one artifact, built and deployed with the routes it calls, so the two cannot drift apart, and the empty builder needs no static-file middleware or content root. A manifest resource was the first try: os.net's loader serves none (`GetManifestResourceStream` returns null), and the admin app's first device-like run died of the resulting `NullReferenceException`. Its report reached the screen with its stack, the first real check of the path below. With E41 fixed, the page is that manifest resource again (`admin.html`), still one artifact with the routes. Its header says plainly that there is no authentication. It shows:
  - the live log, from the oldest line kept, through one Server-Sent Events stream (`/log/live?errors=mark`): the browser resumes at the last event's id across reconnects; it follows the end unless scrolled up, with a "new lines below" button; a marker for missed characters; errors highlighted by severity; the last 50 000 lines kept;
  - an errors view: the same stream's flagged entries, each whole with its stack, and their count;
  - an interactive shell over a WebSocket, with a command history;
  - state panels from `/status` every 5 s: boot ID, uptime, CPUs, memory, GC, network, the log's error counts, apps, devices, and the shell's `net`, `cpu`, `gc` and `jitcache` lines;
  - a notice when the boot ID changes, from the live log's `boot` event or from `/status`: the device rebooted or reloaded, and the log starts over.
  Light or dark follows the browser's preference.
- **The WebSocket shell** (`GET /shell/ws`): one session of `IShell` per socket. Each text message is a command line, or several, and each line is logged as `admin: shell: COMMAND`, as `POST /shell` does. The session's output goes back as it is printed, banner and prompts included. Closing the socket ends the session, and `exit` closes the socket. It reuses `ShellCommands`, with a line reader over the socket's lines in place of the fixed commands. `POST /shell` is unchanged.
  - **It works on os.net since Tech-Debt E41 was fixed (2026-12-01, OS-Plan D69).** At first it did not: Kestrel's upgrade runs `BodyControl`'s static constructor, which builds its messages from Kestrel's string resources; os.net served no manifest resources, and ASP.NET's string classes ignore `UseSystemResourceKeys`, so the upgrade died of a `TypeInitializationException`. The engine now serves every loaded assembly's resources in ILC's blobs, and `KernelDevice`'s check runs a session over the socket with no exception. The page's stopgap, each line through `POST /shell` when the socket never opened, is gone: a shell that does not start now says so.
- **Errors recognised in one place** (`LogErrors`), from the log's text, on the server:
  - the loggers' `warn:`, `fail:` and `crit:`, with the exception the logger writes on the lines after;
  - `Unhandled exception…`, an app's `Main` or thread;
  - `os.net: PANIC`, `os.net: NMI hang dump:`, and the engine's and nucleus's unhandled-exception lines;
  - a failed `[test]`, an `assertion failed:`, `[test] watchdog:`, and `os.net: kernel suites FAILED`.
  An entry goes on over the indented lines after it. `/log?errors` and `/log/live?errors` give only the entries, and on the live log each entry is an event named `warn`, `fail` or `crit`. `errors=mark` gives every line with the entries marked: the page's stream. `/status` counts the entries since boot (`log.errors`). A3's client uses the same routes, so there is no second classifier. The live log also begins with an event `boot` carrying the boot ID, and `&boot=ID` makes a stream from an earlier boot start over with `reset`.
- **The shell's `log LEVEL TEXT`** writes a line as the host's loggers do (`warn: shell: TEXT`), for marks and to provoke an entry.
- **A larger history: 4 MiB**, 1 MiB on a machine with less than 1 GiB (§8). A test run's serial log is 100 to 280 KB, so a whole boot and a suites run fit many times over. The nucleus keeps its 64 KiB static history until `Log.StartBuffering`, then copies it into the larger one on the native heap; positions and `Log.ReadHistory`'s cursor semantics are unchanged. The host's terminal now shows only the last 64 KiB when it attaches, as before, rather than up to 4 MiB on a host started late. A4's reload read its 68 KiB of the previous boot's log from the history's oldest position, which was the tail while the history was 64 KiB; it now reads from 68 KiB before the end, so the module keeps the boot's last words (`ReloadTest` checks them).

**Unhandled exceptions and the log.** Each path was checked:
- An app's `Main` (`OsNet.Runtime.AppHost.Run`): `Unhandled exception: …` and the stack, through the app's console, which reaches the log even when a shell session captures it (`AppOutput`). Reached the log; the tier proves it with `run fault`.
- An app's thread or pool worker (`AppHost.OnUnhandled`): `Unhandled exception on thread N (NAME) of app APP: …` and the stack. Reached the log; the tier proves it with `run fault thread`.
- A host service: the generic host logs a failing `BackgroundService` through the host's loggers (`fail:` and the stack), the console's shell logs its own failures the same way, and a host thread's exception goes through `AppHost.OnUnhandled` (`… of the host`). **Gap closed:** a remote session's failure (`IShell.RunSessionAsync`, used by the admin service and the Desktop) only faulted the caller's task. `POST /shell crash` answered `shell: shell crash requested`, and nothing reached the log. `ShellSessions` now logs it (`fail: OsNet.Host.ShellSessions: A shell session failed` and the stack); the tier proves it with `crash`.
- An ASP.NET request in the admin app. **Gap closed:** the empty builder has no logging, so Kestrel's own reports went nowhere. A1's middleware printed a request's exception as `admin: … failed:`, which no classifier would know, and an exception after a stream had started was not caught by it at all. The host's loggers now take ASP.NET's logging from warnings up (`HostLogging`), and Kestrel reports such an exception as `fail: Microsoft.AspNetCore.Server.Kestrel: … An unhandled exception was thrown by the application.` with its stack. The middleware's catch is gone. A unit test proves it on stock .NET's Kestrel, and the device-like run proved it on os.net: the failed WebSocket upgrade above reached the screen as Kestrel's `fail:` entry with the `TypeInitializationException`, its inner `MissingManifestResourceException` and their stacks.
- Not closed, and .NET's own behaviour: a faulted task that nobody awaits (`TaskScheduler.UnobservedTaskException`) is logged by no one.

**The tier.** `KernelDevice`'s host run (`AdminCheck`) now also:
- fetches `/` as a browser and checks that it is the page, that it names `/status`, `/log/live` and `/shell/ws`, and that it says it has no authentication; checks that `/` with curl's `Accept` and `/api` give the routes;
- opens `/shell/ws`, reads the banner and prompt, sends `status`, and checks the answer against the console's `status` line. Until E41 was fixed it let one failure pass, Kestrel's `MissingManifestResourceException`; now the session must work;
- runs `log info` and `log warn` with a token, `run fault`, `run fault thread` and `crash` through `POST /shell`. It then checks that `/log?errors` holds the warning and each exception with its first stack frame, and not the info line, which the full log holds. It checks that `/log/live?errors` delivers the warning without the info line, and that `/status` counts at least one warning and three failures.

Checking the page itself is manual (Engineering-Notes.md, "The admin service").

### A3: the client and the app swap (QEMU, 2026-12-01; run on the device 2026-12-02, "A1–A5 on the device" below)

**What was built.**
- **Files into the machine.** The admin app gained `PUT /files/PATH`, which streams the body into `/PATH.part` under `/disk` (refusing any other place, an empty part, `.` and `..`), hashes it as it goes, renames it over `/PATH` once all of it arrived, and answers `{path, bytes, sha256, milliseconds}`; `GET /files/PATH` reads any file back and `DELETE /files/PATH` removes one under `/disk`. Kestrel's 30 MB body limit is lifted for the upload. `/disk` is the plan's writable file system: the virtio disk in QEMU, the RAM disk on the device; no RAM file system was needed.
- **The client**, `osnet-remote` (`common/tools/remote`, a project since it spans files; Engineering-Notes.md, "osnet-remote"). The machine is `--device`, `$OSNET_DEVICE` or `127.0.0.1:8081`. Its commands: `status [--json]`; `log [--from=N] [--errors]`, and `log --follow` with `--until=TEXT` and `--timeout=S`, which resumes at the last event's id after a lost connection and starts again from zero when `X-Boot-Id` changes; `exec "CMD"…`; `put`, `get`, `rm`; `run [--start] APP [ARGS]`; and `wait [--new-boot=ID]`. One set of exit codes for all: 0 done, 1 the machine answered with a failure, 2 usage, 3 no answer, a lost connection or a checksum mismatch.
- **A failed shell command** is told by its output, since the shell has no exit status: the lines its commands print on failure (`unknown command:`, `usage:`, `no app named`, `run:`, `ls:`, an app's non-zero `exited with`, the service's `shell: …`) make `exec` exit 1. It is a list in one place (`ShellVerdict`); an app's own line that starts the same way is misread, a cost accepted over changing every command's output.
- **The app swap.** `run APP` uploads the assembly, its `runtimeconfig.json` and `deps.json` and the private assemblies `deps.json` lists to `/disk/apps`, where the app manager finds disk apps; stops a running instance of the same name first, waits until an earlier instance has unloaded (a private assembly name loads in one live context at a time), then runs it through `exec` and judges its `exited with` line. A changed assembly has a new MVID, so its cached code is refused and compiled again. Two limits: the ramdisk's apps are found before `/disk/apps`, so `run` refuses a name the ramdisk has (`GET /files/apps/NAME.dll`); and an uploaded app is not in `osnet.metadata`, so reflection over its own types finds nothing.
- **`--errors`** filters on the client (`LogErrors`: `warn:`, `fail:`, `crit:`, `Unhandled exception`, `os.net: PANIC`, a failed verdict, and the indented lines after one). A2's recogniser and its server-side filter were not on master when A3 finished: merging them means one rule set, and the client asking the server to filter. Done when A2 landed: `--errors` now asks for `/log?errors` and `/log/live?errors`, and the client's own `LogErrors` is gone.
- **Reload** was left for the merge with A4, whose shell commands were not on master; it is in "A3+A4: the client's reload" below.

**The tier.** The device-like machine's host run (`dotnet build -t:KernelDevice`), after A1's admin check, runs the client as an agent would (`common/tools/qemu/RemoteCheck.cs`, `--remote` and `--swap`): `status` and `status --json` agree on the boot ID; `exec echo` answers exactly and an unknown command exits 1; 16 MiB of random bytes are `put` (verified by SHA-256), read back identical with `get`, removed with `rm`, after which `get` exits 1, and a `put` outside `/disk` exits 1; `log --follow --until` connects, an `exec echo` logs its line, and the follow sees it and exits 0; and the app swap: `run` of `4-apps/web/tests/apps/SwapApp` (`swapapp`, in no image) prints its build 1 line, `run` of `SwapAppChanged` (the same assembly name, other code) prints build 2's, each `exited with 0`, and after each the app manager no longer lists the instance (unloaded), all on one boot.

**Upload throughput** (16 MiB of random bytes, `osnet-remote put`, SHA-256 checked):

| Machine | `/disk` | Time | Rate |
|---|---|---|---|
| Device-like (16 CPUs, 24 GiB), the tier | the RAM disk, as on the device | 146 ms | 109 MiB/s |
| Normal QEMU (4 CPUs, 1 GiB), by hand | the virtio disk | 2.5–5.9 s | 2.7–6.3 MiB/s |

On the normal machine, variants of the route (`curl -T`, an experiment not kept) split the time: the body read and dropped took 34 ms (465 MiB/s), so the network and Kestrel are not the limit; written without hashing, 5.1 s; hashed without writing, 0.75 s; and a `GET` of the file 0.08–0.10 s. The cost is the FAT write to the virtio disk: FAT32 with 512-byte clusters, so 16 MiB is 32,768 cluster allocations and FAT updates, through synchronous block requests. On the RAM disk the same writes are memory copies. The hash-only 0.75 s does not match the device-like machine, where hashing and writing together took 146 ms, and was not chased. For A4, an image of about 60 MB uploads in well under a second on the device-like machine; on the device it is the RTL8125 and the RAM disk, to measure (S93).

**Swap turnaround** (the tier, device-like machine): `osnet-remote run` of the 4.5 KiB app, from the command to its exit (stop check, three uploads, unload wait, `run`): 88 ms for the first build and 104 ms for the changed one; each instance was gone from the app manager's list 42–64 ms after it exited.

### A4: reload in QEMU (2026-12-01; run on the device 2026-12-02, "A1–A5 on the device" below)

**The image (§8, decided).** A reload image is a directory per boot entry, which the build emits (`dotnet build -t:ReloadImages`: `build/reload/run`, the run ISO's entry): the entry's files at their ISO paths, a `limine.conf` holding that entry alone, and `SHA256SUMS` in sha256sum's format over every file it names and the configuration. Why this form:
- It is what Limine itself reads: the nucleus, its modules and the command line come from `limine.conf` as Limine would take them, so the reload starts exactly what the stick would. Nothing new describes an image.
- Files, not an archive: A3's upload copies files into a file system, and `sha256sum -c` checks a copy on the development machine; there is no archive format to write and parse on both sides. Unchanged files (most of `/system`) can later be skipped by their sums.
- Not the ISO: parsing ISO 9660 on the device would be new code for no gain, and the ISO carries the data disk, which a reload hands over in place instead.
- Compressed modules (`$`, the data disk) are left out of the image; an image that names one is refused. A reload image may name its own `/disks/` modules, uncompressed, and then the running RAM disk is not carried.

**The commands** (Engineering-Notes.md, "Reload"; what A3 calls remotely):
- `reload DIR [--trial=SECONDS|--no-trial] [WORDS]` reads the image from a file system and hands each file to the nucleus with its sum (`OsNetHost_ReloadFile`), which checks the sums, the ELF and the requests and builds the handover while everything runs (`OsNetHost_ReloadPrepare`). A refused image is freed and the old nucleus keeps running, with `reload: refused: REASON` on the shell and in the log. Ready, the shell stops the host (`PowerAction.Reload`), and the nucleus quiets the devices and jumps (`OsNetHost_Reload`).
- The new command line is the entry's, then `reload.boot=N`, `reload.trial=SECONDS` (default 120 s until §8's measurement), `Network.PreviousAddress=ADDRESS`, then WORDS.
- `confirm` ends the trial. An expired trial resets the machine; a panic on trial shows for 5 s, then resets.

**What the nucleus does** (`1-boot/machine/reload`):
- Everything it hands over lies in frames taken now from its free memory: the image (loaded from the staged ELF), the modules (read straight into frames by the host), the previous log's module, and one arena for the page tables, responses, strings, stacks and the trampoline. Building overwrites nothing in use; a refusal frees it all.
- The memory map is firmware's map as the first boot got it, with all RAM the old nucleus used free again but for those claims (`HandoverMemoryMap`). The RAM it hands out is the same in every boot, which each boot logs (`memory map: N KiB of RAM`) and the tier compares.
- The responses copy what the first boot's bootloader gave (bootloader info, the framebuffer with its EDID and modes, RSDP, TSC frequency, the CPUs) and point the new image's requests at them, the HHDM offset kept. Requests a reload cannot answer exactly (another base revision, an unknown request, x2APIC, internal modules) refuse the image.
- At the jump: every PCI function but bridges (and a display controller no driver claimed, which scans out firmware's framebuffer) loses bus mastering, MSI is turned off, MSI-X masked, INTx disabled; every I/O APIC input is masked; each CPU masks its local APIC's sources and leaves nothing in service. The CPUs stop as for a collection (`Smp.HandOver`), each calls a trampoline mapped at the same address in both page tables, and sets Limine's machine state (PAT, CR0, CR4, EFER, its GDT, no IDT, RFLAGS 2, zeroed registers). The APs wait in Limine's parking loop for `goto_address`; the BSP jumps once they all have.
- Known differences from Limine, invisible to os.net's nucleus, are in Tech-Debt S95. A device vector still requested in a local APIC when the new nucleus enables interrupts is acknowledged and dropped (`DeviceInterrupts`), where it used to panic.

**Carried over (§3.5).** The RAM disk in place (its module record as Limine gave it); the DHCP lease as `Network.PreviousAddress`, which the DHCP client requests first in INIT-REBOOT and QEMU's server acknowledges; this boot's log history (64 KiB) as the module `/system/previous-boot.log`. A panic record waits for A6: a panicking boot does not reload, and a reset keeps nothing unless the firmware leaves RAM alone.

**The driver audit (§6).** Every PCI driver (virtio's transport for blk, net, gpu and input; xHCI; RTL8125; there is no AHCI or NVMe driver) already reset its controller before programming it, but turned bus mastering on before that reset: a device the old nucleus left running could write into reused memory in between. Now each enables memory decoding only, resets, then enables bus mastering (Tech-Debt S96); the virtio reset wait is bounded, xHCI's halt is checked, and enabling MSI-X turns MSI off. The RTL8125 part never ran (QEMU has no RTL8125).

**The tier** (`dotnet build -t:ReloadTest`; `common/tests/system/Reload.cs`). An ISO whose RAM disk holds the reload image boots on the normal machine (BIOS, 4 CPUs, 3 GiB, serial, resets reboot the ISO). It runs an app so that its code cache lands on the RAM disk, refuses an image with a wrong sum and one whose nucleus is not an ELF, then reloads three times with HTTP requests through the port forward in flight; each new boot runs the kernel suites (`test ... test.end=host`) and must pass them with 4 of 4 CPUs and the first boot's RAM total, get the old address by INIT-REBOOT, still hold the app's cache file, show the previous boot's log, confirm its trial, and serve httpd's page intact. Then a reload without suites is timed, an unconfirmed 20 s trial must reset into the ISO, and a reload whose nucleus panics (`crash`) on trial must too.

**Measured** (the tier's run, KVM on the development machine, 4 CPUs, 3 GiB, BIOS; one run):

| | Cold boot from the ISO | Reload |
|---|---|---|
| To the shell, as the runner sees it | 2.3 s from QEMU's start | 1.6 s from typing `reload` |
| Firmware and Limine | 1.8 s (`kernel entered 1817 ms after reset`) | none |
| Checking and staging the image | none | 0.7 to 1.0 s for 223 files, 52.1 MiB, from the RAM disk |
| Kernel entry to the shell (`boot ok`) | 257 ms | 257 ms |
| Kernel entry to the next kernel entry, a reload without suites | | 1.27 s (TSC: 320217 to 321490 ms after reset) |

- The new boot is indistinguishable in its log from a cold one but for `reload.boot=N` on its command line: `bootloader: Limine 12.11.1`, `cpus: 4 of 4 online`, and `memory map: 3145204 KiB of RAM` in every boot. Only the shares differ: the cold boot's map has 14548 KiB bootloader-reclaimable and 452 entries (a Limine module each), a reloaded boot's 4416 KiB (the handover's arena: 4 MiB and 64 KiB per CPU, of which 430 to 500 KiB are used, the five 64 KiB stacks among them) and 29 to 345 entries, by how the old nucleus's free memory was split.
- Each reload's suites passed (166 tests with the code cache, 162 without its own tests), with 78 to 107 HTTP answers through the forward in flight and none wrong, and INIT-REBOOT acknowledged the address every time.
- The unconfirmed 20 s trial reset into the ISO; the panic on trial reset 5 s after `os.net: PANIC`.
- On the device the reload saves the firmware's POST and Limine's menu and loading: about 12 s of the 17 s of Hardware-Plan.md §9 (H3). Measuring it there is A5.

### A3+A4: the client's reload (QEMU, 2026-12-01; run on the device 2026-12-02, "A1–A5 on the device" below)

**What was built.** `osnet-remote reload [--trial=S|--no-trial] [--no-confirm] [--all] [--timeout=S] [IMAGE-DIR] [-- WORD…]` (`common/tools/remote/ImageReload.cs`; Engineering-Notes.md, "osnet-remote") does A3's planned sequence as one command, with a check of its own at each end:
- **The image, checked here.** IMAGE-DIR defaults to the build's `build/reload/run`, found from where the client was built. Every file its `SHA256SUMS` names is hashed before anything is sent; a file that does not match refuses the image on this side (exit 1, nothing sent).
- **Only what changed is sent.** The image goes to `/disk/reload/NAME`. A file whose line in the machine's copy of `SHA256SUMS` equals the local one is skipped; that copy is deleted before any file is replaced and written after the last, so it only ever names files that arrived with those sums (each `PUT` is checked by SHA-256). No new route was needed: the skip reads one small file with `GET /files`. `--all` sends everything, for a machine whose copy was changed behind the client's back (the nucleus then refuses the image with a checksum mismatch, so a wrong skip costs a retry, never a wrong boot).
- **Staged, or refused.** The shell's `reload` runs through `POST /shell` with the trial option and `reload.mark=RANDOM` before the caller's words; the machine's lines stream through. `reload: refused: REASON` ends the client with exit 1 and `reload refused: REASON`; `reload: stopping the host` starts the wait. `ShellVerdict` now counts `reload: refused:` and `reload: unknown option` as failures, so `exec reload …` judges them too.
- **The new boot, told apart.** Every 100 ms a `GET /` goes out on a new connection and runs up to 2 s beside the later ones, until one answers with another boot ID. A connection kept from the old boot, or a request sent before the new boot's network is up, only answers when TCP retransmits: with one request at a time and a 2 s limit, the first answer came 1.4 s after the admin service listened. The new boot is then checked with `config reload`: its `reload:mark` must be this reload's, or another boot came back (a reset into the machine's own image shows no `reload:` keys at all), and the client exits 1 without confirming.
- **Confirmed**, unless `--no-confirm` or `--no-trial`; then the trial left is printed.
- **Each phase timed:** `upload:`, `stage:` (the machine's check and staging, up to its stop), `boot:` (stop to the first answer, split at the new kernel's entry, placed by the `uptimeMs` of a `/status` read just after), `confirm:`, `total:`.
- **`log --previous`** reads `/system/previous-boot.log`, the old boot's last 68 KiB of log. `get` reached it already; the command names it, and exit 1 says this boot was not reloaded. It has no `--errors`: since A2 the errors are recognised by the service, over its live history only, and the previous log is a file.

**The tier.** `dotnet build -t:ReloadTest` now forwards a host port to the admin service and runs the client (`--remote=`) after its three typed reloads with suites: `reload` of `build/reload/corrupt-sum` exits 1 on this side (`the image is refused here: checksum mismatch: boot/osnet-kernel.elf`); `reload` of `corrupt-elf` sends nothing (the ISO's disk holds the same image, so both files are skipped) and exits 1 with the machine's `reload refused: the nucleus: not an ELF file`; the boot ID is still the same; then `reload build/reload/run -- marker=client` sends the whole image, reloads, finds its mark, confirms and exits 0, after which the serial transcript shows the new boot's `marker=client`, its prompt and `reload: boot confirmed`, and `log --previous` holds the old boot's `admin: shell: reload /disk/reload/run reload.mark=…` and `os.net: reloading`. The unconfirmed trial is now the client's too: `reload --trial=20 --no-confirm -- marker=unconfirmed` with the default image sends 0 of 223 files, exits 0 once the new boot answers, and the machine resets into the ISO 20 s later. The tier's whole run, build included, took 5 min 23 s.

**Measured** (the tier, KVM, normal machine with 4 CPUs and 3 GiB, the RAM disk as `/disk`; second run, after the poll was fixed):

| Phase | Whole image sent, confirmed | Nothing to send, left on trial |
|---|---|---|
| Upload | 1.05 s: 223 of 223 files, 52.1 MiB, 49.5 MiB/s | 0.01 s: 0 of 223 sent |
| Stage (the machine's check and staging, to its stop) | 0.97 s | 0.75 s |
| Stop to the new boot answering | 0.81 s: the new kernel entered 0.24 s after the stop, the admin service answered 0.56 s after that | 0.81 s: 0.28 s and 0.53 s |
| Confirm | under 0.01 s | not asked |
| Total, from the command | 3.01 s | 1.88 s |

- The upload's 49.5 MiB/s is half of A3's single 16 MiB file into the device-like machine's RAM disk (109 MiB/s): 223 requests, most of them small, each with its own create, write and rename. Sending files in parallel is the obvious next step if the device's upload dominates; the skip makes it matter only when most of the image changed (a change to the nucleus sends the files that changed with it and `SHA256SUMS`).
- From the stop, the new boot answers in 0.8 s; the serial transcript puts the admin service's `listening` 0.49 s after kernel entry, so polling adds under 0.1 s. Before the fix the same span measured 2.2 s.
- The whole loop from a finished build, with an unchanged image, is under 2 s here, against 2.3–2.8 s for a cold boot from the ISO to the shell alone; with the whole image sent, 3 s. The device's numbers are A5's.

### A5 (QEMU stand-in): remote test runs and the device loop (2026-12-02; run on the device the same day, "A1–A5 on the device" below)

**What was built.**
- **Remote test runs (§8, decided): suites first, then the host.** `osnet-remote test [--trial=S] [--no-confirm] [--all] [--timeout=S] [IMAGE-DIR] [-- WORD…]` (`common/tools/remote/SuitesRun.cs`, `SuitesVerdict.cs`) is `reload` with `test test.end=host` before the caller's words. After them come the device's suites, `app.OsNet.Tests.Answer=42` and the device ISO's `tests=` list, each left out when a word sets its name. The nucleus takes a name's first value, while the engine's `app.*` and the host's configuration take its last, so order could not decide. Its steps:
  - The trial defaults to 300 s. The new boot may answer up to a minute past it, so a boot the trial reset shows as the machine's own image coming back, not as silence.
  - Once the new boot answers with this reload's mark, the client follows its live log until `os.net: boot ok` follows the verdict.
  - It then reads the whole log from the host started for good, and prints `suites: PASSED|FAILED, N passed, N failed, S s from kernel entry to the verdict` and the machine line. For each failed test it prints the test's `[test]` lines, its indented lines (assertions, expected and actual values, measurements) and any errors.
  - A boot that passed is confirmed. A failed one is left on trial (`confirm: not asked: …`): it stays up to be looked at, and resets into the machine's own image when the trial ends.
  - Exit 0 passed; 1 failed, refused, or the machine came back as its own image (the client then points at `log --previous`, which since A6 reads the failed boot's log when the machine kept it across the reset); 3 no answer.
- **`test.end=host` goes on to the host after a failed run too** (`KernelMain.EndTestRun`). It used to halt, or end QEMU, which left nothing to read remotely.
- **The tests' own hosts start no apps** (`SystemHostTests.NoStartApps`, appended to the background host's options and the scripted shell test's; the host's configuration takes a key's last value). A reloaded suites boot keeps its entry's `Apps.Start=admin`, so every host the suites started in the background also started the admin service. Its first device-like run answered the client in the middle of the suites. The client, following the live log, then made the admin service stream the log while `ee.unload_reclaims` measured: 190 KB of GC heap growth per cycle, against a limit of 160 KB. The admin service now answers only after the verdict.
- **A suites boot does not read the persistent shared code cache** (`CodeCacheService.TestBoot`). The RAM disk survives a reload, and with it the `/disk/cache/shared.jitcache` that the previous suites boot's host wrote when the reload stopped it. That cache holds `objects.dll`'s optimized code, so the next suites boot compiled none of it, and 14 tests that count what the JIT resolves failed: `ee.devirt_*` and `ee.comparers_*` ("had calls resolved (0)"). The Kernel tiers never met this because they boot a fresh disk. A4's tier works around it with `jitcache=off` and `!ee.cache_` on its later reloads, which is no longer needed. A suites boot still writes the file, and app caches are unchanged.
- **The device tier** (Hardware-Plan.md H6): `dotnet build -t:DeviceTest` (`common/build/reload.targets`) builds the reload image and runs the gate, `common/tools/qemu/DeviceLoop.cs`, through the QEMU runner (`--loop=CLIENT --loops=N`):
  - `osnet-remote test` runs `Loops` times (3), and each run must pass and be confirmed;
  - then `test --trial=60 -- tests=ee.app_context_data app.OsNet.Tests.Answer=41` must exit 1, name the test and its assertion, and leave the boot unconfirmed;
  - then the machine's own image must answer again (`wait --new-boot`), with no `reload:` keys in `config reload`;
  - a Markdown table of each run's phases is printed.
  The target is `-p:Device=HOST[:PORT]` or `$OSNET_DEVICE`, and the runner then boots nothing (`--target=`). Without one, the tier builds the device ISO and boots the device-like machine with resets that reboot it (`QemuMachine.Reboots`, now honoured by `--device`, so an expired trial brings the ISO back as the stick would), waits for `admin: listening` on its screen, and drives it through a forwarded port. The tier is opt-in and in no gate (OS-Plan.md §7): five minutes in QEMU, and it needs the device-like machine's 24 GiB.

**The loop's shape.** Build with `dotnet build -t:ReloadImages`, then run `osnet-remote test`: one command for the build and one for upload, reload with a mark, wait, suites, verdict, and confirm or leave on trial. The tier does both, unattended. Engineering-Notes.md, "The device loop", has the steps for QEMU and for the device.

**Measured** (the tier, KVM on the development machine, the device-like machine: UEFI, 16 CPUs, 24 GiB, the RAM disk as `/disk`; 164 tests in each suites run, 16 of 16 CPUs online after every reload). The first run of each tier sends the whole image to a stick-fresh RAM disk, and the later ones send nothing:

| Tier run | Run | Upload | Stage | Stop to new kernel entry | Entry to the verdict | Verdict read, confirm | Total |
|---|---|---|---|---|---|---|---|
| 1 | 1 | 1.85 s (223 files, 52.2 MiB) | 3.40 s | 0.94 s | 66.2 s | 0.02 s, 0.01 s | 72.6 s |
| 1 | 2 | 0.02 s (0 files) | 3.36 s | 1.06 s | 62.6 s | 0.02 s, 0.01 s | 67.2 s |
| 1 | 3 | 0.02 s (0 files) | 3.36 s | 0.99 s | 65.0 s | 0.02 s, 0.01 s | 69.5 s |
| 2 | 1 | 1.99 s (224 files, 52.4 MiB) | 3.57 s | (75.0 s stop to answer) | 73.9 s | 0.02 s, 0.01 s | 80.7 s |
| 2 | 2 | 0.02 s (0 files) | 3.52 s | (71.8 s stop to answer) | 70.4 s | 0.03 s, 0.01 s | 75.5 s |
| 2 | 3 | 0.02 s (0 files) | 3.59 s | (81.5 s stop to answer) | 79.9 s | 0.03 s, 0.01 s | 85.4 s |
| 3 | 1 | 2.14 s (224 files, 52.4 MiB) | 3.72 s | 1.22 s | 83.7 s | 0.04 s, 0.01 s | 91.4 s |
| 3 | 2 | 0.03 s (0 files) | 4.18 s | 1.47 s | 76.8 s | 0.03 s, 0.01 s | 83.0 s |
| 3 | 3 | 0.03 s (0 files) | 4.21 s | 1.49 s | 85.0 s | 0.02 s, 0.01 s | 90.8 s |

- Tier runs 2 and 3 were consecutive, after a rebase that added a file to the image (E41). Each tier run took 5 to 6 minutes, build excluded. In every tier run, the failing run exited 1 with `ee.app_context_data`'s assertion (`expected 0x…2a, actual 0x…29`) in 5 to 6 s, reload included (that boot's suites take 0.8 s). The machine's own image answered again 70 to 76 s after the failing run ended: the rest of its 60 s trial, then OVMF, Limine's 5 s menu and the boot.
- The loop is the suites' time plus about 5 s of reload: 63 to 85 s of suites, depending on the development machine's load (other agents' QEMU runs shared it). Upload, stage, the stop, the host's start after the verdict, the read and the confirm add 5 to 7 s together.
- **Stage takes 3.4 to 4.2 s here, against 0.7 to 1.0 s on A4's normal machine.** It is the machine checking the sums of 224 files and 52 MiB on the RAM disk, and staging them. Not chased. On the device it is part of what is to be measured.
- **The split at the new kernel's entry is approximate.** The client places the entry by `/status`'s `uptimeMs`. In tier run 2 that put the entry 5 s after the stop and the first answer 4 s before the verdict, which cannot be, while the verdict's own time counts from kernel entry by the TSC. The table therefore gives that run's stop-to-answer time instead. The suites' entry-to-verdict time is the one to trust.
- From a finished build, an agent's change is judged on the device-like machine in 67 to 91 s, of which the suites are all but 5 to 7 s. On the device, the reload's share replaces a stick rewrite, a walk and 17 s of firmware and Limine (§2), and the suites' share is to be measured (Tech-Debt S95).

### A1–A5 on the device (2026-12-02)

The stick was written from `6d33da7` (`build/osnet-device.iso`, default entry) and everything below was driven from the development machine over the LAN with `osnet-remote` and `curl`. Nobody touched the machine.

**The admin service and the client (A1–A3).**
- `status`: 16 CPUs, the RTL8125's DHCP address, `admin` running about 1 s after the host; `admin: listening on port 8081 (111 ms after its start, 899 ms after boot)` on a reloaded boot. The memory line reads 14.7 GiB used of 23.5 GiB: that is the GC heap's reservation at boot (`memory: GC heap 14716 MiB`, mapped in 661 ms), not use.
- The page comes back at `/` for `Accept: text/html`; `exec` runs commands and returns their output; the errors-only log was empty on a healthy boot.
- `put` of 16 MiB of random data, SHA-256 checked: 41.5 MiB/s the first time, 93.7 MiB/s the second, onto a `/disk` holding only the stick's files.
- The app swap: `osnet-remote run` of `SwapApp`, then of `SwapAppChanged`, on one boot: each printed its own build's line and exited 0, in 0.30 s and 0.13 s from the command to the client's verdict.
- `exec reboot` reset the machine and the stick's image answered again with a new boot ID 26 s after the command (firmware, Limine's menu and the boot). Which of the reset paths fired is not known: the log went with the reset (A6).

**Reload (A3+A4).** `osnet-remote reload` of the run image (224 files, 52.4 MiB), twice:

| | Upload | Stage | Stop to new kernel entry | Entry to the admin service answering | Total |
|---|---|---|---|---|---|
| First reload, from the stick's boot | 27.76 s (1.9 MiB/s) | 3.44 s | 0.87 s | 6.85 s | 39.0 s |
| `--all`, after the device loop | 25.42 s (2.1 MiB/s) | 3.38 s | 0.88 s | 6.73 s | 36.5 s |

- The new kernel enters under a second after the stop. The admin service listens 0.9 s after the host starts; the rest of the 6.8 s is the RTL8125's link negotiating again after its reset (`link up, 1000 Mb/s`) and DHCP's INIT-REBOOT. Keeping the PHY's link across a reload, resetting only the MAC, would save most of it; not tried.
- **The upload is the slow part, and it was taken to be `/disk`, not the network.** The image goes into the stick's 128 MiB FAT32 `/disk`, which holds the image beside the stick's own files; single puts slowed as it filled (212 KB in 0.65 s, 12.9 MiB at 1.6 MiB/s, against 16 MiB in 0.17 s on the emptier disk), and a second 12.9 MiB copy failed with `No space left on device`. Tech-Debt S97. An unchanged image sends nothing (0.01 s), so the loop pays this only when the image changes. The device-like machine, filled the same way, does not slow, and its `/disk` takes 2 ms of the whole upload ("S97" below), so which side the device's time is on is still to be measured there.

**The device loop (A5).** `OSNET_DEVICE=… dotnet build -t:DeviceTest`, unattended, passed:

| Run | Upload | Stage | Stop to entry | Entry to the verdict | CPUs | Confirm | Total |
|---|---|---|---|---|---|---|---|
| 1 | 0.01 s (0 of 224 files) | 3.35 s | 0.99 s | 79.6 s (167 passed) | 16 of 16 | 0.01 s | 90.45 s |
| 2 | 0.01 s (0 of 224 files) | 3.38 s | 1.10 s | 73.2 s (167 passed) | 16 of 16 | 0.01 s | 84.05 s |
| 3 | 0.01 s (0 of 224 files) | 3.37 s | 1.19 s | 76.3 s (167 passed) | 16 of 16 | 0.01 s | 87.24 s |

- The run that fails on purpose (`ee.app_context_data` with `Answer=41`, 60 s trial) exited 1 with the test named in 11.7 s, was left unconfirmed, and the stick's image answered again 78.9 s after the run ended: the trial's remaining 53 s, then the reset through firmware and Limine. So a reset on trial works on the device.
- Seven reloads on one stick boot in all, each with xHCI and the RTL8125 quieted, reset and started again: every one got its DHCP lease back and served HTTP (Tech-Debt S96 closed).
- An agent's change is judged on the device in 84 to 90 s from a finished build; the suites are all but about 11 s of it. Against a stick rewrite, a walk and 64 s of firmware and Limine per boot (`kernel entered 63750 ms after reset` on this boot), that is the development loop Hardware-Plan.md H6 asked for.
- `kernel entered N ms after reset` keeps counting from the firmware's reset across reloads (93874, 184334, 268336 ms in the three runs), since the TSC is not reset; it reads as the time since power-on, not since this nucleus's start.
- Not checked: the screen and the keyboard after a reload (Tech-Debt S95), and the page in a browser on the development machine (S93).

### S97: writing to a filled `/disk` (2026-12-02)

The device's slow upload (above) was taken up as Tech-Debt S97. Reproduced on the development machine with the stick's data disk (`build/osnet-disk.img` of `6d33da7`: 128 MiB, 512-byte clusters, 47 MiB in 197 files) filled as the device's was: the reload image (225 files, 52.4 MiB) put into `/disk/reload/run`, then put again over itself (as `reload --all` does), then single puts (0.6 MiB, then 12.9 MiB copies and 16 MiB until the disk is full). Each put goes as `PUT /files` writes it: a `.part` file written 256 KiB at a time, then renamed over the name.

**Where the time went.** Replaying that sequence through `FatFileSystem` on stock .NET over the same image, counting device requests: the first upload made 159,219 requests, 117,197 of them reads of FAT sectors, for 2,453 data writes; the second, 299,817. The driver kept one FAT sector cached, so each step along a directory's chain, whose clusters lie scattered among the files written between them, read another FAT sector (and wrote the dirty one back to both copies first); a directory was read whole from the disk at every lookup, short-name check and slot search, and its chain walked again for every write's entry update. The cost per file grows with the size of its directory and with how scattered it is, so with the disk's fill: a unit test with 60 files of 20 KB in one directory on a volume three-quarters full measured 45 requests for the first file and 600 for the last. Freeing a file (a rename over it) also moved the free-cluster search back to the freed clusters, and a mount started it at cluster 2, so the first allocation read the FAT of every used cluster (493 requests for a first small file on that volume).

**The fix** (`3-system/io/storage/OsNet.Storage`): the FAT's sectors are cached for the volume's life, each read once (at most the FAT's size: 1 MiB at 512-byte clusters on 128 MiB, 256 KiB at 2 KiB clusters on 256 MiB), and the changed ones written to every copy before the directory entry that uses them, as before; directories' bytes are cached and written through; the free-cluster search starts where FAT32's FSInfo says and only moves forward, as FSInfo's hint and Linux's vfat do. The replay now makes 6,777 requests for the first upload and 7,939 for the second; the unit test's files take 26 to 52 each. `PUT /files` answers `writeMilliseconds`, the part of its time spent in the file system, and `osnet-remote` prints it (`… ms of it writing /disk` per `put`, and its sum on `reload`'s `upload:` line).

**Measured** (KVM; the run and device ISOs of `6d33da7` against this build's; `osnet-remote put` of the image directory, total time):

| Machine, disk | Upload (225 files, 52.4 MiB) | Again, over itself | 16 MiB put | 12.9 MiB copies until full |
|---|---|---|---|---|
| Device-like, RAM disk, before | 1.69 s (31 MiB/s), 6 ms a file (median) | 1.62 s | 83–125 ms | the third: `No space left on device` |
| Device-like, RAM disk, after (256 MiB) | 1.67 s, 6 ms a file; 2 ms of it writing `/disk` | 1.61 s | 96–115 ms | all three and the 16 MiB fit |
| Normal (4 CPUs, 2 GiB), virtio disk, before | 5.53 s (9.5 MiB/s), 22 ms a file | 9.80 s (5.3 MiB/s), 43 ms a file | 210–218 ms | the third: `No space left on device` |
| Normal, virtio, after, 128 MiB and 512-byte clusters | 1.31 s, 4 ms a file; 0.19 s writing | 1.37 s | 129–146 ms | the third: `No space left on device` |
| Normal, virtio, after (256 MiB, 2 KiB clusters) | 1.18 s (44 MiB/s), 4 ms a file; 0.07 s writing | 1.33 s (39 MiB/s) | 103–128 ms | all fit |

- **The slowdown with fill is the FAT driver's, and it shows where a request costs something.** On the virtio disk the upload went from 9.5 to 44 MiB/s and the upload over a filled disk from 5.3 to 39 MiB/s; the per-file time no longer grows with fill. On the RAM disk a request is a memory copy, so the old driver's 159,219 requests cost the device-like machine no measurable time either way: there the 6 ms a file are HTTP, hashing and the log line, not `/disk`.
- **Why the device was slow is not known.** It took 27.76 s for the same upload onto the same RAM disk, about 120 ms a file against the device-like machine's 6 ms, while its 16 MiB put ran at the device-like machine's speed and its stage, which reads all 52 MiB back from the RAM disk, took the same 3.4 s. For the old driver's requests to cost 26 s, a request on the device's RAM disk would have to take about 165 µs against well under 1 µs here, which nothing found explains; the difference between the machines that remains is the network (a real Linux peer over the LAN against QEMU's slirp). It was the network, though not the device's side of it: "S97 on the device" below.
- **The data disk is 256 MiB** (`DataDisk`, `mkfs.fat -s 4`): 47 MiB of the stick's files, the 52 MiB reload image, the `.part` of its largest file (16.7 MiB) beside the old copy, the code cache and uploads did not fit in 128 MiB, which ran out on the third 12.9 MiB copy here and the second on the device. Its 2 KiB clusters are the largest FAT32 allows at that size (4 KiB would leave fewer than 65,525 clusters). It costs 256 MiB of RAM only where it is a RAM disk, the device ISOs: 1% of the device's and the device-like machine's 24 GiB; the other machines attach it as a virtio disk under QEMU's snapshot, and the reload tier's disk was already 256 MiB. The device ISO stays 80 MB, the added space being zeros.

### A6: surviving failures, the QEMU part (2026-12-01; owed on the device, Tech-Debt S98)

**The boot record** (`1-boot/common/diagnostics/BootRecord.cs`, its format in `BootRecordFormat.cs` with unit tests). Every boot keeps its log's newest 256 KiB in a fixed physical window as well as in the history, from kernel entry on: a header page, then two 256 KiB slots, this boot logging into the one the previous boot did not use, so the previous boot's tail stays intact for the whole boot (516 KiB in all). The header holds a magic, a version, the boot's ID (RDRAND mixed with the TSC), its `reload.boot`, which slot, and a sum over those; the log's end is written there with every byte. When the boot fails (a panic, the watchdog, an expired trial) or ends cleanly (`reboot`, `poweroff`, a reload), the record is sealed once: how it ended, the cause, where the failure's report starts in the log, the uptime, and a sum seeded with the boot ID over those and the text; then the CPU writes its caches back (WBINVD), and `Machine` does again before a reset. The sum covers all but 4 KiB of the slot, so the reset's own lines after the seal do not break it.

The next boot checks the header (magic, version, the slots' size, its sum), and the seal's sum where there is one, then logs one line, e.g. `previous boot: boot 0x… (reload 1): failed: watchdog after 13425 ms, checksum ok: watchdog: cpu 1 has taken no timer interrupt for 10048 ms` (the cause's first line is read back from the text), and serves the boot's text, cleaned of bytes no log line holds, as `/system/previous-boot.log`, a file the nucleus adds to the modules, where A4's reload already puts it, so `osnet-remote log --previous` reads it too; a reload's own hand-over wins. A boot reset by something no code in it saw (a reset from outside, a hang only the FCH watchdog could catch) leaves the header running: the next boot still serves its tail, as `reset while running, with no record of why …, its log unchecked`. No record is normal: a cold start, or memory the firmware or the bootloader overwrote.

**Where the record lives (decided).** A fixed physical address, **64 MiB** (`bootrecord=ADDRESS` moves it, `bootrecord=off` drops it), used only when the bootloader's memory map has the whole window in one usable entry, and taken out of the frame allocator before it starts (the frame bitmap is placed around it). Why:
- The next boot must find it before anything allocates, with nothing to go on but the memory map: a fixed address needs no search and no pointer kept anywhere. Scanning all RAM for a magic would cost about half a second on the device's 24 GiB; keeping a pointer elsewhere (CMOS bytes, an EFI variable) would need firmware state this project does not otherwise touch.
- Limine allocates top-down from the highest usable memory under 4 GiB (its modules and the decompressed data disk: hundreds of MiB down from there); firmware takes low memory (the BIOS areas; OVMF decompresses its volumes below about 32 MiB) and the top of low memory. 64 MiB sits between them on any machine of 512 MiB or more.
- The memory map is checked, not assumed: if the device's firmware reserves that range, the boot logs `boot record: none, … is not in one usable memory-map entry` and runs on; the stick's entry can then move it with `bootrecord=`.
- A reloaded boot finds the window usable (the handover's memory map frees everything the old nucleus held), and nothing the old nucleus handed over can lie in it, since its frames never came from the allocator.

The log's history itself (4 MiB since A2) stays on the native heap: the record keeps only its tail, written alongside, one more store per logged byte. Keeping the whole history in the window would have pinned 8 MiB at a fixed address, sized before the allocator knows the machine's memory.

**The software watchdog** (`1-boot/common/diagnostics/Watchdog.cs`; §3.6, layer 4).
- While it is on, no CPU's one-shot timer is set beyond the next whole second, so every CPU, idle ones included, takes a timer interrupt at least once a second and records the TSC. The first CPU to find the check due (each second) looks at every CPU's last interrupt and at the host's last feed, and at the trial's deadline too, so an expired trial resets even when no thread can run (the trial's own thread stays, for boots without the watchdog).
- The host feeds it from a thread of its own (`NucleusLifetime`, `OsNetHost_WatchdogFeed`, every second, through the host's stop until it has stopped). The host is watched from its first feed until `SystemHost.Run` returns, so a host that ends, as the suites' test hosts do, is not taken for a stuck one. The first feed returns 0 when the watchdog is off, and no thread is started.
- A CPU without a timer interrupt for the timeout, or a host without a feed, is logged (`watchdog: cpu N has taken no timer interrupt for … ms`, `watchdog: the host has not fed the watchdog for … ms`); then the NMI hang dump runs from the checking CPU's handler (every CPU's interrupted state and every thread), the record is sealed and the machine resets.
- **On** for every reloaded boot on trial, for its whole run (a hang after `confirm` still resets into the stick), with a 10 s timeout; on any boot with `watchdog=SECONDS`; off with `watchdog=off`. **Off by default on the stick's own boots** (decided): there a reset brings back the same image, and until the device shows that its RAM survives, a hang left on the screen tells a person more than a reset that loses it. With the watchdog on, a panic resets too, after 5 s on the screen, as on trial.
- What it cannot catch: every CPU stuck with interrupts off, and the new nucleus's first moments before its timers run (from the jump to `watchdog: on`, about 100 ms in QEMU). Both are the FCH watchdog's (below).
- Test switches: `hang=cpu` (a thread disables interrupts and spins, 3 s after boot) and `hang=host` (the host's feeding thread blocks on its third feed).

**The tier** (`dotnet build -t:ReloadTest`; `Reload.Survival`, alone as `system-test ISO --reload=a6`). After A4's reloads: an unconfirmed trial, a panic on trial, `hang=cpu` and `hang=host` on trial (600 s, so the watchdog fires and not the trial), each resetting into the ISO, whose boot must serve the failed boot's log with the right cause, `checksum ok` and the cause's line (`reload: trial expired`, `os.net: PANIC: unhandled …`, `watchdog: cpu …` with the NMI dump in the text, `watchdog: the host …`); then QEMU's `system_reset` from the monitor, after which the next boot must serve the ISO boot's log as reset while running, with the tier's last command in it. The kernel suites passed in all three reloads with the watchdog on, its 1 s timer interrupts included. The whole tier took 7 min 34 s (one run, KVM).

**Measured** (the tier, SeaBIOS, 4 CPUs, 3 GiB, KVM; one run):

| Hang | From the hang to the reset (guest's TSC) | Reset to the ISO's kernel entry | Reset to the ISO's shell |
|---|---|---|---|
| `hang=cpu`: cpu 1 spinning with interrupts off | 10048 ms (`cpu 1 has taken no timer interrupt for 10048 ms`; the host stalled too, its feeding thread behind cpu 1) | 2.0 s | 2.4 s |
| `hang=host`: the feeding thread blocked | 10839 ms since its last feed | 2.0 s | 2.4 s |

- A hang is caught 10 to 11 s after it begins: the timeout plus up to one check period. The runner's clock saw the `hang=cpu` line 2 s late, since a line logged with interrupts off waits for another CPU to drain the serial ring; the guest's own times are the measure.
- **Does QEMU keep RAM across a reset?** Under SeaBIOS (the tier), yes, every time: the record was found and its sum checked after the trial's reset, the panic's, both watchdog resets and `system_reset`. QEMU does not clear guest RAM on a reset, and neither SeaBIOS nor Limine touched 64 MiB. Under OVMF too (`system-test build/osnet-reload.iso --reload=a6 --uefi`, by hand, one run, all passed): every record was found with `checksum ok`, and after `system_reset` the unsealed one; OVMF does not touch 64 MiB either. Under OVMF the same hangs were caught in 10050 and 10842 ms; its reset to the ISO's kernel entry took 5.8 s and to the shell 6.3 s, against SeaBIOS's 2.0 and 2.5 s. So QEMU answers the question yes with both firmwares; the device's own firmware is the one still to ask (S98).
- Every reloaded boot found its predecessor's record `ended: reload … checksum ok` and left the file to the reload's hand-over.

**The FCH hardware watchdog (researched; a read-only report built, never run).** GPU-Device-Plan.md makes it a prerequisite for starting GPU engines on the device (its §4.3, stage R6): a GPU that wedges the memory fabric stops every CPU, and only the FCH can then reset. Sources: AMD's public register reference for the same FCH family (BKDG #50742, Family 15h models 60h–6Fh; the Family 19h model 74h/75h PPR for Phoenix and Hawk Point is not public), with coreboot, AMD's openSIL and Linux's `sp5100_tco` read for behaviour only.

*The register interface.* Everything is reached through the FCH's ACPI MMIO region at 0xFED80000 (decoded while PMx04[1] `MmioEn` is set), never through the index ports 0xCD6/0xCD7, which newer FCHs may not decode. PM registers are at +0x300, the watchdog's at +0xB00; the watchdog's are also at 0xFEB00000 while PMx00[7] is set. All are 32-bit, uncached.

| Register | Address | Bits that matter |
|---|---|---|
| PMx00 `DecodeEn` | 0xFED80300 | 7 `WatchdogTmrEn`: decodes 0xFEB00000 and, from Family 17h, turns the watchdog's hardware on (0 after reset); 25:24 resolution: 0 = 32 µs, 1 = 10 ms, 2 = 100 ms, 3 = 1 s (3 after reset); 27:26 must be 0 (enabled) |
| PMx04 | 0xFED80304 | 1 `MmioEn`: the ACPI MMIO region is decoded |
| PMx10 | 0xFED80310 | 1 `ToggleAllPwrGoodOnCf9`: a 0xCF9 reset drops every power-good, a cold reset |
| PMxBE | 0xFED803BE (a byte) | 7 `RstToCpuPwrGdEn`: every reset toggles the CPU's power-good, the watchdog's included |
| PMxC0 | 0xFED803C0 | why the last reset happened, write 1 to clear: 16 the reset pin, 18/19/20 a 0xCF9 write of 4/6/0xE, 24 the boot-fail timer, 25 the watchdog, 29 a failed warm-reset handshake with the SMU; some bits are never cleared by hardware, so a reader clears them each boot |
| PMxC4 | 0xFED803C4 | 1 `MemRstDisable`: whether the DRAM reset line is driven during a reset |
| WDTx00 control | 0xFED80B00 | 0 run (1) or stop; 1 fired, kept until a power cycle, write 1 to clear; 2 action: 0 reset, 1 power off; 3 disabled, read-only, 1 after reset until the hardware is turned on; 7 trigger: write 1 to reload the count (reads 0; no effect while stopped) |
| WDTx04 count | 0xFED80B04 | 15:0 the count in units of the resolution, taken at the next trigger; reads the time left. 0xFFFF at 1 s is 18 h |

It is the layout of Microsoft's old WDRT table. Starting it takes two writes, run and then trigger (one write with both does not start the count); feeding it is writing the trigger bit; stopping it is clearing run.

*What firmware does with it.* Consumer boards often leave it off: PMx00[7] clear, or WDTx00[3] stuck at 1 (fused or locked off). Linux's `sp5100_tco` takes its `efch_mmio` path for this SMBus function (1022:790B) from revision 0x51: it sets PMx00[7] when clear and reads it back, clears PMx00[27:26], sets 1 s resolution, and gives up with "Watchdog hardware is disabled" when WDTx00[3] stays set; reports of that are common on Ryzen machines, and others work. No AMD consumer firmware was found shipping ACPI's WDAT or WDRT, so the registers must be probed.

*The reset it causes, and RAM.* coreboot sets PMx10[1] on Phoenix-class parts and says they do not support a warm reset, so every 0xCF9 reset there is effectively cold; whether the device's AMI firmware sets it, whether PMxBE[7] makes the watchdog's reset cold too, and whether DRAM keeps its contents through either are unknown. A watchdog reset comes without warning, so cache lines not yet written back are lost (Linux's ramoops maps its area write-combining for this), and TSME, if firmware turns it on, makes memory read back as noise after any reset.

*How the device answers it* (`1-boot/devices/capabilities/AmdFch.cs`, never run: QEMU's q35 has an Intel ICH9, so the report stays silent there). Every boot on a machine with the SMBus function 1022:790B now logs, read-only:
- `fch: SMBus 1022:790b revision R; PMx00 … PMx04 … PMx10 … PMxBC … PMxC4 …` (PMxBE is bits 23:16 of PMxBC);
- `fch: last reset (PMxC0 …): the reset pin | 0xcf9=6 (reset) | 0xcf9=0xe (full reset) | the watchdog | …`: which way the previous boot's reset went, the question the device's `reboot` and expired trials left open (A1–A5 on the device, above);
- `fch: watchdog WDTx00 … WDTx04 …; PMx00[7] set|clear, disabled (WDTx00[3])|usable, stopped|running, action reset|power-off`.

With `fch=probe` it also sets PMx00[7] for the reading when firmware left it clear, then puts PMx00 back, and clears PMxC0, so the next boot reports only its own reset. The steps on the device, with the stick's image built from this stage:
1. Boot the stick and read the `fch:` lines (`osnet-remote log`); then `reboot` and read them again, with `previous boot:` (does the record survive a 0xCF9 reset, and which bit PMxC0 shows).
2. Boot once with `fch=probe` (`reload` of the run image with the word, or a stick entry): `usable` with PMx00[7] set means the watchdog can be built; `disabled` means firmware locked it, and the setup menu is the next place to look.
3. Press the reset button and check PMxC0 bit 16 and `previous boot:` again; then a power cycle (expect no record).
4. Note the setup menu's watchdog, TSME and "power on after AC loss" settings.

*The driver, once step 2 says usable* (built as "A6 on the device" below describes; this was the plan for it). 1 s resolution, reset action, MMIO only. Armed by the old nucleus before a reload's jump with a timeout beyond the new nucleus's start (about 30 s), so it covers the moments before the software watchdog runs; then fed from the software watchdog's check each second, only while every CPU and the host pass, so it fires exactly when the software watchdog cannot; stopped by a clean `reboot` or `poweroff`; its fired bit and PMxC0 bit 25 reported as the previous boot's cause. If the device's reset turns out cold and RAM is lost, the record cannot survive it, and the watchdog still brings the machine back: the stick's own log then says only that the watchdog fired.

**Owed on the device (S98).** The device already resets on `exec reboot` and on an expired trial (A1–A5 on the device, above), but which of `Machine.Reboot`'s ways took effect is not known, because each attempt's log line went with the reset; a stick image with this stage shows it after the next boot as `previous boot: … ended: reboot` with the record's text, if RAM survives. Whether its firmware keeps RAM across `reboot`, an expired trial, the watchdog's reset and the reset button, and whether 64 MiB is usable there; the `fch:` readings and steps above, then the FCH driver; power control for a dead machine (a switchable outlet and the firmware's "power on after AC loss" setting, the user's decision).

### R0: the screen (GPU-Device-Plan.md, 2026-12-02; owed on the device, Tech-Debt S93 and S95)

The admin service gained `GET /screen[?scale=N]`, what the display shows as a PNG, and the client `osnet-remote screen [--scale=N] [LOCAL]` (Engineering-Notes.md, "The admin service"). The pixels are the memory being scanned out, read through a new host contract, `IScreenCapture`, which every app's container gets beside `IShell` and `ILogHistory`; the design, its costs and its tests are in [GPU-Device-Plan.md](../3-system/graphics/GPU-Device-Plan.md) §10. On the device-like machine (`KernelDevice`'s `AdminCheck`) a capture of the 2560×1440 framebuffer equals QEMU's screendump of the same moment pixel for pixel, read in 15 ms and encoded in 43 ms (161 KiB). It is the remote half of the screen checks this plan left to a person: §9's "Not checked: the screen … after a reload". It was not run on the device: the device did not answer during the stage.

On the device since (GPU-Device-Plan.md §10, "R1 on the device" and "R1 completed on the device"): `/screen` showed each reloaded boot's console, and on 2026-12-02 the probe's reading of the display engine answered the screen half of "after a reload": on two reloaded boots in a row, pipe 0 scanned out the framebuffer the reloaded console draws into, and its timing generator's frame counter kept counting across the reload. A capture's read takes 14.5 to 34 ms there since streaming loads are staged through a small buffer (it took 1.6 to 1.8 s before; Tech-Debt S104, fixed). The keyboard half is still Tech-Debt S95's.

### A6 on the device: the FCH watchdog's driver (2026-12-02)

**The policy (decided): the FCH hardware watchdog runs exactly while the software watchdog runs.** That is every reloaded boot on trial, for its whole run, and any boot with `watchdog=SECONDS`; the stick's own boots run neither by default (§8). Why not always on for every boot on the device, fed from the nucleus's timer:
- It is the software watchdog's backstop, not a second policy. The software watchdog's passing check feeds it, so "healthy" means the same thing for both: every CPU takes its timer interrupt and the host feeds. The hardware one then fires only where the software one cannot: every CPU stuck with interrupts off, or a stalled memory fabric (GPU-Device-Plan.md §4.3). A feed from the timer alone would reset on a total hang but leave a hung host to the software watchdog anyway, and on the stick's boots, where the software one is off, a hang should stay on the screen for a person until the device's answers decide otherwise (§8).
- Risky runs already go through `reload --trial` (GPU-Device-Plan.md §4.3 makes that the rule for GPU bring-up), so they are covered with no new switch; `watchdog=SECONDS` covers any other boot, the stick's entry included, should the user turn it on there.
- "Only on trial" would have dropped `watchdog=`, the switch the stick's entry would use.

**The driver** (`1-boot/devices/capabilities/AmdFch.cs`, its values in `FchWatchdogBits.cs`; the policy in `1-boot/common/diagnostics/WatchdogPolicy.cs`, both with unit tests in `1-boot/common/tests/unit/WatchdogTests.cs`). MMIO only, through the ACPI MMIO region (PMx04[1] must be set), 1 s resolution, reset action:
- **Arming** (`watchdog: on`): PMx00 byte 0 gets `WatchdogTmrEn` (bit 7), byte 3 the 1 s resolution with the disable bits 27:26 clear, written as bytes as Linux's `sp5100_tco` does; then WDTx00 is read: still `disabled` (bit 3) means firmware locked it, PMx00 is put back and the boot logs `fch: hardware watchdog not armed: disabled by firmware`. Otherwise stopped with the reset action and the fired bit cleared (it was reported first), the count written to WDTx04, then run and trigger as two writes, and `fch: hardware watchdog armed: N s without a feed resets the machine (WDTx00 …, WDTx04 … s left)`, the count read back. Nothing else is written: never PMx10, PMxBE or PMxC4 (the reset type), never the power-off action.
- **The timeout** is the software watchdog's plus 20 s (30 s by default): the software watchdog fires after its 10 s and then needs time for the NMI dump of every CPU onto the screen, the seal and the reset paths before the hardware one would cut it short. `fch.watchdog=SECONDS` sets it instead, `fch.watchdog=off` never arms it.
- **Feeding:** the software watchdog's check, once a second on whichever CPU finds it due, writes the trigger bit when every CPU and the host pass; a check that finds a stall does not feed, so if the software watchdog's own reset hangs, the hardware one still resets.
- **Across a reload:** before the jump, with interrupts about to go off, the old nucleus gives the new one 60 s (`fch: hardware watchdog handed over`) when the new command line will run a watchdog (`WatchdogPolicy.SoftwareSeconds`, the nucleus's first-value rule), or stops it when it will not. That covers the new nucleus from its entry to its own `watchdog: on`, the gap the software watchdog cannot cover. A reloaded image without this driver, on a watched boot, is therefore reset after 60 s.
- **Ending:** `reboot` (and with it the resets of a trial, a panic and the software watchdog) and `poweroff` stop it and put PMx00 back as the boot found it; a boot that runs no watchdog stops one it finds running (`fch: hardware watchdog stopped with N s left: this boot runs no watchdog`). Leaving it running into `reboot` would back up the reset ways, but the triple fault at their end always resets, and if a reset does not stop the FCH watchdog, the next boot, the stick's own, would be reset by it again and again: whether one does is a measurement below, and only the watchdog's own reset is left to answer it.
- **The report** at boot gains a memory-encryption line: SME's CPUID bit, SYSCFG (MSR 0xC0010010, bit 23), and TSME from the PSP's capability register (1022:15C7, BAR 2 + 0x109FC, bit 13, as Linux's ccp driver reads it).

**Test switches for the device.** `hang=all` (every CPU stops with interrupts off in its next timer interrupt, after one line each, 3 s after boot: a hang only the hardware watchdog ends); `reboot.via=cf9` and `reboot.via=triple` (`Machine.Reboot` starts at 0xCF9, or goes straight to a triple fault, to tell the reset paths apart); `memmap` (every memory-map entry with its Limine type). A reload from a nucleus that kept no record (the stick's, older than A6) hands over its own `previous-boot.log`, so the record found in memory is now served beside it as `/system/boot-record.log` instead of being dropped.

**The software watchdog names the stuck CPU.** The tier's `hang=cpu` failed once in this stage's runs: the host's feeding thread was queued on the stuck CPU, the host's 10 s ran out 0.84 s before the CPU's, and the watchdog named only the host. It now names every CPU that has missed two beats, so the record's cause line is the stuck CPU (`watchdog: cpu 1 has taken no timer interrupt for 9297 ms`).

**Checked in QEMU** (no AMD FCH there, so the driver stays silent): `dotnet build -t:ReloadTest`, `-t:Check`, `-t:KernelDevice` and `-t:Unit` pass.

**The device sequence.** The stick holds an image older than A6: its boots keep no record and arm nothing, and every reset lands on it. A record therefore has to survive the reset, the firmware, Limine and one boot of the stick before the next reload reads it. The window goes high in RAM (`bootrecord=ADDRESS`, near the top of the highest usable entry, which `memmap` shows): the stick's nucleus fills its GC heap from the lowest frames and takes its other frames from just above, and Limine allocates below 4 GiB, so the top of RAM is the last place a short stick boot writes. PMxC0 needs no such care: nothing clears it but `fch=probe`, so the reload after the stick's boot reads the cause of the reset before it. Each step below is one reload from the stick, read, then ended so the next step reads it:
1. `memmap fch=probe watchdog=off`: the `fch:` lines as firmware left them (and which reset path brought up the stick's current boot), TSME, the memory map; then `exec reboot`.
2. `bootrecord=HIGH watchdog=off`: PMxC0 says which way step 1's `reboot` went (the FADT's SMI port, 0xCF9, or a triple fault); `exec reboot` again.
3. `bootrecord=HIGH reboot.via=triple watchdog=off`: `previous boot: … ended: reboot` with `checksum ok` in `/system/boot-record.log` means RAM survived the SMI's reset and a stick boot; `exec reboot` takes the triple fault.
4. `bootrecord=HIGH hang=cpu` on a 600 s trial: step 3's record and PMxC0 answer for the triple fault; the software watchdog resets after about 10 s on 16 CPUs, the hardware one armed beside it (`fch: hardware watchdog armed` says whether firmware lets it run, and its count read back whether it counts).
5. `bootrecord=HIGH hang=host`, 600 s trial: step 4's record (`failed: watchdog … cpu N has taken no timer interrupt`).
6. `bootrecord=HIGH hang=all fch.watchdog=240`, 600 s trial: only the FCH watchdog can end this; time from the reload to the stick answering, against the hang's time in the record. The long timeout first: should its own reset not stop it, the stick's boot would be reset 240 s later, and the next reload, about two minutes after the reset, stops it in time.
7. `bootrecord=HIGH` with nothing else: step 6's record (the 16 `cpu N stopped` lines, whole or not, say whether other CPUs' cached lines survive a reset from outside), PMxC0 bit 25, WDTx00's fired bit, and whether the watchdog's own reset stopped it. Then `hang=all` with the default timeout (30 s), and its time.
8. A last reload reads step 7's, then the device is left on the stick (`exec reboot`, or the trial).

**On the device: not run that night.** The sequence was ready on 2026-12-02 from about 04:00, but the device did not answer: its address refused connections on 8081 and 8080 for over an hour, and no machine on the LAN served the admin service. It needed a person (a power cycle brings back the stick). Rewriting the stick with this stage's image (`dotnet build && dotnet build -t:DeviceIso`, then `build/osnet-device.iso` to the stick as it is, e.g. `sudo dd if=build/osnet-device.iso of=/dev/sdX bs=4M conv=fsync`) would make the sequence simpler: the stick's own boots would read each record and PMxC0 after every reset, at 64 MiB if `memmap` shows it usable, with no reload in between. The sequence's first step ran the next day; below.

### A6 on the device: step 1, then no return from `reboot` (2026-12-02, afternoon)

The device answered, on a boot another session had left: `reload 1` from the stick, on a 600 s trial, the FCH watchdog armed. Step 1's reload started from it rather than from the stick's own boot; that changes nothing it reads, since that nucleus was this stage's and stopped its FCH watchdog at the jump (`watchdog=off` on the new command line). The client was this checkout's (`d3fea71` and the report changes below), its `admin.dll` put first.

**Step 1** (`reload -- memmap fch=probe watchdog=off`, confirmed; 27.4 s, 30.1 MiB of the image sent). What the boot read:

| What | Reading | Meaning |
|---|---|---|
| Memory map | 32 entries, 24,423,160 KiB of RAM; 64 MiB lies in the usable entry 0x100000–0x9a7f000 (153 MiB); the highest usable entry is 0x41b304000–0x63e300000 (8.5 GiB) | S98 (2): the default window is usable here, and a high one fits at 0x63e000000 (3 MiB below that entry's end) |
| PMx10 | 0x1500056: bit 1 `ToggleAllPwrGoodOnCf9` set | firmware makes every 0xCF9 reset a cold one, as coreboot does on Phoenix |
| PMxBE (PMxBC 0xc0534002) | 0x53: bit 7 `RstToCpuPwrGdEn` clear | other resets do not toggle the CPU's power-good |
| PMxC4 | 0x208: bit 1 `MemRstDisable` clear | the DRAM reset line is driven during a reset |
| PMxC0 | 0x80800: bit 19, `0xcf9=6`, and bit 11 | the reset before the stick's boot was a 0xCF9 write of 6. R1's boots read 0x200800 (bit 21, an ACPI power-state transition: the power-on) |
| WDTx00, WDTx04 | before the probe, on the boot it reloaded from: 0x8 and 0x1e with PMx00[7] clear; with PMx00[7] set by `fch=probe`: 0x0 and 0x1d, `usable, stopped, action reset` | WDTx00[3] follows PMx00[7]: it is the watchdog switched off, not locked by firmware. WDTx04 kept 30, a count an earlier boot armed, across a reset and the stick's boot |
| Memory encryption | SME supported, SYSCFG 0x740000 (`MemEncryptionModeEn` clear); the PSP's BAR 2 is not decoded by firmware | TSME unknown from the register (S98 (4)) |

Two things follow for the readings. PMxC0 is not cumulative: a reset replaces its cause bits (16–31; bit 21 went, bit 19 came), and bit 11, which no public source names, stays. So a boot need not clear it to read its own reset, and `fch=probe` is no longer needed for the sequence. And the boot report's `disabled (WDTx00[3])` with PMx00[7] clear misled, as R1's session suspected: it now reads `off while PMx00[7] is clear (WDTx00[3])`, and `disabled` only with PMx00[7] set. The reset status is now decoded bit by bit, with the causes Linux's `s5_reset_reason_txt` names (an ACPI power-state transition, a CPU shutdown such as a triple fault, a sync flood, …) and `bit N` for the rest; this ran in step 1. `fch=probe` now writes PMx00's byte 0 only, as arming does and as Linux's `sp5100_tco` does, where step 1's ran with 32-bit writes of the whole register (never run since).

**Then `exec reboot`, and the device did not come back.** At 12:15:20 the confirmed boot (`reload.boot=2`) was rebooted through `Machine.Reboot`'s default path: the FADT's reset register (port 0xB2, value 0xBE, an SMI to firmware), then 0xCF9 (2, then 6), then the 8042's reset line (an 8042 answered on this boot), then a triple fault. Nothing was armed: the FCH watchdog had been stopped at the reload's jump (step 1 read it `stopped`), `watchdog=off` kept the software watchdog off, and the trial was confirmed. The device did not answer for the 16 minutes watched (to 12:31) and still not at 12:35. The LAN's gateway answered meanwhile; the device's address timed out or was refused in turn, which is what the container's pasta gives for a host that is not there (Engineering-Notes.md, "The network as an agent sees it"); no address in the /24 served the admin service. So the session stopped after step 1: a person must look at the screen (off, firmware, Limine's menu, or the stick's boot without network) and power-cycle it.
- What differs from the resets that came back: `exec reboot` from the stick's own boot came back in 26 s (A1–A5 on the device), and so did expired trials of this stage's reloaded boots, through the same `Machine.Reboot` (R1's session). This boot alone had run `fch=probe`, with its 32-bit writes of PMx00 (bytes 1 and 2 written back as read, where Linux writes only bytes 0 and 3) and its write of PMxC0 to clear it (which Linux makes every boot); and it rebooted from a shell command on a confirmed reloaded boot, not from a trial's expiry. Which of these matters, if any, is not known. The silence at 04:00 (above) looked the same from here, and what preceded it was not recorded.
- Not answered: S98 (1), (3), (4), (5), (7) and S84's reset path. The window's mapping stays as it is (write-back, with WBINVD before a reset) until a reset shows what survives.

**Next, after the power cycle** (the sequence above, adapted): drop `fch=probe` (not needed, see above); first a reload with `memmap watchdog=off` and `exec reboot` again. If the device comes back, the probe's writes were the likely cause, and the sequence goes on from step 2 without them; if not, `exec reboot` from a reloaded boot does not come back on this machine, and the next tries are `reboot.via=cf9` and `reboot.via=triple`, each read on the screen by a person. Until then the FCH watchdog's reset of a total hang is unverified and GPU-Device-Plan.md R6 waits (Tech-Debt S98).

### S97 on the device: the wire is clean, the losses are the development machine's (2026-12-02)

The upload stayed slow after the FAT fix: on the stick's boot (`6d33da7`), `curl -X PUT --data-binary` of 4 MiB of random data took 2.49 to 3.11 s (1.4 to 1.7 MiB/s, four runs) and of 16 MiB 11.0 s (the next 16 MiB puts ended in 500 after 4.4 to 4.8 s: the stick's 128 MiB disk was full), while downloads ran at 78 MB/s. To see the wire from the device's side, `net` now counts TCP's segments (out of order, duplicate, beyond the window, checksum errors, pauses of the sender, closed windows, retransmits) and the RTL8125's (the driver's ring and interrupt-status counters and the chip's own tally, dumped by DMA as `rge(4)` reads it); Engineering-Notes.md, "The network as an agent sees it", says how to read them. Measured on the device with this build reloaded, around four 4 MiB `curl` PUTs (9.4 s together, 1.5 to 2.1 MiB/s each):

| Where | What |
|---|---|
| The device's TCP | 11,732 data segments in (16 MiB in 1460-byte segments is 11,491, plus the requests), **0 out of order, 0 duplicate**, 0 checksum errors, 0 bytes beyond the window; 18,764 acks out |
| The RTL8125 (driver) | 11,759 frames, 0 errors, 0 runts, 0 too long; 0 rounds with `rx no descriptor` or `rx fifo overflow`; at most 11 of the 256 descriptors taken in one round |
| The RTL8125 (chip tally, since power-on, across the stick's slow uploads before the reload) | 379,846 frames received, **0 missed**, 0 receive errors, 0 alignment errors |
| The development machine's container (`nstat`, same four uploads) | 693 segments out (the container's MTU is 65520), **86 retransmitted, 41 retransmission timeouts**, 25 Reno recovery failures |

- **Nothing was lost between the development machine and os.net.** Had a frame been dropped on the wire, in the switch or in the NIC, the device would have seen the segments after it out of order and the resent one as a duplicate; it saw neither, and the chip missed nothing. So the sender that puts frames on the wire, the host's socket, never retransmitted, and the device's receive path (ring, refill, interrupts, the TCP receiver) is not the cause.
- **The losses the sender reacts to are inside the development machine.** The agents run in a rootless podman container whose network is pasta (Engineering-Notes.md): pasta ends the container's connection and writes its data to a host socket of its own, and when that socket cannot take a segment it drops it and sends a duplicate acknowledgment (passt's `tcp_data_from_tap`), so the container's TCP resends, mostly after a 200 ms timeout. The 41 timeouts, at least 8.2 s, are nearly all of the 9.4 s. This is what `ss -tin` showed before (cwnd 1 to 2, ssthresh 2, rto 0.2 to 0.4 s): the container's leg, not the wire. Downloads take the other direction through pasta, where nothing is dropped.
- **Not settled:** why pasta's socket toward the device fills, and why some runs did not (a 16 MiB put at 94 MiB/s earlier the same day). Its window toward the container is the device's window, at most 64 KiB here, since os.net does not scale windows. Two runs would tell: a `curl --limit-rate` upload, which stays near its limit if the stalls come from overrunning pasta, and the device's `pauses of the sender` counter (added after these numbers) around a slow upload, which should equal the container's timeouts. The device went silent before either ran (below).
- **A defect the counters found on the way, fixed:** a segment that began before the next expected byte and ran past it was dropped whole, where RFC 9293 takes its new part. It happens when a window probe's byte is taken and the sender then goes back over it, which os.net's own sender does when the window reopens: in the unit test that sends 1 MiB one way and 300 KiB back between two os.net stacks over a lossless cable, 552 segments arrived out of order behind such a dropped one and had to be resent; now none do (`NetworkTests.TcpTransfersBothWays` asserts it). Linux senders do not probe that way, so it did not touch the device's uploads.
- **The device went silent.** After the reload into this build (from the stick's `6d33da7`), the admin service's `/status` failed on every call with a `NullReferenceException` in System.Text.Json's property getter (`TypeCast.CheckCastClass`), while `exec`, `put` and `confirm` worked; a few minutes after the measurements the service stopped accepting connections, then the machine stopped answering ARP, and it had not come back an hour later. Its log went with it. Tech-Debt S103. Not reproduced on the device-like machine: the same build there, filled until `/disk` refused writes, then reloaded into a changed build with the admin service's code cache written by the old boot, answered `/status` and kept running.

### A7: recovery by default (2026-12-02)

Every layer below answers one question: what ends a boot that no one can reach, when no one is at the device and nothing can switch its power (§3.6). Each is shown firing in QEMU (`dotnet build -t:ReloadTest`, its A7 part alone with `-p:ReloadPart=a7`); the device part is at the end.

**1. The watchdogs on every device boot.** The device ISO's three entries end in `watchdog=10` (`common/build/image.targets`, after any `Cmdline`, so a `-p:Cmdline=watchdog=off` still wins: the nucleus takes a name's first value). The run image, which the device reloads into, does not carry it; instead a reload copies the boot's own `watchdog=` onto the new command line when neither the image's entry nor the reload's words name one (`KernelCommandLine.WithInheritedWatchdog`). So a guarded machine stays guarded however it is reloaded, `--no-trial` included, while the QEMU images and their tiers keep the watchdog off unless asked. A trial still turns it on by itself. The timeouts stay A6's, 10 s and 30 s. The software watchdog sees only a CPU that takes no timer interrupt and a host thread that is not scheduled, for ten seconds; the slow cases measured in A1–A5 are of another kind. ASP.NET's coldest start (no code cache, after a cache-refusing nucleus change) is under a second of compilation after kernel entry in QEMU. The device's suites ran 73–80 s on trial with the watchdog's one-second timer interrupts, and the device has run reloaded boots on trial with both watchdogs for many minutes (R1's six reloads, A6's step 1) without a false reset. A collection stops every CPU for tens of milliseconds (Tech-Debt R32), and the GC heap's mapping (661 ms on the device) happens before the watchdog starts.

**2. The reset backed by the hardware watchdog.** `Machine.Reboot`, and with it every reset the nucleus starts (`reboot`, an expired trial, a panic on a guarded boot, the software watchdog, the recovery reset below), now arms the hardware watchdog before its first reset way, with `WatchdogPolicy.ResetBackstopSeconds` (120 s; `reboot.backstop=SECONDS` for the tiers), where A6 stopped it. A reset way that hangs, such as an SMI handler that never returns (one suspect of §9's lost `reboot`), or a write that does nothing, then still ends in a hardware reset. Once armed this way the hardware watchdog is fed no more, and the software watchdog stands aside: its passing checks would feed the count, and its own reset with the hang dump would postpone the backstop and spoil the sealed record's checksum (both seen in the tier before this rule). `reboot.via=none` tries no way at all, for the tier. `poweroff` still stops it.

*The risk, weighed (Tech-Debt S98).* Whether any reset stops the FCH watchdog is unknown. If none does, the boot after a reset starts with a count already going. A boot of this nucleus handles that: its report reads the watchdog, and `Watchdog.Start` re-arms it (a guarded boot) or stops it (`watchdog=off`) a few seconds after kernel entry, well inside 120 s, since the device's firmware and Limine take 18 s (`kernel entered 18267 ms after reset` on the stick's boot). The stick (an image of about `513c96f`, older than A6) never feeds or stops it, so it would be reset 120 s after each reset that armed it, until an agent reloads a newer image or the watchdog's own reset clears it. 120 s is chosen for that case: the stick answers 26 s after a reset (A1–A5 on the device), and a reload that sends the whole image to the stick's fresh RAM disk takes about 35 s, so a nucleus that handles the watchdog starts about a minute after the reset, with a minute to spare for an agent's reaction and a slow upload (S97). Against that, a hung reset costs two minutes instead of a person's visit. Two readings suggest the risk is small, though neither settles it: the BKDG gives PMx00[7] (`WatchdogTmrEn`, the watchdog's hardware switch) a reset value of 0, and step 1 found WDTx00[3] following PMx00[7] rather than a firmware lock, so a reset that restores PMx00 also turns the watchdog off. A8's golden stick, built from this work, removes the case. On the device, an expired trial's 0xCF9 reset did stop it ("A7 on the device" below).

*QEMU's stand-in.* QEMU's q35 has no FCH, so the tiers would never run these paths. A QEMU machine whose resets reboot it (`QemuMachine.Reboots`: the reload tier, and the device-like machine of `DeviceTest`) now has an `i6300esb` (`-device i6300esb -action watchdog=reset`), and the nucleus drives it (`1-boot/devices/capabilities/I6300Esb.cs`) through the same calls as the FCH: `HardwareWatchdog` starts, feeds, hands over, arms for a reset and stops whichever the machine has. It is a real watchdog device whose expiry QEMU turns into a system reset, so the tier runs the arming order, the hand-over and the timeouts end to end; the FCH's own registers stay the device's to prove (S98). A fake FCH in the unit tests was the other option: it would check the register values the driver writes, which the unit tests already do, but not that a reset that does nothing still ends.

**3. Supervision above the nucleus** (the host, `3-system/host/OsNet.Host`).
- *The admin service* (`apps/AppSupervisor.cs`; `Apps.Supervise=admin@8081/health` in the run and device images). The host owns it: it outlives its apps and starts them, while the app cannot watch itself and the client reaches it only through it. A supervised app is started again whenever it ends, a `stop` included, since the device has no other way in. It is stopped and started again after three failed health checks: `GET /health` (a new route that answers `ok` and the boot ID) over loopback, 10 s apart, 5 s each, from 30 s after each start, where the service listens under a second after its start in every measured case (A1). A check passes on any answer below 500: a 404 still shows Kestrel serving, and an admin service from an older data disk, which has no `/health`, is not restarted for that. Five ends within ten minutes, an instance that dies before the supervisor sees it running included, stop the restarts, and on a guarded boot the machine then resets into its own image (`failed: recovery`), whose service is known to work: a boot without its way in is unreachable however its network fares. Only an app that ran under the supervisor is restarted, so the suites' hosts, which start no apps, supervise nothing.
- *The network* (`io/NetworkSupervisor.cs`, on every guarded boot, one that runs the watchdog). A stall is defined by the absence of proof that the network reaches the machine, and the one proof is the gateway's ARP reply to the machine (`NetworkStack.ReachableAt`): it crosses the wire both ways. Nothing that only arrives counts, since it keeps arriving when the machine's own sending is broken (S103's machine stopped answering ARP, which no receive counter shows); a first version also counted datagrams addressed to the machine, which a peer with the address in an old ARP cache keeps sending. A quiet LAN with no clients is not mistaken for a dead one: the gateway is asked for (an ARP request) every 10 s, and it answers. 30 s without proof resets the interface (`INetworkReset`: the RTL8125's chip restart, done on its service thread; virtio-net has none and says so), and again every 30 s; 300 s resets the machine. Why these: after a reload the device's link and DHCP take about 7 s (A1–A5 on the device) and the network service waits at most 10 s for a link and 9 s for DHCP, so 30 s is three unanswered probes past the slowest start; five minutes outlasts a router's restart and gives the interface nine resets first. A boot with an address but no gateway has nothing to probe and is not judged. DHCP no longer gives up after three attempts: a background round follows every 30 s (a server restarting, a cable plugged in late), since a boot without an address is unreachable. Section `Recovery` sets the thresholds (`Recovery.UnreachableSeconds=…`) or turns it off; the suites' own hosts turn it off.

**4. Every action logged, and a reset's cause sealed first.** The host logs each restart and interface reset (`warn:`), which the boot record's text keeps. A reset the host decides goes through a new export, `OsNetHost_RecoveryReset`: the nucleus logs `recovery: CAUSE`, seals the record as `failed: recovery` with that line as its cause, then resets with the host still running (stopping it could hang, which is what the reset is for). Where RAM survives, the next boot then says `previous boot: … failed: recovery after T ms, checksum ok: recovery: network: no proof of reachability for 300 s (address …, gateway …, link up, N probes, N interface resets, last proof …)`. `Machine.Reboot` logs the hardware watchdog's arming before its first reset way (`fch: hardware watchdog armed for the reset: 120 s …`). The shell's new `watchdog` shows both watchdogs: on or off, the passing checks (each one feeds the hardware watchdog), the host's last feed, and the FCH's seconds left; `net` gained a `reachable:` line (the last proof, the probes, the interface resets).

**5. S103.** Two leads were read against the code. The stale code cache does not hold for the S103 reload: a cache image's header carries the kernel's build ID and is refused whole when it differs, and eleven nucleus files changed between the stick's `6d33da7` and `513c96f`. Besides, the code that failed, System.Text.Json's reflection getter (`ReflectionMemberAccessor.CreatePropertyGetter<TProperty>`'s cast, shared code over the admin app's anonymous types), is a canonical form, which no cache holds (Tech-Debt E24). The RTL8125's tally dump cannot have corrupted memory beside its buffer: DMA memory is whole 4 KiB frames, more than even the RTL8125's extended tally block. An NRE inside `CheckCastClass` means a null target type handle or an object whose type word is zero. The device then showed the likely cause ("A7 on the device" below): a reload keeps the stick's data disk, and with it the stick's `admin.dll`, while the reflection metadata the image serves for the disk's apps (`osnet.metadata`) comes with the new image (Engineering-Notes.md, "A reload keeps the stick's data disk"). Reflection over the admin app's types then reads another build's metadata: on the device today the stick's `admin.dll` died at every start with an `InvalidCastException` in `TypeCast`, under `Delegate.get_Method`'s reflection lookup in ASP.NET's `MapGet`. S103's reload went from `6d33da7` to a newer build with no `admin.dll` put first, its failure was a cast in `TypeCast` under System.Text.Json's reflection over the admin app's anonymous types, while `PUT /files`, whose answer is serialized the same way from a smaller anonymous type, worked: which lookups go wrong depends on which of the app's metadata moved between the two builds. Not proven for S103 itself (its log is gone), so the item stays open with this as its lead and the trap to confirm it. It is now observable and covered: Kestrel's `fail:` entry with the stack reaches the log (A2) and the boot record; the service is restarted when it stops answering; a machine that then stops answering ARP has its interface reset and, five minutes on, resets itself into the stick with the cause sealed; and a hang is the watchdogs'.

**The tier** (`Reload.Recovery`, after A6's part; KVM, SeaBIOS, 4 CPUs, 3 GiB; the A7 part alone takes about 3.5 minutes):

| Layer | Provoked by | What happened |
|---|---|---|
| Admin service ends | `stop admin` on a reloaded boot on trial | started again, listening 0.8 s after the stop |
| Admin service stops answering | `Apps.Supervise=admin@8099/health`: every check finds the port closed | stopped and started again after the third failed check, about 50 s after its start |
| Receive path stalls | `Network.Test.StallReceive=5`: the stack drops every received frame from 5 s on, until the interface is reset | `no proof of reachability for 30 s …; resetting the interface`, then `reachable again 10.0 s after its reset` (the next probe's answer) |
| Unreachable for good | `Network.Test.StallReceive=5,stays Recovery.UnreachableSeconds=45` | an interface reset at 30 s, then `recovery: network: no proof of reachability for 45 s …`, the reset into the ISO, and the ISO's boot serving `failed: recovery after 45413 ms, checksum ok` with that line |
| A reset that does nothing | `reboot.via=none reboot.backstop=10`, then `reboot` | `i6300esb: hardware watchdog armed for the reset: 10 s`, no way tried, the i6300esb's reset, and the ISO's boot reporting `it reset the machine last`, its record `ended: reboot` |
| Every CPU stopped | `hang=all` on trial (A6's switch, until now for the device only) | the i6300esb, armed for 30 s by the guarded boot, reset the machine: the ISO's shell 32.5 s after the hang began; the record unsealed (`reset while running`), with the hang's line |
| An app that dies at every start | `Apps.Start=admin,fault Apps.Supervise=fault` (the stick's `admin.dll` on the device, below) | five ends, `recovery: apps: fault ended 5 times within 10 minutes …`, the reset into the ISO 5.6 s after kernel entry, `failed: recovery` with that line |

The full tier (A4's reloads, A6's resets and A7's part) passed in 10 min 14 s; `-t:Unit`, `-t:Check` and `-t:KernelDevice`, whose device-like machine now boots the device ISO with `watchdog=10`, pass.

### A7 on the device (2026-12-02)

Every step was a reload from the stick (about `513c96f`, older than A6) on trial, left to expire; nothing reset the device on purpose.

**First, three reloads that never answered.** The first three reloads of this build, the run image (one on a 600 s trial, then 300 s and 120 s, the later ones with the boot record high in RAM, `bootrecord=0x63e000000`), and one of master's own image, never answered on 8081, and each ended with its trial; a scan of the /24 found no admin service elsewhere. GPU-Device-Plan.md R5 had reloaded master's image that morning with this build's `admin.dll` put first, so the next reload kept the stick's `admin.dll` on purpose with the record high, and the one after it, with `admin.dll` put first, read that boot's log from the record (`/system/boot-record.log`): the stick's `admin.dll` died at every start with an `InvalidCastException` in `TypeCast` under `Delegate.get_Method`'s reflection lookup in ASP.NET's `MapGet`, since a reload keeps the stick's disk apps while `osnet.metadata` comes with the new image (Engineering-Notes.md). The network was fine all along (DHCP's lease, the gateway's answers). That is S103's likely cause too (§9, "A7", point 5). It also showed a defect of this stage, fixed: the supervisor started the dying app again 119 times in 120 s without counting the ends, since an instance that dies between two of its rounds is never seen running, so its give-up and the reset into the stick never came. Now every restart is an end once nothing runs, and the tier proves the give-up with an app that dies at every start. With the fix, such a reload resets itself into the stick within seconds instead of waiting for its trial. A first version of the network's proof also counted datagrams to the machine's address; only the gateway's ARP reply counts now (point 3).

**Then the low-risk steps, on a reload with this build's `admin.dll` put first** (600 s trial; it answered 7.9 s after the stop):
- *The watchdogs:* `watchdog: on: … 10 s`, `fch: hardware watchdog armed: 30 s … (WDTx00 0x1, WDTx04 30 s left)`; the shell's `watchdog` a few seconds in: `on, 10 s; 7 passing checks …; fch: running, 30 s left`, and half a minute later `42 passing checks, the last 643 ms ago; the host fed it 584 ms ago; fch: running, 29 s left`. So the software watchdog's checks pass every second and feed the FCH's count, which never fell below 29 s.
- *The admin service:* `exec "stop admin"` cut the request's own connection, and the supervisor started it again at once (`App admin ended; started again as 2`, `admin: listening … 3 ms after its start`); the client's next `status` answered within the second.
- *Reachability:* after 25 s with nothing from the development machine, `net` read `reachable: the gateway last answered a probe 1928 ms ago; 4 gateway probes, 0 interface resets`: MikroTik's gateway answers the probes, so a quiet LAN keeps its proof.
- *Supervision started as configured:* `Network supervision: the gateway probed every 10 s …`, `Apps:Supervise: admin@8081/health …`; DHCP's INIT-REBOOT kept the address.

**The trial's expiry, and the FCH watchdog across a reset.** The trial expired at 600 s through `Machine.Reboot`, which now arms the FCH watchdog for 120 s before the first reset way; the device reset at once and the stick answered 23 s later. The stick then stayed up for more than five minutes, beyond the 120 s, so that reset did not leave the FCH watchdog running. The register reading agrees: the reload read after the earlier expired trial of this build (the one that kept the stick's `admin.dll`, then a stick boot of two minutes) read `last reset (PMxC0 0x80800): 0xcf9=6 (reset)` and `WDTx00 0x8 WDTx04 0x77; PMx00[7] clear, stopped`: the count stood at 119 of the 120 it was armed with, frozen, and PMx00[7] (`WatchdogTmrEn`) was back at its reset value 0, which turns the watchdog off. So a 0xCF9 reset (cold on this machine, PMx10[1]) stops the FCH watchdog, and the risk weighed above does not arise for it; whether the watchdog's own reset stops it is still A9's to see (`hang=all`). Which of the reset ways fired the 0xCF9 write (the FADT's SMI or `Machine.Reboot`'s own fallback) is still not known.

### A8: the golden stick, built as choice 2 (2026-12-02)

The stick holds a recovery image that changes rarely (A7's build, once the user writes it), and the development machine's client puts the current image back whenever it finds the stick's own running (§8, choice 2). Three pieces: every image names its build, `ensure` puts a build back and counts its failures, and a reload never runs an image over another build's `/disk`.

**1. The running image is named.** Every ISO entry but the training ISO's begins its command line with `image.build=ID` (`common/build/tasks/ImageBuild.cs`, run in `BootImage` after the module lines are in). ID is 16 hexadecimal digits of a SHA-256 over the sums of the nucleus and every uncompressed module the entry names, the manifest of the data disk the entry carries or is reloaded over, and the rest of the command line. A reload image copies its entry, stamp included, so `build/reload/device` and a stick written from the same build carry one ID, and the reloaded boot's command line names its build with no work on the machine. `/status` gained `image` (`kind` golden or reloaded, `build`, `reloadBoot`: reloads since the firmware started the machine, and `trial`: `state` on, confirmed or none, `seconds`, `secondsLeft`), from three new `SystemStatus` fields the host fills from its configuration and `OsNetHost_ReloadTrial`; the admin page and `osnet-remote status` show it (`image reloaded (reload 1), build 314a0ce8b651e9ff, confirmed`). An admin service older than A8 has no `image`; the client then reads `config reload` and `config image` and says `build unknown`.

Why a content hash and not the commit: the build does not stamp the commit (`Directory.Build.props` turns the SDK's git queries off, since a commit in every assembly rebuilt everything on every commit), and agents build and reload uncommitted trees, so two builds of one commit with different changes must not compare equal. Why not the nucleus's ELF build ID alone, which the code cache already keys on: it misses the host, the apps, the metadata and the command line, all of which a reload changes. Why stamped by the build rather than computed by the machine: the machine would have to hash its modules at every boot (over 50 MB), and the stick's boot has no `SHA256SUMS` to hash; the stamp costs a SHA-256 over each stamped ISO's files at build time (0.2 to 0.3 s) and nothing at boot. The stamp goes first so the entry's words keep their order after it; the training ISO is not stamped, so a change to the data disk alone does not train the boot image's code cache again. The data disk's manifest is in the ID because the image's reflection metadata describes exactly those apps (point 3), and the reload tier's ISO is stamped over its own disk's manifest, so the tier's golden image is not the run image's build.

**2. The client puts the current image back: `osnet-remote ensure [IMAGE-DIR]`** (`common/tools/remote/Ensure.cs`, `EnsureState.cs`; Engineering-Notes.md, "On the device: ensure, then work"). A command of its own rather than a mode of `reload` or `test`: those always reload, which is what their callers want, while `ensure` is the idempotent first step of every session and must cost nothing when the machine already runs the build.
- It reads what runs (`running: …`) and compares the build with IMAGE-DIR's `image.build=` and the machine's `/disk/SHA256SUMS` with the image's data disk manifest (one small read). The same build over the same disk: nothing to do; a trial left on it is confirmed, so the session that follows is not reset under it. The machine's own image of the same build counts as the build: the stick written from it is exactly that image.
- Otherwise (golden, another build, or this build over another `/disk`): `reload` on a 120 s trial (the device's new boot answers in about 8 s; a boot that never does costs this long), the new boot awaited until 90 s past the trial (so a reset brings the machine's own image back within the wait and the reload sees it), then judged healthy: `/status` answers (S103's boot failed it) and names the requested build. Then confirmed.
- Failed attempts are counted on the development machine, per device and build, in the main checkout's `.tmp/osnet-remote-ensure.json` (worktrees share it; `--state=FILE` for the tier), keyed by 16 hex digits of a SHA-256 of the device's address, never the address. A refusal by the machine, a boot that never answers, a reset into the machine's own image (a panic, a watchdog, the trial, the host's recovery) and an unhealthy boot count; a transfer that fails before the jump does not, since it is the development machine's network (S97), not the build. For each failure it keeps the reason and what the machine can say: when its own image came back, the first line of `/system/previous-boot.log` (the boot record's summary, A6) and its last error lines; when the new boot still answers, its errors. A success removes the build's record.
- **N = 2.** A build is a fixed set of bytes, so the second failure in a row is no longer chance, and every further attempt risks the device: a boot that defeats the watchdogs (S103's, the lost `reboot`) needs a person. Transfer failures are not counted, so chance on the development machine's side does not use the two up. After two, `ensure` refuses with each failure's time, reason and record, until `--force`.

**3. The image and `/disk` travel together (S103).** Decided by size and time: the reload brings no data disk of its own; the client makes `/disk` the image's build before the jump. A data disk of the reload's own would be the 256 MiB image uncompressed (the nucleus refuses compressed modules), about two minutes at the device's 2 MiB/s from the agents' container (S97), and it could not even be staged on the 256 MiB `/disk` that holds the reload image. The build's disk files are 48 MiB in 179 files, and between two builds only the apps that changed differ: usually a few hundred KiB, under a second at that rate; the whole set (a package update) about 24 s.
- The data disk carries its own manifest, `/SHA256SUMS` (`OsNetSums`, `DataDisk`), and its files are kept in `build/data-disk/`; `ReloadImages` and `DeviceReloadImage` copy them with the manifest into the image's `disk/`, outside the image's own `SHA256SUMS`, so the machine's `reload` never reads them (the tier's disk leaves them out).
- `reload`, `test` and `ensure` then sync before uploading the image (`DiskSet`): the local files are checked against the manifest, the machine's `/disk/SHA256SUMS` is read, and the files whose sums differ are sent, the machine's manifest removed first and written last, as for the image itself. A machine without the manifest (a stick older than A8) has each file read back and hashed here instead: downloads from the device run at tens of MB/s. `--all` does that too. Files the manifest does not name (uploads, the code cache, reload images) are left alone.
- **The engine refuses another build's metadata** (`AppReflection`; `osnet.metadata` is now `OSNETRM4`, with each module's MVID). The metadata maps an assembly's definitions to their handles by row and found the assembly by name only, so an older `admin.dll` under a newer image read other members' metadata. Now an assembly whose MVID is not the one the metadata was made from gets none, as an uploaded app does, and the log says `reflection: admin (MVID …) is not the build osnet.metadata describes (…): no reflection metadata for it; the assembly is of another build than this image`.

**S103, confirmed and closed.** The trap, in QEMU (`system-test ISO --disk=COPY`, the run image of master's build with this build's `admin.dll` put on its data disk): the admin service died at its start with `InvalidCastException` in `TypeCast.ThrowInvalidCastException` under `DelegateMethodInfoRetriever.GetDelegateMethodInfo`, `Delegate.get_Method` and ASP.NET's `MapGet`, the device's A7 failure exactly, with nothing of the device in it. The other way round, this build's image with master's `admin.dll`, logged the `reflection: admin … is not the build osnet.metadata describes` line as the assembly loaded and failed at the first reflection with `InvalidOperationException` in `GetMetadataForNamedType`: refused, not misread. So a disk app of another build than the image's metadata misreads reflection, and which lookups go wrong depends on which rows moved between the builds: S103's reload (the stick's `6d33da7` disk under `513c96f`'s image, no `admin.dll` put first) failed in System.Text.Json's reflection over the status object's anonymous types, A7's in `MapGet`. S103's own log is gone, so this is closed by a recorded decision: the mechanism is reproduced, the client no longer reloads over another build's disk, and the engine names the mismatch instead of misreading it. Reopen it if a reloaded boot's `/status` fails with no `reflection: … is not the build` line in its log.

**The tier** (`dotnet build -t:ReloadTest`, its A8 part alone with `-p:ReloadPart=a8`; `Reload.Golden`, after A7's part). The reload tier's ISO now starts the admin service, as the stick does, so its own boot stands in for the golden image. From that boot, with `/disk/docs/nested.txt` changed and `/disk/SHA256SUMS` removed behind the client's back:

| Step | What happened |
|---|---|
| `ensure --trial=60 build/reload/run` | `running: the machine's own image (golden), build 2a6503317793ca52`; `disk: 0.41 s, 1 of 179 files … sent … (the machine has no /disk/SHA256SUMS, so each file was read back and hashed): docs/nested.txt`; the image's 226 files (53.7 MiB) in 0.95 s; `health: /status answers: reloaded (reload 1), build 314a0ce8b651e9ff, on trial, 59 s left`; confirmed; 3.5 s in all |
| `status` | `image reloaded (reload 1), build 314a0ce8b651e9ff, confirmed` |
| `ensure` again | `ensure: build 314a0ce8b651e9ff runs; nothing to do`, nothing sent |
| `ensure --trial=20` of a broken image (the run image with `Apps.Start=hello` last, so no admin service, under a build ID of its own), twice | each: 1 file sent (its `limine.conf`), the reload, no answer, the trial's reset, the ISO answering, exit 1 with `ensure: build … failed (1 in a row …)` and then `(2 in a row …)`, each with `the machine was reset and booted its own image` and the record `… (reload 2): failed: trial expired after 20220 ms, checksum ok: reload: trial expired` (about 25 s each) |
| a third `ensure` of it | exit 1 at once, nothing sent: `build … failed 2 times in a row on this device; refused until --force:` and both failures with their records |
| `ensure --trial=60 build/reload/run` | from the ISO's boot again: `disk: … 0 of 179 files sent … (by the machine's /disk/SHA256SUMS)`, reloaded, healthy, confirmed |

The A8 part takes about a minute; the full tier (A4 to A8) passed in 11 min 27 s, build included. `dotnet build -t:KernelDevice`'s admin check now also requires the device ISO's own boot to report itself golden with a build ID and no trial.

**On the device** (2026-12-02), from the old stick's own boot (about `513c96f`, older than A6), once, with this stage's `build/reload/device`:
- `osnet-remote status` before: `image the machine's own image (golden), build unknown (an image older than A8)`, from the `config` fallback.
- `ensure build/reload/device`: `disk: 1.37 s, 14 of 179 files … sent to /disk (1.4 MiB), 165 unchanged (the machine has no /disk/SHA256SUMS, so each file was read back and hashed)`; the image, 227 files and 54.7 MiB, in 22.6 s (2.4 MiB/s); stage 3.4 s; the new boot answered 8.0 s after the stop (the kernel entered 0.96 s after it); `health: /status answers: reloaded (reload 1), build cf290c34cc21a95f, on trial, 112 s left`; confirmed; 35.7 s in all. Reading 48 MiB back and hashing it took under a second and a half, so comparing by download, not upload, was right for a stick without the manifest.
- The 14 files are what differs between the stick's data disk and this build's (`admin.dll` among them, which this stage changed); the reloaded boot's log held no `reflection: … is not the build` line, and both watchdogs ran (`watchdog: on`, `fch: hardware watchdog armed: 30 s`).
- A second `ensure`: `running: reloaded (reload 1), build cf290c34cc21a95f, confirmed`, `ensure: build cf290c34cc21a95f runs; nothing to do`.
- Not run on the device (Tech-Debt S118): a stick written with this stage's image (golden with a build ID and a `/disk/SHA256SUMS`), and a counted failure; the failure path is the reload tier's, and is not provoked on a device without power control.

**What the user writes to the stick.** From this stage's tree: `dotnet build && dotnet build -t:DeviceIso`, then `build/osnet-device.iso` to the stick as it is (e.g. `sudo dd if=build/osnet-device.iso of=/dev/sdX bs=4M conv=fsync`). Its default entry runs both watchdogs (A7), names its build, and carries the data disk's manifest; `build/reload/device` from the same build is the same build ID, so the first `ensure` after the write does nothing. Later builds reach the device by `ensure`, never by the stick.

### A9: the lost reboot was the next boot (2026-12-02, evening)

The golden stick (A8's, master `ecbe4f6`, build `3d75e579f875af88`) answered on a power-on boot. Every step below was one reset, its time measured from the client's `exec reboot` to the next boot answering `/status`, under the device lock.

| Step | From | What was armed when it reset | Came back | What the next boot read |
|---|---|---|---|---|
| 1. `exec reboot` | the golden boot (up 6 min) | both watchdogs (`watchdog=10`); `Machine.Reboot` armed the FCH watchdog for 120 s | in 26.4 s, golden | `previous boot: … ended: reboot after 353419 ms, checksum ok` at 64 MiB; `last reset (PMxC0 0x80800): 0xcf9=6`; `WDTx04 0x76`, PMx00[7] clear, stopped; kernel entered 18.4 s after the reset |
| 2. `ensure build/reload/device` (master, `f994b00cca43d817`), then `exec reboot` from the confirmed reloaded boot: the lost reboot's case without `fch=probe` | reload 1, confirmed | the same | in 27.4 s, golden | the same: `(reload 1): ended: reboot after 7771 ms, checksum ok`, `0xcf9=6`, `WDTx04 0x76` |
| 3. The same with this stage's first change (each reset way's line written back, below), build `54f6a5017e786106` | reload 1, confirmed | the same | **no**: the golden boot after the reset panicked at its start and halted; a person power-cycled it after about 6 minutes | on the screen (the user's copy): `previous boot: boot 0x3d0884a5ab7606cf (reload 1): ended: reboot after 7575 ms, checksum ok`, then `os.net: PANIC: managed allocation inside an interrupt handler` |

**The cause.** The panic's stack, symbolised against the golden image's kernel (taken from the ISO the stick was written from): `GcEnvironment.EnterCooperative` ← `GcEnvironment.Allocate` ← `ThreadStatics.GetInlinedThreadStaticBaseSlow` ← `Lock.EnterAndGetCurrentThreadId` ← (two frames of the class-constructor runner, misnamed by identical-code folding) ← `ClassConstructorRunner.CheckStaticClassConstructionReturnNonGCStaticBase` ← `osnet_interrupt_dispatch` ← `isr_common` ← `osnet_ap_entry`. An application processor took an interrupt on a device vector the moment it first enabled interrupts, before any driver owned a line, so `DeviceInterrupts.Unowned` ran. It only counts the stray interrupt, but the counter is a static of a class with a class constructor (the line table's field initializer), and the first touch of that class in interrupt context ran the constructor: the runner takes a lock, the lock allocates the AP's thread-static block, and allocation in an interrupt handler panics. Of the nucleus's own classes with a class constructor, only `DeviceInterrupts` is touched by an interrupt handler (every caller of their static-base helpers in the kernel ELF, checked); the engine's and the base library's were not traced (Tech-Debt S123). The code has been so since A4 (2026-12-01), so the old stick of "A6 on the device: step 1" had it too; that boot was not seen on the screen, and it ran no watchdog, so it would have halted the same way. The lost reboot of step 1 was most likely this: the reset worked and the stick's next boot died at its start. Where the stray interrupt comes from is not known: the APs take no I/O APIC line, so it was a message-signalled interrupt or an IPI that firmware or a device left to the new boot after a cold reset (Tech-Debt S123). Two resets of the same kind came back and one did not, so it is a matter of timing.

**Why the backstops did not recover it.** The reset itself stopped the FCH watchdog (`0xCF9` resets are cold here and clear PMx00[7], as A7 saw; again `WDTx04` stood at 118 of the 120 s), and the next boot arms its own only at `watchdog: on`, after its devices; the panic came before that. And a panic resets only on a trial or once the software watchdog is on, which it was not yet, so it halted.

**Fixed** (`1-boot/machine/x64/DeviceInterrupts.cs`, `Smp.cs`, `1-boot/common/diagnostics/Watchdog.cs`, `1-boot/machine/reload/TrialBoot.cs`, `2-runtime/common/image/KernelMain.cs`):
- **No class constructor in the interrupt path.** `DeviceInterrupts` has no field initializer any more: the first `Allocate`, never in interrupt context, makes the line table, and only `Dispatch`, which `Allocate` installs, reads it. `Unowned` now also logs the first eight stray interrupts with their vector and CPU (`irq: stray interrupt on vector 0x…, cpu N: no line owns it; dropped`), so the device's next one names its source.
- **A panic at any point of a guarded boot resets.** Whether the boot runs the watchdog is read from its command line (`Watchdog.Requested`: `watchdog=` above 0, or a trial), not from whether the watchdog has started, so a panic before `watchdog: on` (an AP's start, the GC's) holds 5 s (none before the TSC is calibrated) and resets, logging `watchdog: panic on a boot that runs the watchdog: resetting in 5 s`.
- **The FCH watchdog is armed before the APs start.** On a guarded boot the PCI scan, the FCH's and the i6300esb's report, and their arming for `WatchdogPolicy.HandOverSeconds` (60 s; `fch: hardware watchdog armed for the boot`) now come before `Smp.StartApplicationProcessors`; `watchdog: on` sets the 30 s later. A hang with every CPU stopped from there on resets. What stays uncovered after a reset is the nucleus's start up to the PCI scan, under a second on the device (the GC heap's mapping, about 0.7 s, is most of it), where a hang (not a panic) still needs a person: the reset cleared the watchdog, and it cannot be armed before the nucleus finds it. A reloaded boot has the old nucleus's 60 s across that gap too. The boot log's `fch:` lines come before the `cpus:` report now.
- **Each reset way's line reaches memory.** Step 1's record ended at `os.net: rebooting`: the arming line that `Machine.Reboot` logs after that and its last write-back was gone after the reset, so on this machine a cold reset keeps DRAM but not what the caches held. `Machine.Reboot` now writes the caches back after the arming and after each way's line (`trying the FADT's reset register`, `still running after the ACPI reset register (its write returned after N us)`, `trying 0xcf9`, …), so the next boot's record names the way that reset the machine. Not yet read on the device: step 3's record went with the power cycle.

**Test switches and checks.** `irq.stray-test` makes every CPU find an interrupt pending on an unowned device vector when it first enables interrupts; the test image runs with it, and `smp.stray_interrupts_at_start` checks that each CPU's was dropped. With the old `DeviceInterrupts` (and the switch) the kernel tier panicked at boot with the device's stack exactly (`managed allocation inside an interrupt handler`, `Lock.EnterAndGetCurrentThreadId`, `osnet_interrupt_dispatch`, `osnet_ap_entry`); with the fix it passed. `crash=early` panics right after the APs start; the reload tier's A7 part reloads with `--no-trial watchdog=10 crash=early` and requires the reset into the ISO and the record `failed: panic` with `armed for the boot: 60 s`.

**Gates.** `dotnet build -t:Unit`, `-t:Check` (174 kernel tests, with every CPU's stray interrupt dropped), `-t:KernelDevice`, `-t:KernelSmp` and `-t:ReloadTest` pass; the reload tier's early panic reset into the ISO with its record, and its `hang=all` came back 32.6 s after the hang began. The whole tier took 11 min 45 s.

**What the user writes to the stick.** This stage's `build/osnet-device.iso` (`dotnet build && dotnet build -t:DeviceIso`), as in A8; its default entry is build `bd74e2a7ff83fec9`, the same as this stage's `build/reload/device`. Then the rest of A9 runs from it, in §5's order.

**Answered on the device** (Tech-Debt S98, S84, S118):
- **RAM survives a reset.** After three `0xCF9` resets (cold here: PMx10[1] set, the DRAM reset line driven) the boot record at 64 MiB was found with its checksum, and the next boot served its log. What the caches held after the last write-back was lost (above). A power cycle loses it (`no previous boot's record there` after the user's). TSME stays unknown from the register; the records reading back intact say memory is not encrypted with a per-boot key.
- **The record's window keeps write-back caching with write-backs before a reset**, decided from what survived: the sealing CPU's write-back (WBINVD) keeps everything up to it, and the lines after it are now written back too. Write-combining would keep a reset from outside (the FCH watchdog, the button) from losing other CPUs' last lines, at one more uncached store per logged byte; whether that loss matters is `hang=all`'s reading, still to come.
- **`exec reboot` resets on the default path** from the golden boot and from a confirmed reloaded boot, in 26 to 27 s to the next boot answering (the kernel entered 18.4 s after the reset). PMxC0 says a `0xCF9` write of 6 each time; whether the FADT's SMI or `Machine.Reboot`'s own fallback wrote it is the next record's to say.
- **The golden stick on the device** (S118): `status` named it golden with its build; `ensure` compared `/disk` by its manifest (2 of 179 files sent, `admin.dll` and `desktop.deps.json`, since the stick's build was not master's), sent the image, reloaded and confirmed in 37.0 and 37.3 s.

**Stopped there.** Step 3 lost the device beyond its backstops, so the stage stopped, as it was to. Not run: the reset ways alone (`reboot.via=`), `reboot.via=none`, `hang=cpu`/`hang=host` on 16 CPUs, `hang=all`, and the supervision steps (S117). They wait for the stick to be written with this stage's image: every reset lands on the stick's boot, and the current golden image can die at its start.

### Device checks without a reset: S97's two runs, window scaling, S123, S117 (2026-12-02, night)

Run on confirmed reloads of master `a416209` (build `05d3134e3b489385`), from the old golden stick and later from the new one, with nothing that could reset the device: every reload confirmed, no `reboot`, no `hang=`, no GPU engine. Nothing in this session reset it; the stick's rewrite in between, and A9's reset steps afterwards, were other sessions'.

**S97's two runs (§9, "S97 on the device").** Each upload is `curl -X PUT --data-binary` of random data into `/disk`, with the device's `net` read before and after and the container's `nstat` around it:

| Upload | Time, rate | Device: pauses of the sender (ms) | Container: timeouts, retransmitted segments |
|---|---|---|---|
| 4 MiB, three runs | 2.49 to 2.90 s, 1.38 to 1.60 MiB/s | 11, 11, 12 (2,451, 2,444, 2,852) | 11, 11, 12; 24, 24, 24 |
| 4 MiB, `--limit-rate 20M`, two runs | 2.90 and 2.50 s, 1.38 and 1.60 MiB/s | 12, 11 (2,855, 2,449) | 12, 11; 25, 23 |
| 16 MiB | 7.71 s, 2.08 MiB/s | 35 (7,472) | 35; 62 |

- **The sender's pauses are the container's retransmission timeouts, one for one,** in every run, and they fill nearly the whole upload: about 220 ms each, the time the data waited. The device still saw no segment out of order and none twice, and the RTL8125 missed none in the session's uploads, so each pause is a segment dropped before the wire and resent on a timer.
- **Not the sender's rate.** At 20 MiB/s, `curl` still ran at 1.4 to 1.6 MiB/s with as many timeouts. So the stalls do not come from sending into pasta faster than it drains.
- **Not the device's 64 KiB window.** Window scaling (RFC 7323) was built to find out: a 256 KiB receive buffer with a shift of 3, offered in the SYN and taken from the peer's, with unit tests for both peers that scale and peers that do not; the unit, kernel, device-like, e2e and reload tiers passed. On the device (build `5839a939ba7ea410`, reloaded and confirmed): five 4 MiB uploads at 0.69 to 1.26 MiB/s with 10 to 13 timeouts each, one at 20 MiB/s at 1.08 MiB/s with 12, and 16 MiB at 1.65 MiB/s with 32, the pauses again equal to the timeouts. No better, if anything slower, so it was not kept: S30's window scaling waits for a workload that needs it, and a sender without congestion control gains risk from larger peer windows.
- **Not the container's segment size or send buffer either.** A test client (`SetRawSocketOption` for `TCP_MAXSEG`, `SendBufferSize`) put the same 4 MiB: default (MSS 32,767 toward pasta's tap) 0.97 to 1.48 MiB/s with 10 to 15 timeouts; MSS 1460, 0.72 to 0.81 MiB/s with 16 to 18 timeouts and about 480 segments resent; MSS 8960, 0.72 MiB/s, 18; a 128 KiB send buffer 1.48 to 1.60 MiB/s, 11; a 32 KiB one 2.39 MiB/s, 8.
- **What the mechanism is, from passt's source** (`tcp.c`, read the same day): pasta acknowledges the container's data once written to its host socket, and advertises a window of the peer's window or the socket's free send buffer, whichever is less. When `sendmsg()` takes less than it was given, the rest is not kept and pasta sends one duplicate acknowledgment. The container's Reno sender, at a congestion window of 1 or 2 after the first timeout, never gets the three duplicates a fast retransmit needs, so every short write costs a timeout of 200 ms or more. Why the host socket takes less than pasta's own window promised is inside pasta and the host's kernel; nothing the device sends changes it.
- Two uploads in the session ran fast, both whole-image transfers by `osnet-remote reload` from a fresh golden boot: 55.2 MiB at 22.9 MiB/s. A transfer of 30.4 MiB the same way an hour earlier ran at 1.8 MiB/s.

**S123: no stray interrupt on reloaded boots.** No `irq: stray interrupt` line in the logs of four reloaded boots, each with 16 of 16 CPUs online: two of `05d3134e3b489385` (reload 1 and the reload during R4's hold), the window-scaling build's, and the reload back from it; nor in the new golden stick's boot after a reset by A9's session. The one seen came after a cold `0xCF9` reset, one in three then; a reload leaves the devices as the boot before set them, so reloaded boots say little about the source. The trap stays.

**S117's interface reset was not run.** `Network.Test.StallReceive=SECONDS` drops received frames until the network supervision resets the interface, 30 s into the silence, so the stall itself ends then. But it ends through the RTL8125's restart (`Rtl8125Port.Restart`: the rings reset and the chip started again while it runs), which has never run on the device; if the chip does not come back, the supervision resets the machine at 300 s into the stick's image, and with `Recovery.UnreachableSeconds=0` the device would stay unreachable until a person came. Neither outcome was allowed here, so it waits with the rest of S117 for a session that may reset the device.

### A9 on the new stick: the reset ways answered; the FCH watchdog fires but does not reset (2026-12-02, night)

The user wrote the stick from master `a416209`: its boots report `the machine's own image (golden), build 05d3134e3b489385`, run both watchdogs (`watchdog=10`) and arm the FCH watchdog for 60 s before the APs start (A9's fixes). Every step ran under the device lock; reloads were of master's `build/reload/device` (`5e409f2`, build `5f1b4b8914f59f2e`), each first put back by `ensure` (36 to 39 s from the golden boot: the image sent, reloaded on a 120 s trial, `/status` naming the build, confirmed) and then reloaded once more with the step's switch (11.4 s, confirmed). Times run from the client's `exec reboot` to the next boot answering `/status`.

| Step | From | Came back | The record the next boot read (its last lines) | The next boot's `fch:` lines |
|---|---|---|---|---|
| 1. `exec reboot` | a confirmed reloaded boot of the golden build (another session's) | in 26.4 s, golden | `ended: reboot …, checksum ok`; `fch: hardware watchdog armed for the reset: 120 s`, then **`os.net: trying the FADT's reset register`** and nothing after it | `last reset (PMxC0 0x80800): bit 11 \| 0xcf9=6`; `WDTx00 0x8 WDTx04 0x77; PMx00[7] clear`, stopped; kernel entered 18.36 s after the reset |
| 1. `exec reboot` | the golden boot | in 26.5 s, golden | the same, ending at `trying the FADT's reset register` | the same, `WDTx04 0x76` |
| 2. `reboot.via=cf9`, `exec reboot` | reload 2, confirmed | in 26.5 s, golden | `rebooting (reboot.via=cf9)`, the arming, `trying 0xcf9` | `0xcf9=6`, `WDTx04 0x77`, PMx00[7] clear |
| 2. `reboot.via=triple`, `exec reboot` | reload 2, confirmed | in 27.4 s, golden | `rebooting (reboot.via=triple)`, the arming, `still running; triple fault` | **`last reset (PMxC0 0x800800): bit 11 \| a CPU shutdown (triple fault)`**, `WDTx04 0x77`, PMx00[7] clear; kernel entered 18.55 s after the reset |
| 3. `reboot.via=none`, `exec reboot` at 23:36:54 | reload 2, confirmed | **no** | — | — |

**What the reset ways answer** (Tech-Debt S84 (1), S98 (4)):
- **The default path resets through the FADT's reset register.** Since A9 each way's line is written back before the way is tried, and the line after the FADT's way (`still running after the ACPI reset register …`) is written back before `trying 0xcf9`; neither appeared, so the reset happened inside the FADT's way. Firmware's SMI handler then wrote 0xCF9 with 6: PMxC0 reads `0xcf9=6` after it, exactly as after `reboot.via=cf9`. That settles which of the two wrote the 0xCF9 seen since A6.
- **0xCF9 alone and a triple fault alone each reset** and come back in the same time. A triple fault is the FCH's "CPU shutdown" (PMxC0 bit 23), and like a 0xCF9 reset it keeps DRAM (the record at 64 MiB with `checksum ok`) and stops the FCH watchdog (PMx00[7] back at 0, the count frozen at 119 of the 120 s armed), so every reset way the nucleus has stops it.
- Each record held every line up to the way that fired, so the write-back after each line works; the record's window keeps write-back caching for the resets the nucleus makes. A reset from outside (`hang=all`) was not reached, so the question S98 (2) asks of it stays open.
- **No stray interrupt** (S123): none of the four golden boots after a reset nor the three reloaded boots whose logs were read logged `irq: stray interrupt`; the CPUs all came online each time.

**Step 3 lost the device.** The reloaded boot (`reload 2`, confirmed, command line the device image's with `reboot.via=none`, so `watchdog=10` and the FCH watchdog running at 30 s, fed) was rebooted at 23:36:54. `Machine.Reboot` seals the record (`ended: reboot`), turns interrupts off on its CPU, arms the FCH watchdog for the reset with `WatchdogPolicy.ResetBackstopSeconds`, 120 s, and from then on nothing feeds it (`HardwareWatchdog.ResetBackstopArmed`: the software watchdog's checks on the other CPUs neither feed nor fire), then logs `no reset way tried (reboot.via=none): only a hardware watchdog resets the machine now`, writes the caches back and spins. In the steps before, the same arming read back `WDTx00 0x1, WDTx04 120 s left`, and the counts frozen by the resets (118 and 119) show it counting. The device should have come back about 146 s later (120 s, then 26 s); it did not answer within 420 s, no address in the /24 served the admin service at 23:44, and it still did not answer at 23:47 (over 10 minutes after the reboot), while the gateway did. The user found it frozen and power-cycled it; the golden boot answered at 23:54.

**The FCH watchdog fired and did not reset the machine.** That boot's reading (read-only; no reset since):

| What | Reading | Meaning |
|---|---|---|
| PMxC0 | `0x200800`: bit 11 \| an ACPI power-state transition | the power cycle, not a watchdog reset (bit 25 clear) |
| WDTx00, WDTx04 | `0xa` and `0x0`; PMx00[7] clear; `stopped, action reset, fired since power-on` | the count ran down to 0 and the watchdog fired (WDTx00[1]); the action bit (2) was reset, as armed |
| Boot record | `no previous boot's record there` | as after every power cycle: DRAM lost it |

So the count of 120 s ran out, the fired bit was set and outlived even the power cycle (as the count does: WDTx04 kept 0, as A6 saw it keep 30), and the machine stayed down until the person came. The driver arms the watchdog as the family-15h BKDG and Linux's `sp5100_tco` do (PMx00[7], the 1 s resolution and the enable in PMx00's byte 3, WDTx00's reset action, run then trigger), and on this machine that makes a watchdog that counts and fires but whose expiry resets nothing. What else the Phoenix FCH needs for the reset (an enable firmware leaves clear, an expiry routed to an SMI that firmware ignores) is not known: its register reference is not public, and nothing in the registers read so far names it. No screen text was captured before the power cycle.

**Looked for at the desk: no missing enable in the public sources.**
- *Linux's `sp5100_tco`* (`drivers/watchdog/sp5100_tco.c` and `.h`, master), the driver Linux runs on every Zen FCH, writes on its EFCH path exactly what os.net's does and nothing more: PMx00[7] (`EFCH_PM_DECODEEN_WDT_TMREN`, "dual purpose … enables … MMIO space decoding … also starts the timer operation"), PMx03 with the disable bits 3:2 cleared and the 1 s resolution (`tco_timer_enable_mmio`), WDTx00[2] cleared for a reset (`action=0`), the count, then run and, as "a distinct write", trigger. It maps the watchdog at 0xFEB00000 first and 0xFED80B00 when PMx04[1] is set; the two are the same registers. So Linux's watchdog would count, fire and not reset on this machine too: the gap is not in the driver's writes as Linux knows them. Its only use of WDTx00[1] is to report the last boot as a watchdog reset (`WDIOF_CARDRESET`), which is why the bit outlives a reset.
- *coreboot* (`soc/amd/common/block/acpimmio`, `soc/amd/phoenix/include/soc/southbridge.h`) never configures the watchdog: it declares the WDT bank at 0xFED80B00 and names PMxC0 bit 25 `WatchdogIssueReset` (the status a watchdog reset leaves; it stayed clear here, as no reset happened), bit 28 `HangReset`, bit 29 `EcWatchdogRst`. Its only reset-routing bits are PMx10[1] (`TOGGLE_ALL_PWR_GOOD`, set here) and, in PMx74 (`PM_ACPI_CONF`), bit 22 `PM_ACPI_USE_RSMU_RESET` (resets carried out by the SMU's reset unit) with bit 12 `PM_ACPI_LPC_RST_DIS` and bit 23 `PM_ACPI_RST_USB_S5`; nothing names the watchdog's reset.
- So the fix is not known, and nothing is changed in the driver: writing undocumented bits on a machine that needs a person after each failed test is not a step to take blind. A lead, read-only and cheap: PMx74 (and PMx44 to PMx4C, the SB800's watchdog configuration space, which the EFCH may still carry) added to the boot's `fch:` report, read on a reload with no reset; if PMx74[22] is set, the watchdog's expiry may go to the SMU's reset unit, which firmware can leave unarmed. Or a person at the device, once, watching whether the fan or power LED reacts when the count runs out.

**What follows.**
- **The FCH watchdog is not a backstop on this machine** until what its reset needs is found. A7's arming of it for every reset (`Machine.Reboot`, 120 s) does no harm, since every reset way the nucleus has works and stops it, and its feeding on guarded boots does none either; but neither guards anything. A hang that stops every CPU, or a reset way that does nothing, needs a person, as before A6. The software watchdog, the trial, the panic reset and the host's supervision all reset through `Machine.Reboot`'s ways, which work, so every other layer of §3.6 stands.
- **`hang=all` is not to be run** while the expiry resets nothing: it would only cost another visit. GPU-Device-Plan.md R6's prerequisite ("hard stops come back on their own") is not met, and cannot be by this watchdog as it is driven now. What R6 does without it is the user's decision (GPU-Device-Plan.md §4.3).
- **Not run, and safe to run next:** `hang=cpu` and `hang=host` (the software watchdog's reset through the working ways) and S117's supervision resets; the session stopped at the loss as briefed.

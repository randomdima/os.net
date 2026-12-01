# Remote diagnostics plan: driving a running os.net over the network

How the development machine, and an agent working on it, controls a running os.net through its admin service. It covers four needs: running and checking new code on the device, swapping in a new nucleus without the USB stick, an admin page with a shell and the logs, and live logs and errors.

- Hardware-Plan.md needs this for H5, the admin page, and H6, the development loop. This plan replaces H6's "network boot of a fresh image" with an in-place reload of the nucleus (§3.4).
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

A gotcha already recorded: `HttpListener` matches the request's Host header against its prefix. That is why the development machine's echo server uses plain sockets (`common/tools/qemu/EchoServer.cs`). On the device the admin service wants a wildcard prefix anyway.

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

### 3.1 Where the admin service runs

- **A host service. Recommended.** It starts with the network service, needs no disk, and survives the apps under test failing. Hardware-Plan.md §3.5 requires it to run without a disk driver. Its fate is tied to the host's, which is the most that anything managed can do.
- **A Kestrel disk app.** It brings the full framework, but it depends on `/disk` (a RAM disk on the device since H4) and starts only after the app manager is up. It is also an app like the ones it is meant to diagnose.
- **Kestrel inside the host.** Rejected: it puts ASP.NET's closure into the boot image and onto the boot path.

### 3.2 The HTTP server

- **`System.Net.HttpListener` from the BCL. Try first.** It is official dotnet/runtime source (OS-Plan.md §3.13), with a managed implementation over sockets, chunked responses and WebSockets. Check that its assembly is in the image's set, or add it, and that it runs on os.net's sockets.
- **A small HTTP/1.1 server of the host's own,** like `Httpd` and the echo server. It is the fallback if `HttpListener` does not run or costs too much at boot.

### 3.3 The protocol

- **Plain HTTP for everything an agent calls. Recommended.** Every action is a `curl` command. Machine state comes back as JSON, logs as text, and a long output streams as it is produced (chunked).
- **Live logs** use Server-Sent Events. That is plain HTTP, read by a browser's `EventSource` and by `curl -N`. A cursor (the log history's position) lets a client resume without gaps or duplicates.
- **The shell, for agents:** one request per command line, answered with that command's output, streamed. A session can be named so that state carries over between requests, if the shell has any.
- **The shell, interactive in the page:** either the same requests, or a WebSocket that carries a session's input and output. That is an open decision (§8). The per-request form is needed for agents regardless, so the page can start on it.

### 3.4 Swapping in a new core

| Option | For | Against |
|---|---|---|
| **(a) Firmware network boot**: PXE or UEFI HTTP boot, then Limine over TFTP | Recovers a hung machine when combined with power control; resets every device | Depends on firmware settings that are not yet recorded (Hardware-Plan.md H0); needs DHCP options or a proxyDHCP server on the user's LAN; a full POST each time (about 12 s); QEMU and the device would take different paths |
| **(b) In-place reload ("kexec"). Recommended.** The admin service receives the new image (the nucleus, its modules and a command line). The nucleus stops the host and quiets every device, then starts the new nucleus exactly as Limine would. | Needs no firmware or LAN setup; skips POST; the same code path in QEMU and on the device, so a tier proves it; the previous log can be passed on | Devices are not reset by firmware, so the new nucleus's drivers meet whatever the old one left (§6); a loader to write in the nucleus; cannot recover a machine that is already hung |
| **(c) Swap above the nucleus.** Upload an app or a library into a writable file system and run it. The app manager already unloads apps (`ee.unload_reclaims`). | No reboot at all for app and library work | Covers neither the host nor the runtime |

Recommendation:
- (b) for the nucleus, runtime, JIT and host.
- (c) for apps.
- (a) only later, as the way back from a hang, and only if the firmware offers it (§3.6).

The reload's contract is small and already written down: the ten Limine requests in §1.2. Reproducing them means:

1. Load the new nucleus's ELF.
2. Build its page tables (the HHDM and the executable's mapping).
3. Write each response where the new image's requests point.
4. Hand over the modules and the command line.
5. Pass on the memory map, framebuffer, RSDP and TSC frequency the old nucleus was given.
6. Leave the APs in a parking loop that honours `GotoAddress`, as Limine's does.

### 3.5 Logs and errors

- **The history grows.** 64 KiB does not hold one kernel-suites run. The history becomes large enough for a whole boot plus a test run, measured in MiB; the size is open (§8). A client that falls behind is told how much it missed.
- **Errors come from the stream itself.** The level prefixes the host already writes, plus the nucleus's own markers (`os.net: PANIC`, a failed `[test]`), are recognised in one place. The page and the client use that to filter and count. Unhandled exceptions in apps and services must reach the log with their stack traces; check where they do not.
- **The previous boot survives a reload.** The old nucleus passes the tail of its history, and a panic record if there is one, to the new nucleus as a module. The new nucleus serves it as the previous boot. Whether RAM also survives a firmware warm reset on this device is something to measure, not assume (A6).

### 3.6 When the machine hangs

A managed admin service goes down with the host. The options, from cheapest:

1. The panic stays on the screen, as it does today.
2. A panic record is kept for the next boot (§3.5).
3. A hardware watchdog resets the machine, and the stick boots its known-good image, so the device comes back to a state the client can reach. AMD's FCH has a watchdog, but whether this firmware leaves it usable is unknown; investigate it on the device.
4. Power control for a machine that is dead: a switchable outlet, or the firmware's "power on after AC loss" setting.

The stick then always holds a known-good image, and reloads are only ever in RAM. A bad nucleus costs a reset, never the stick.

### 3.7 The admin page

- **One static HTML file with a little JavaScript, embedded in the host and served by the admin service. Recommended.** It has no framework and no build step. It shows the live log with an errors filter, a shell, and panels filled from the shell's own commands and a status endpoint.
- **On Blazor Native.** OS-Plan.md D65 says every UI is built on Blazor Native, but that engine renders on os.net's screen, and this page is read in a browser on another machine. Whether D65 covers a page served to a remote browser is the user's decision (§8). The recommendation assumes it does not.

### 3.8 The client for the development machine

A C# tool under `common/tools`, a project because it spans files, and the only thing the agent and the tiers call. It covers:
- state;
- the log (`--follow`, `--since`, errors only);
- running a shell command;
- copying a file to the device;
- running an app;
- reloading an image and waiting for it to come up;
- one command that does a whole remote test run and exits with its verdict.

A `dotnet build` tier for the device (Hardware-Plan.md H6) is built on it. The system test's shell steps can use its shell transport instead of serial.

## 4. Key design decisions and constraints

- **Thin over what exists.** Every remote action is a shell command or a host service already, or becomes one: the local keyboard and the network can do the same things. Any new command (upload, reload, the previous boot's log) is added to the shell, and the HTTP side only carries it.
- **No disk, no apps.** The admin service and its page live in the host and the boot image. Nothing they need is on `/disk`.
- **One port, not 8080.** The web apps already use 8080. Which port is an open decision (§8).
- **No authentication (the user's decision, 2026-12-01).** The page says so in its header. The device belongs on a trusted LAN and is never forwarded from outside. Authentication is a later decision of its own, and nothing here should make adding it hard.
- **Machine identifiers stay out of the repository.** The page and the client show the MAC, serials and the LAN address freely. Docs, tests and commits never hold them (Hardware-Plan.md §4).
- **The reload rebuilds the Limine handover and nothing more.** The new nucleus cannot tell it was not started by Limine: it keeps the same requests, the same responses and the same memory types. Memory the old nucleus used is free in the new map, except the new image, its modules, the handover's page tables and structures, and what firmware reserved.
- **Devices are quieted before a reload:**
  - bus mastering is turned off on every PCI function;
  - MSI and MSI-X are masked, and so are the I/O APICs' and LAPICs' sources;
  - the APs go to the parking loop.
  Every driver must reset its controller at start rather than trust its state. Most already must, since firmware leaves controllers in unknown states; each is checked (§6).
- **Remote test runs end in the host.** A suites run started remotely continues to the host after the verdict (a `test.end` value) so the client can read it. Whether the suites can instead run from a host that is already up is an open decision (§8).
- **The same path in QEMU and on the device.** The device-like machine (Hardware-Plan.md H1) reaches the admin service through a forwarded port. Every stage's gate runs there first.

## 5. Stages

| | Stage | Shows | Gate |
|---|---|---|---|
| A0 | This plan | The approach, its options and the open decisions | The user's review |
| A1 | The admin service | `GET` state as JSON, the log history with a cursor, the live log, and one shell command per request, all from `curl` | A tier on the device-like machine through a forwarded port; then the device (Hardware-Plan.md H5, first half) |
| A2 | The admin page | The live log with an errors filter, an interactive shell, and the state panels; a larger log history | The page loads and works in a browser against the device-like machine, then the device (H5, second half) |
| A3 | The client and app swap | The development machine's tool: state, log, exec, copy a file, run an app. An app built here runs on the device with no reboot | The tool drives the device-like machine in a tier; on the device, an agent runs an app it just built |
| A4 | Reload in QEMU | The nucleus reloads a new image received over the network; the previous boot's log comes along | A tier: several reloads in a row, each new boot marked on its command line, suites passing after each, with network traffic during the reload |
| A5 | Reload on the device and remote test runs | The agent's whole loop: build, reload, suites, verdict. This is Hardware-Plan.md H6's opt-in device tier | The device: a changed nucleus is reloaded and its suites pass with no one at the machine; turnaround measured (§2) |
| A6 | Surviving failures | A panic record kept for the next boot; whether RAM survives a warm reset; the watchdog; power control | Each item has a measured answer on the device, or a recorded decision not to |

**A1: the admin service.**

- A host service started after `net0` has an address. It logs where it listens, on the screen as well.
- Endpoints for:
  - state (CPUs, memory, GC, uptime, devices, the network, apps);
  - the log history from a cursor, and the live log as SSE;
  - running one shell command, with its output streamed.
- `HttpListener` first (§3.2). The fallback decision is recorded either way.
- The tier boots the device-like machine and calls each endpoint from the runner. It checks that a line logged after subscribing arrives on the live log, and that `status` run remotely answers like the console's.

**A2: the admin page.**

- The page from §3.7: the live log, an errors view, the shell and the state panels.
- The log history grows (§3.5). Errors are recognised in one place, shared with the client.
- Unhandled exceptions in apps and services reach the log with their stacks; find and close any gap.

**A3: the client and app swap.**

- The tool from §3.8, minus reload.
- Upload into a writable file system: `/disk`, a RAM disk on the device since H4, or a RAM file system if that is cleaner. Then `run` or `start` the uploaded app.
- The agent's workflow is written into Engineering-Notes.md: which command does what, and how to read a result.

**A4: reload in QEMU.**

- The nucleus side:
  - receive and check the image;
  - stop the host;
  - quiet the devices;
  - build the handover;
  - park the APs;
  - jump.
- The image is what Limine would load for the same entry. Its form on the wire is an open decision (§8).
- The previous boot's log and panic record are passed on as a module.
- Unit tests build the handover (page tables, responses, memory map) from synthetic inputs, as the ACPI tests do with synthetic tables.

**A5: reload on the device and remote test runs.**

- Run A4's tier against the device with real drivers: xHCI, RTL8125 and the RAM disk.
- Remote suites end in the host, and the client returns the verdict.
- An opt-in `dotnet build` tier drives it all: Hardware-Plan.md H6. Its unattended loop is the gate.

**A6: surviving failures.** §3.6, in that order. Each item is either built or closed by a recorded decision.

## 6. Risks and failure modes

- **DMA after the reload.** A controller still writing into memory that the new nucleus has reused corrupts it silently. The mitigation is to turn off bus mastering before the jump, and for each driver to reset its controller first thing.
  - The RTL8125 driver, the xHCI driver and the virtio devices are each checked for this.
  - A4's tier reloads with network traffic in flight.
  - The IOMMU (IVRS) is off and stays off for now.
- **Interrupts after the reload.** An unmasked MSI or I/O APIC entry from the old nucleus can fire into the new one before it has set up its vectors. Everything is masked before the jump, and the new nucleus programs what it uses.
- **The APs.** If the parking loop or its page tables are wrong, CPUs are lost. The suites check that every CPU comes online after each reload, as they do after boot.
- **Firmware state used only once.** Anything firmware hands over and the nucleus consumes or overwrites can't be handed over twice. The reload must pass on the original values it was given, not what the old nucleus changed them to: the memory map, the ACPI tables in reclaimable memory, the framebuffer's mode.
- **The admin service shares the host's fate.** A panic or a hang makes the device unreachable. The screen, the panic record (A6) and a person at the power button remain until the watchdog or power control is decided.
- **The log history.** A slow client misses lines that have been overwritten; it is told how many. A history large enough for a test run costs memory, which is cheap on this device and set smaller on small QEMU machines.
- **No authentication.** Anyone on the LAN can run commands, reload the nucleus and read everything the machine holds. Accepted for now (U5). Never forward the port.
- **Large uploads.** The image is about 60 MB, plus the RAM disk on the device. The managed TCP stack's throughput into the device is unmeasured; measure it in A3.
- **`HttpListener` on os.net.** Untested here. Its cost at boot and its behaviour on os.net's sockets are unknown, and the fallback is ready (§3.2).
- **The page in front of D65.** If the user decides D65 covers it, A2 changes engine (§3.7).

## 7. Test intentions

- The admin service answers each endpoint on the device-like machine. The live log delivers a line written after subscribing, with no gap or duplicate across a reconnect at a cursor. A remote shell command's output matches the console's.
- An app built on the development machine runs on the device with no reboot, and its output comes back to the client.
- A reload in QEMU, repeated several times:
  - comes up with the new image (a marker on its command line), with every CPU online and all memory accounted for;
  - passes the suites;
  - carries the previous boot's log.
- A reload during network traffic corrupts nothing: the suites and a checksum of transferred data agree.
- The handover's builders give the expected page tables, responses and memory map for synthetic inputs (unit tests).
- On the device, the agent's loop of build, reload, suites and verdict completes unattended, and its time is recorded.
- The page works in a browser against the device. This is checked by hand, and only the endpoints it uses are covered by the tier.

## 8. Open decisions

- **D65 and the page:** a plain HTML page (recommended), or Blazor Native.
- **The interactive shell in the page:** one request per command line, or a WebSocket session.
- **The port.**
- **The reload's image on the wire:** the ISO itself (parsed on the device), the files that `limine.conf` names (sent as an archive), or something the build emits for it.
- **The log history's size,** and whether it stays text or gains structure (a level and a time per line).
- **Remote test runs:** suites first and then the host (a `test.end` value), or the suites runnable from a host that is already up.
- **Hangs:** the watchdog, a switchable outlet, or a person (A6).
- **Authentication:** none for now (the user, 2026-12-01). When and how is a later decision.

## 9. Results

None yet.

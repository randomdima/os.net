# os.net — engineering notes

Gotchas, debugging switches, measuring recipes and environment facts that are neither decisions (those are in [OS-Plan.md](OS-Plan.md) and the plans) nor defects (those are in the layers' Tech-Debt, indexed in [Tech-Debt.md](Tech-Debt.md)). Add to it when something costs time to find out. Most of it was first kept in agent memory, phase by phase, and moved here on 2026-11-29.

## Build

- `dotnet build -t:Regen` reruns the generators fed by the pinned dotnet/runtime (the JIT-EE callback table, the type system's file list); run it after `OsNetRuntimeVersion` moves.
- `dotnet build` at the root (`OsNet.proj`) builds every project as one graph, the kernel's NativeAOT publish included, then the images (each layer's `layer.targets`, `common/build/image.targets`). A no-op build takes about 5 s and rewrites nothing. So is the first build after a commit: by default the SDK writes the commit's id into every assembly's informational version (`1.0.0+<sha>`), which made every commit rewrite every assembly, the metadata and the ISOs and retrain the JIT cache, and Source Link put it in every PDB, whose ID the assembly carries; `Directory.Build.props` turns off the SDK's git queries (`EnableSourceControlManagerQueries`). A new project under a layer joins the graph by being there, and the image when it names its place (`<OsNetImage>DiskApp</OsNetImage>`; the places are listed at `ImageItems` in `common/build/image.targets`).
- The image targets are incremental by `Inputs`/`Outputs`, so a step that leaves its output untouched when nothing changed (a fetch script's stamp, a list file written only when different) must not touch it either, or everything after it reruns. The converse: a target whose output is rewritten only when its content changes needs a stamp file as its `Outputs`, or it reruns on every build once an input is newer (the shader step did, Build-Plan M14). The disk and ISO targets also take `common/build/image.targets` itself as an input: editing it, even a comment, rebuilds the images and retrains the boot image's JIT cache (one headless boot).
- The test tiers are targets of `OsNet.proj` (`common/build/tests.targets`); an `Exec` that runs QEMU or a test script sets `IgnoreStandardErrorWarningFormat`, or a serial line that looks like `error: …` fails the build. Interactive boots are `dotnet run --project common/tools/qemu` after a build: MSBuild gives a tool no terminal input.
- MSBuild splits `-p:` values at commas and semicolons: `-p:Tests=runtime.%2Cgc.` (spaces are fine; quote the value for the shell).
- The project's tools are C#, not Python (Build-Plan M4–M6): a single-file tool is a file-based program (`common/build/tools/tree-check.cs`, `common/tools/profile-report/profile-report.cs`), run as `./tool.cs ARGS` or `dotnet run --file tool.cs -- ARGS`. At the root a bare `dotnet run tool.cs` picks `OsNet.proj` instead and fails, so the shebang line is `#!/usr/bin/env -S dotnet run --file`. The repository's `Directory.Build.props` applies to them: the analyzers require that `#!` line (CA2266), nullable is off unless the file says `#:property Nullable=enable`, and the outputs go to `build/host/<file name>/`. The first run after a change compiles (a few seconds); later ones start in about 0.05 s.
- A project's shared settings come from its role (Build-Plan M12): `Directory.Build.props` derives the role from the path (`OsNetHost`, `OsNetGuestAssembly`, `OsNetUnitTests`), so a new app under 3-system or 4-apps needs no `UseAppHost`, `Optimize` or `DebugType` lines, and a new slice's `tests/unit/*.cs` is compiled into its layer's test project by being there. An app that calls os.net's API sets `UseOsNetApi`; a Vulkan sample imports `4-apps/common/Vulkan/Sample.targets`; any project with `Shader` items gets SPIR-V.
- Package versions live in `Directory.Packages.props` (central package management): a `PackageReference` with a `Version` fails restore (NU1008). File-based programs are `PublishAot` by default and so reference ILC implicitly, which may not have a central version (NU1009): the kernel pins ILC with `VersionOverride` instead.
- An XML comment cannot contain `--` (MSB4024): describe a command-line option in a targets file's comment in words.
- Inline tasks (`RoslynCodeTaskFactory`) compile against .NET Standard, not the SDK's runtime: newer APIs such as `Convert.ToHexString` are missing (CS0117), and the build then also reports MSB4036, task not found.
- Any edit under `3-system/graphics/tools/venus-protocol` or `gen-venus`, or to the generated Vulkan files, fails `HostTest` until `dotnet build -t:VenusProtocol` (Python) regenerates and re-records the hashes in `Generated/gen-venus.sha256`.
- A build run under a lock (`flock FILE dotnet build …`, so parallel runs take turns at QEMU) must pass `--disable-build-servers`: the MSBuild nodes and the compiler server it leaves running inherit the lock's descriptor and hold the lock until they are killed.
- An MSBuild worker node that is reused across builds can be left broken: once, every node of a build started from make died at once with `OutOfMemoryException` in `Thread.StartCore` (`MSB4166: Child node … exited prematurely`), and a following build hung. Killing the leftover `MSBuild … /nodemode:1` processes (or `dotnet build-server shutdown`) cleared it; the cause was not found. It came back on 2026-12-01 in `HostTest`'s test host (3-system's unit tests), the same `OutOfMemoryException` in `Thread.StartCore`, while builds of two other checkouts ran beside it with plenty of free memory; the build then waited forever for the dead test host and had to be killed by PID, and the tests passed when run again. Later that day the same suite's test host stalled without dying, alive but idle (2 s of CPU in 6 minutes) beside builds of three other checkouts; killing it by PID ended the build, and the suite passed in a second when run alone. A `HostTest` that shows no progress for minutes is this, not a slow test. A cause found on 2026-12-01: the agents' sandbox caps its processes and threads together at 2048 (`pids.max` of its cgroup, `cat /sys/fs/cgroup/$(cut -d: -f3 /proc/self/cgroup)/pids.current`), and parallel builds with their idle MSBuild nodes reach it; a thread that cannot start is reported as `OutOfMemoryException`.

## The shell around QEMU

- **Never `pkill -f` a pattern that appears in your own command line** (`qemu`, `testhost`, …): it kills the calling shell. Kill by PID, or `pkill -x qemu-system-x86`.
- QEMU segfaults at exit after a virtio-gpu-gl device was reset (Tech-Debt T14); the Venus runs judge by the guest's verdict.
- QEMU's stderr is merged into the serial stream, so a host line (Mesa's "radv is not a conformant Vulkan implementation") can split a marker the harness waits for (T22). A rerun decides.
- system-test output has CR stripped: expectations use `\n` only. A line sent at once over serial is cut after 256 characters (the nucleus's console input ring, `ConsoleInput`): keep typed command lines shorter.
- Running a test image with the QEMU runner directly needs `--echo=5555`, or `host.net_dns` and `ee.run_net` fail for want of the host's echo and DNS server; the test targets pass it. Runs that need the server take turns (a lock file in the system's temporary folder), since its port is fixed in the image.
- The nucleus log is buffered once boot is done: callers with interrupts on write the ring to the serial port, a FIFO's worth at a time with interrupts on between. Output logged with interrupts off waits for the next such caller, so a hang's last lines come out with the NMI hang dump (QEMU's `nmi`), which writes the ring first; panics and the machine's exits flush it too (`Log.BeginDirect`, `Log.Flush`). A thread of its own writing the ring competed for the CPUs and made other threads' locks contended (Tech-Debt T21).
- The runner's `--tcg` uses QEMU's emulator even where KVM is available: the suites take about 25 minutes, and the boot image's code cache, trained under KVM, is refused for its instruction sets (Tech-Debt E37).
- `build/host/OsNet.SystemTest/Release/net11.0/system-test ISO [--venus|--gpu] [--disk=COPY] [--keep-disk-writes] "--commands=a;b"` (built by `dotnet build`; `common/tests/system`) runs ad hoc shell commands; `--only=` filters steps (`--only=__none__` for boot time alone), `--pcap=FILE` records network traffic. `dotnet build -t:VenusTest -p:Only="run triangle%2Cstop triangle"` iterates on a few steps.
- Kernel command-line words are added with `-p:Cmdline=` (`dotnet build -p:Cmdline=Apps.Start=mandelbrot+0 && dotnet run --project common/tools/qemu`); `Apps.Start=APP+ARG+…` starts apps at boot.
- A test run passes by powering off through ACPI S5, not by QEMU's exit port: QEMU then exits 0, which it also does after a reset under `-no-reboot` (a triple fault included), so the runner and the system test judge by QMP's `SHUTDOWN` event (`guest-shutdown` for a power-off, `guest-reset` for a reset), connecting QMP before the guest can finish. The exit port is only for failure (35), and only under QEMU (CPUID's hypervisor bit, then fw_cfg's "QEMU" signature at port 0x510).
- The device-like machine (Hardware-Plan.md §4): `dotnet run --project common/tools/qemu -- --device` boots `build/osnet-device.iso` (`dotnet build -t:DeviceIso`) in a window, with a USB keyboard for Limine's menu and no serial; `dotnet build -t:KernelDevice` is the rehearsal (in `Matrix`). Its NIC is virtio-net on QEMU's user network, standing in for the device's RTL8125 (H3), and the host run requires the DHCP lease's line on the screen; an interactive `--device` run forwards 127.0.0.1:8080 to the guest's 8080 as the normal machine does, and the test run a free port of its own, through which it fetches 4-apps/web/Web's page after typing `start web` (H4). It has no disk: the device images bring the data disk as a RAM disk (below). q35's `i8042=off` also clears the FADT's 8042 flag, unlike the real device's FADT, which declares one that is not there: the probe decides either way. Its screen is the log: the runner reads text back from screendumps with the console font (`common/tools/qemu/ScreenText.cs`), fails at once on `PANIC` or a failed verdict, and leaves its last reading in `build/screen-device-*.log`; the screen holds the last 45 rows.
- Without a serial port the log is the screen's: the nucleus keeps the last 64 KiB of everything logged (`Log.ReadHistory`), and the host's terminal, once it holds the screen, shows that history and every later line (`OsNetHost_LogScreenOnly`; `Terminal.Attach`). With a serial port the terminal shows only its own output, as before, so the QEMU tiers' screens are unchanged. Every host boot shows a few `no export for P/Invoke` lines (globalization's ICU entry points, `SystemNative_GetControlCharacters`): harmless, bound to a stub nobody calls (Tech-Debt E40).
- QEMU's `qemu-xhci` numbers its USB 3 ports 1-4 and USB 2 ports 5-8 (its Supported Protocol capabilities); `-device usb-hub,bus=xhci.0,port=1` puts a hub on the first USB 2 port, `port=1.1` a device behind it. `usb-hub` is a full-speed hub, so nothing in QEMU exercises a high-speed hub's transaction translator. It has no USB Legacy Support capability, and answers 0 to a 16-bit read of HCIVERSION: read the capability registers as dwords. The host's `input` command lists each controller's devices.
- The device images carry the data disk gzip-compressed as the module `$boot():/disks/disk0.img`: Limine 12 decompresses a path that starts with `$` as it loads it (pdgzip), so the module in memory is the 128 MiB image, writable through the direct map. Modules under `/disks/` are the nucleus's RAM disks (`OsNetCap_RamDisk`) and never ramdisk files; the host's `RamDisk` is `disk0` when no PCI disk claims the name. Writes are lost at reset, and a rebuilt data disk reaches the stick only through `dotnet build -t:DeviceIso`.
- **Reload** (Remote-Diagnostics-Plan.md A4): `dotnet build -t:ReloadImages` emits `build/reload/run`, the run ISO's entry as a directory (its files at their ISO paths, a one-entry `limine.conf`, `SHA256SUMS`; `sha256sum -c` checks it on the host). In the shell, `reload DIR [--trial=S|--no-trial] [WORDS]` checks a copy of one on a file system and starts it in place; the new boot's command line gains `reload.boot=N`, `reload.trial=S` (default 120) and `Network.PreviousAddress`, then WORDS; `confirm` ends the trial, which otherwise resets the machine, as does a panic on trial. The previous boot's log is `/system/previous-boot.log`. `dotnet build -t:ReloadTest` is the tier: an ISO whose RAM disk holds the image, on the serial machine with 3 GiB and resets that reboot the ISO (the system test's `--reload`). A suites run that should go on to the host is `test ... test.end=host`.
- A Limine menu needs the module lines in every entry; `OsNetLimineModules` puts them there. The build tasks' sources are not inputs of the targets that use them, except `LimineModules.cs` for the ISOs: after editing another task, touch what it makes.

## The admin service

[Remote-Diagnostics-Plan.md](Remote-Diagnostics-Plan.md) A1: `4-apps/web/Admin` (`admin`), an ASP.NET Core system app from `/disk`, which `Apps.Start=admin` starts at boot on the run ISO and the device ISO's default entry (not on the tiers' images). It listens on port 8081 with no authentication. The screen and log show `admin: listening on port 8081 (… ms after its start, … ms after boot; boot ID)`, then, once DHCP answered, `admin: http://ADDRESS:8081/`. An interactive QEMU run forwards 127.0.0.1:8081 to it (`OSNET_ADMIN_PORT` picks another host port). For an agent:

| Route | What | curl |
|---|---|---|
| `GET /` | the routes | `curl http://ADDRESS:8081/` |
| `GET /status` | JSON: `bootId`, `uptimeMs`, `cpu`, `memory`, `gc`, `jitCache`, `devices`, `network`, `apps`; the shell's `cpu`, `gc`, `jitcache`, `devices` and `net` as `lines` | `curl http://ADDRESS:8081/status` |
| `GET /log?from=N` | the log's history from position N (default the oldest kept) as text; headers `X-Log-Start`, `X-Log-End` (the next `from`), `X-Log-Missed` | `curl -i 'http://ADDRESS:8081/log?from=0'` |
| `GET /log/live?from=N` | the log as Server-Sent Events, whole lines, from N (default: only what comes next); each event's `id` is the position after it, and `Last-Event-ID` resumes there; events `missed` (characters the history no longer held) and `reset` (the position was another boot's) | `curl -N http://ADDRESS:8081/log/live`, `curl -N -H 'Last-Event-ID: N' …` |
| `POST /shell` | the body's command line in a session of the host's shell (several lines run in one session); the output streams, without banner or prompts | `curl -N --data-binary 'status' http://ADDRESS:8081/shell` |
| `PUT /files/PATH` | the body written to `/PATH`, under `/disk` only (403 elsewhere), folders created; answers `{path, bytes, sha256, milliseconds}` | `curl -T app.dll http://ADDRESS:8081/files/disk/apps/app.dll` |
| `GET /files/PATH`, `DELETE /files/PATH` | read any file back; remove one under `/disk` | `curl -o x http://ADDRESS:8081/files/disk/x`, `curl -X DELETE …` |

Every answer carries `X-Boot-Id`, which changes with every start of the host. Gotchas:

- A `-p:Cmdline=Apps.Start=…` replaces the image's `Apps.Start=admin`: list `admin` in it to keep the service.
- A command's output goes to the request, not the log; the log gets one line per command run (`admin: shell: COMMAND`), so remote actions are on the screen. An app a command started (`start web`) keeps forwarding its output to the request's writer for as long as it runs: after the request it is dropped. A request cut short stops its session only between commands: `run APP` runs to its end.
- Positions count from the boot, so a cursor is only good within one boot (check `X-Boot-Id`). A live event is sent when its line ends: the console's prompt shows once a command is typed after it.
- Every boot from the stick is the admin service's cold start: the stick's RAM disk carries no code cache, so the persistent cache only helps across a reload (the times are in Remote-Diagnostics-Plan.md §9).

### osnet-remote, the agent's client

Remote-Diagnostics-Plan.md A3: `common/tools/remote`, built by `dotnet build` into `build/host/OsNet.Remote/Release/net11.0/osnet-remote` (or `dotnet run --project common/tools/remote -- ARGS`). An agent drives the machine with it, not with `curl`. The machine is `--device=HOST[:PORT]`, else `$OSNET_DEVICE`, else `127.0.0.1:8081`, QEMU's forward; `--help` lists everything.

| Command | What | Read the result |
|---|---|---|
| `status [--json]` | boot ID, uptime, CPUs, memory, network, apps | first line `boot ID, up …`; `--json` is `GET /status`'s |
| `log [--from=N] [--errors]` | the history from N | stdout the text; stderr ends `log: next --from=N`, the next call's N |
| `log --follow [--from=N] [--errors] [--until=TEXT] [--timeout=S]` | the live log, resumed at the last event's id after a lost connection, from the start when the boot ID changes | stderr `log: following … from …` once connected (start the action after it); exit 0 when a line held TEXT, 1 when S passed first |
| `exec "CMD" ["CMD"…]` | shell command lines in one session, output streamed | exit 1 and `osnet-remote: the shell reported a failure: LINE` on stderr when a line says a command failed |
| `put LOCAL REMOTE` | a file or a folder's files to `/disk/…` | one line per file: bytes, SHA-256 verified, ms, MiB/s; exit 3 on a checksum mismatch |
| `get REMOTE [LOCAL]`, `rm REMOTE` | read any file back; delete under `/disk` | exit 1 when the file is not there |
| `run [--start] APP.dll\|BUILD-DIR [ARGS]` | the app swap: stop its running instance, upload it and the private assemblies its `deps.json` lists to `/disk/apps`, wait for the old instance to unload, `run` (or `start`) it, stream its output | exit 1 when it exits with other than 0 (`osnet-remote: APP exited with N`) |
| `wait [--new-boot=ID] [--timeout=S]` | until the service answers, with another boot ID than ID | prints the boot ID; exit 3 at the timeout |

Exit codes, every command: **0** done, **1** the machine answered with a failure, **2** usage, **3** no answer, a lost connection or a checksum that did not match. Gotchas:

- The shell has no exit status: `exec` judges by the lines its commands print when they fail (`unknown command:`, `usage:`, `no app named`, `run:`/`start:`/`ls:`/`cat:` errors, `APP exited with N` (indented) with N other than 0, the admin service's `shell: …`; the list is `ShellVerdict`'s). An app's own line that starts like one of them counts too.
- Apps run by name from the ramdisk's `/apps` first, then `/disk/apps`, a flat folder: `run` refuses an assembly whose name the ramdisk has (`hello`), since the uploaded one would never run. An uploaded app is not in `osnet.metadata`, so reflection over its own types finds nothing (`Type.GetType`, `Activator`); plain code runs. Renaming a fixture of the image keeps it from meeting the image's metadata under the same name.
- A changed assembly has a new MVID, so its cached code (`/disk/cache/apps/NAME.jitcache`) is refused and compiled again; nothing stale runs.
- `log --errors` filters on this side (`LogErrors`: `warn:`/`fail:`/`crit:`, `Unhandled exception`, `os.net: PANIC`, a failed verdict, and the indented lines after one).
- `PUT /files/PATH` writes `PATH.part` and renames it once the body has all arrived, so a cut upload leaves the old file; Kestrel's 30 MB body limit is lifted for it.

## Debugging switches

| Switch | What it does |
|---|---|
| Ctrl+\ (serial) | dumps every thread; the system test dumps on failure |
| QEMU monitor `nmi` | the NMI hang dump, which works with no thread able to run: per CPU its interrupted state, local APIC (in-service and requested vectors), the external vector its thread is handling, the last vector entered and the last EOI (flagged "thread level" if written outside a handler) with their counts, then run queues, timed waits (`LOST`, `OVERDUE`) and every thread. the QEMU runner (`common/tools/qemu`) and the system test send it on a timeout or failed step; `dotnet run --project common/tools/qemu -- --test --timeout=8 build/osnet-test.iso` forces one |
| `stop-trace` | a GC stop that waits over 0.5 ms for a CPU logs where that CPU took the stop IPI (`in` the interrupted instruction, `at` the word at its stack pointer: the caller when it was a `ret`, as in `osnet_restore_flags`); `dotnet run --project common/tools/qemu -- --symbolize=LOG --symbols=build/kernel/osnet-kernel.elf` names them. At most 64 per boot. It named the log's serial writes (Tech-Debt R39) |
| `alloc-trace`, `alloc-trace=TYPE` | what a thread allocated between two calls of `GC.GetAllocatedBytesForCurrentThread` (an allocation-free measurement's window), object by object, and every large or pinned allocation with its frames; with `=TYPE`, every allocation of an app type whose name contains TYPE with its frames instead, by sending all allocations down the C# path (slow, and it moves timing). Tech-Debt T21 |
| `unload-trace` | logs why a context is kept: thread role, universe or the object type holding it; dumps a stuck universe's threads |
| `unload-check` | keeps reclaimed type chunks mapped, walks the heap at each full GC for objects of collected contexts' types, and names freed JIT frames in panics |
| `jitcache=off`, `jitcache-trace` | a cold boot without the code cache; why a unit was refused or a method uncacheable. Shell `jitcache` prints statistics |
| `gcstress=N gc.HeapVerify=1` | a collection every N allocations with heap verification (`dotnet build -t:GcStress`); any GC knob as `gc.<Key>=n`, the reserve as `gc.Reserve=MiB`. Shell `gc [reset]` prints pauses and fragmentation |
| `profile start; …; profile report` | guest sampling profiler through the shell; `common/tools/profile-report/profile-report.cs LOG build/kernel/osnet-kernel.elf` symbolises |
| `tests=!PREFIX,…`, `test.hold=S`, `test.end=reboot` | a `!` prefix leaves tests out (the device's suites, `_DeviceExcludedTests` in `common/build/image.targets`); after a pass, keep the verdict on screen S seconds, then reboot instead of powering off. A failed run on a machine other than QEMU stays halted with its failures listed after the summary |

## Runtime invariants

- **Reflection caches keyed by (reader, handle)** assume one type per definition. A trusted app run again in the same boot has new types for the same handles, so every such cache needs the app's type handle in its key, or a redirect around it (`AppTypeLoader`; Tech-Debt S33, C34, and the by-name cache of 2026-11-29). Check any new upstream cache of that shape.
- **Never enter the GC under a kernel lock or spinlock** (it panics). Lazy class constructors run under `InterruptGuard` are the usual culprit.
- GC callbacks run while objects move: read only native data there. Data handed to RyuJIT is copied to native memory (`JitHost.Pin`).
- The GC heap is premapped in the lower half (regions tell offsets from addresses by sign) and seen as large pages, never decommitted. Cooperative mode is interrupts off.
- A native-memory block of an isolated universe is freed only after the universe is collected (frozen objects live there). Anything isolated code allocates through the kernel (handles, mappings, monitors, socket event ports) must be tracked, or teardown leaks or never finishes.
- Per-universe exports are told apart by binding, never by scanning the stack.
- The calling app outside an app's scope (`LoadContext.OfCallingCode`, behind `App.CurrentId`) comes from unwinding the thread's live frames (`FrameIterator.CallerReturnAddresses`). A scan of stack words finds return addresses a finished work item left behind, and named the wrong app (Tech-Debt C35, fixed 2026-11-30).
- **Every object whose MethodTable lies in a collectible context's type memory must mark the context's keeper** when it is live: its MethodTable carries the GC's collectible flag (a context's types once it unloads, GC statics holders always) and `ContextCollector.KeeperOf` maps it to its context. An unflagged one lets the context go with the object still on the heap, and the next walk of its region (`find_object` from a stack word, a pinned-heap sweep) faults on the freed MethodTable: Tech-Debt C34, whose two causes were statics holders and contexts left out of a collection. `unload-check` names such a stray and whether its MethodTable is collectible; every context kept weakly must be a candidate in every full collection.
- A shared library's cache of an app's types keeps the app's context loaded (`unload-trace` names the holder). The host empties System.Text.Json's whenever a trusted app unloads (`AppManager.ClearSharedCaches`, R41); a new such cache gets the same treatment.
- A private assembly name loads in one live context at a time.
- The upstream reflection sources come from the sparse checkout in `build/deps/runtime`; widen it with `git sparse-checkout add src/coreclr/nativeaot/...`.

## Code gotchas

- A lazily initialised static read inside a measured loop allocates: use a constant. An xunit `Assert` in a measured loop allocates too.
- A lock's first contended wait makes its wait event (120 B: `AutoResetEvent`, `WaitableObject`, `SafeWaitHandle`) on the waiting thread, and a thread's first `Monitor.Wait` makes its own waiter event (`Condition.GetWaiterForCurrentThread`), so an allocation-free measurement around a lock another thread takes can count one once (Tech-Debt T21). Wake blocked waiters after leaving the lock, on events of their own (`VirtioGpuFenceTimeline`); for a lock two threads take at a high rate, take the lock off the path (the virtio-gpu driver's command slots are bits) or make the event up front (`OsNet.Drivers.Hardware.LockWaitEvents.Prepare`: another thread tries the lock for a millisecond while it is held). `alloc-trace=AutoResetEvent` names every such allocation with its frames.
- `async` methods cannot be in an `unsafe` class.
- A `System.Threading.Timer` one-shot never fired in the presenter: pacing uses a thread that sleeps.
- `Assembly.GetManifestResourceStream` returns null in the guest (S45): ship data as files (keyboard layouts are `.kbd` files in `/system`).
- Kernel tests that need the network call `SystemHostTests.Ensure()`.
- Python heredocs that write C# need raw strings, or `\n` ends up in the code.
- The RTL8125's indirect registers (PHY OCP, PCIe PHY, CSI; `Rtl8125Chip`) flag a finished read by setting the busy bit and a finished write by clearing it, as rge(4) polls them; MAC OCP has no handshake. The driver logs its variant and the PHY's code version once, and each link change; the network service waits up to `Network.LinkWaitSeconds` (10) for the link before DHCP.
- To reach the host over the network: `start httpd` in its shell serves `http://ADDRESS:8080/` (`4-apps/web/Httpd`), and the shell's `net` shows the address, `ping ADDR` the other way.

## Measuring

- **Microbenchmarks:** `dotnet build -t:Kernel -p:Tests=bench -p:Smp=n` (the `bench.*` tests are skipped otherwise); `dotnet build -t:Kernel -p:Tests=bench.runtime` with the same assembly on stock .NET for comparison.
- **Network:** `dotnet build -t:NetBench`; the echo server sets `TCP_NODELAY`, since Nagle and delayed ACKs between slirp and the guest add 40 ms.
- **Unloading:** `dotnet build -t:Kernel -p:Tests=ee.unload` (the Churn app twenty times).
- **Code cache and boot:** prebuilt images with command-line words appended, one primed disk per workload (`--keep-disk-writes`), cold, warm and boot runs compared; results in OS-Plan P8.
- **Host load moves every number.** Check the host GPU's `gpu_busy_percent` before measuring; the GPU baselines are judged only after a quiet before-step (GPU ≤ 10%, CPUs ≤ 50%; T17). Compare A and B inside one guest boot where possible.

## GPU, Venus and QEMU

- `dotnet run --project common/tools/qemu -- --gpu=venus` (VS Code "os.net: boot", BIOS, venus) gives a guest with Venus; `dotnet run --project common/tools/qemu -- --gpu=2d` a 2D virtio-gpu in GTK, where resizing the window is a mode change. Shell `gpu [info|caps|venus|blob|bench|bench3d|present copy|blob|wait-mode S]`.
- Samples: `APP [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]`; `run vkcompute all|info|bench N|loop`.
- The harness (`4-apps/graphics/tests/harness`, the `gpu-harness` program): references are re-rendered on the host by `dotnet build -t:GpuReference [-p:Scenes=…]` (look at the PNGs before committing), baselines recorded by `dotnet build -t:GpuBaseline [-p:Force=1]`. Mismatches go to `build/gpu-harness/<scene>.<kind>.{actual,reference,diff}.png`.
- Read GPU results back from `HOST_CACHED` memory: an uncached mapping costs 24 ms per 4 MB frame. A read-back into host-cached memory still costs about 12 ms of GPU per 1280×800 frame, natively too.
- `screendump` cannot read a GL scanout ("no surface"): the tests read the screen through QEMU's VNC server (egl-headless). VNC never sends the cursor's position, and screendump omits the cursor.
- A fence on a Venus ring above 0 needs a bound `VkQueue`; otherwise the render server kills the context (S36).
- A presenter stuck before showing logs once, after a second, each image's state and where its loop waits (`vulkan: an acquire has waited`); the driver logs a display fence outstanding, or waited for past the last one submitted, over 2 s (`virtio-gpu: display fence`); and on a failed GPU step the harness prints how far QEMU took and answered the virtio-gpu queues. Together they found a show waiting for another ring's fence (Tech-Debt S44, S48).
- Host preview without QEMU: link the sample's glue and shader into a console app in `.tmp`, run it on the host's RADV (with validation layers), dump raw frames.
- Load test: a native `dotnet vkcompute.dll loop` drives the host GPU to 100%; kill it by PID afterwards.
- Venus protocol vectors: `dotnet build -t:VenusVectors -p:VenusProtocolSrc=$PWD/.tmp/ref/venus-protocol` (pip installs mako into `build/venus-vectors/venv` from the configured index); the encoder is regenerated by `dotnet build -t:VenusProtocol`.

## Input

- QMP `input-send-event` must not get a `device` argument: it names a display console, and without a display QEMU aborts. Events go to the most recently activated handler.
- The default system suite runs without a virtio keyboard, so `sendkey` reaches PS/2; the GPU suites keep virtio devices. Devices report on separate threads, so there is no ordering across devices: tests wait per device.
- Virtio LEDs go only to devices with `EV_LED` (QEMU asserts on LEDs sent to a mouse or tablet).
- Two app starts back to back can fail while the first is still unloading (its assembly in use).

## This machine

- Host GPU: AMD RX 9070 XT (RDNA 4, RADV), also driving the desktop and other workloads, so often busy. IOMMU groups: the RX 9070 at 03:00.0 is group 14 (its audio 15), the integrated GPU group 25.
- The hardware track's G0 needs the user: the monitors moved to the integrated GPU, 03:00.0 bound to vfio-pci, and the sandbox granted `/dev/vfio/vfio`, `/dev/vfio/14` and more locked memory (8 MiB today).
- The V0 reference guest (`3-system/graphics/tools/venus-guest/venus-guest.cs`) downloads Fedora Cloud into `.tmp/venus/`.

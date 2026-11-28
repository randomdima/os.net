# os.net

A minimal x86_64 operating system where .NET is the native platform: the kernel is C#, IL is the executable format, and the kernel hosts the runtime.

- [OS-Plan.md](OS-Plan.md): principles, target architecture and phases.
- [Tech-Debt.md](Tech-Debt.md): known defects and cleanups, each tagged with the phase that closes it.
- [Scheduling-Plan.md](Scheduling-Plan.md): threads, the thread pool and async.
- [OS-Research.md](OS-Research.md): background research and measurements.

## Direction

The target is an OS built like a clean ASP.NET Core application:
- A small ahead-of-time compiled **nucleus** hosts the runtime and JIT. It covers memory, the GC, traps, CPUs, the scheduler core and the execution engine.
- Everything else is JIT-compiled .NET, composed by dependency injection in a Generic Host. Drivers are services that receive hardware capabilities. File systems, networking and the terminal are services over drivers. Apps are hosted components, each in its own scope.
- Official dotnet/runtime components wherever they fit: RyuJIT (the official .NET JIT) and upstream's standalone GC (OS-Plan.md §3.13). We write only the glue.
- Async where it pays, blocking where simpler: device interrupts are ordinary .NET waits, usually a driver thread blocked on its line. Apps share one runtime and can pass managed objects to each other.

Boot hands over to the system host, a JIT-compiled Generic Host that runs the shell (P2). Storage, its driver and the terminal are host services over hardware capabilities (P3). The scheduler has per-CPU run queues, and the thread pool learns from the kernel when its workers block (P4). The network and its driver are host services too, and sockets are descriptors of the host's table (P5). Apps run as scoped components: each in a load context of its own, stopped by cancellation, unloaded when nothing references it, and sharing services with other apps through revocable proxies (P6). The collector is upstream's generational, compacting GC over all memory but a fixed reserve (P7). JIT-compiled code is cached: the boot set ships compiled in the ramdisk, and the host keeps the rest on the disk (P8). An opt-in isolated mode, reserved for later use with untrusted code, runs an app in a type universe of its own, reaching shared services through the same contracts by copy; apps stay trusted and share objects by default (P9).

## Status

**virtio-gpu 2D, 3D plumbing, Vulkan compute, graphics, presentation and their test harness (GPU-Plan V0–V5, the virtual track): done.** [GPU-Plan.md](GPU-Plan.md) starts with QEMU's virtual GPU; the hardware track (G0 onwards) waits for its gates.
- V0: QEMU's Venus device runs under KVM with the host's RADV behind it, shown by a Linux reference guest (`tools/venus-guest.sh`).
- V1: a managed virtio-gpu driver (`gpu0`) shows the console on its scanout, with damage-based presents, mode changes when QEMU's window is resized, the cursor, and errors reported as exceptions. The console draws on a display surface (`IDisplaySurface`): the GPU's scanout, or the firmware framebuffer without one.
- `make run GPU=2d` boots with virtio-vga in QEMU's window; `gpu` in the shell shows the device, colour bars, the cursor and present timings. A full-screen present at 1280×800 takes about 0.1 ms under KVM and allocates nothing.
- V2: with virtio-gpu-gl the driver lists the capsets (virgl, virgl2, venus), runs Venus contexts with a fence timeline per ring (blocking or awaitable, no allocations), and maps blob resources into the host-visible region, a 64-bit BAR the nucleus now maps bounds-checked and with a chosen caching mode. A Venus `vkEnumerateInstanceVersion` round trip through a mapped reply blob proves it end to end. `make run GPU=venus` shows it in a GTK window with GL; `gpu caps`, `gpu venus`, `gpu blob` and `gpu bench3d` in the shell; `make venus-test` (opt-in: KVM and a host GPU).
- V3: a managed Vulkan front end (`OsNet.Vulkan`) with Venus as its backend runs Vulkan 1.3 compute for unmodified .NET code: apps load `libvulkan.so.1` with NativeLibrary (Vortice.Vulkan from NuGet, unchanged) and get managed entry points. The Venus encoder is generated from vk.xml and venus-protocol and matches venus-protocol's C encoder byte for byte. An app's Vulkan objects, Venus context and blobs go with it when it stops, and a lost context is VK_ERROR_DEVICE_LOST. `run vkcompute` runs vector add, a reduction and a Mandelbrot image, each identical to the CPU; `run mandelbrot` shows the GPU's Mandelbrot zoom in QEMU's window under `make run GPU=venus`, and `run text3d` the word "OS.Net" in 3D, ray marched by a compute shader. A submission with its fence takes about 0.11 ms and allocates nothing.
- V4: Vulkan graphics (images, graphics pipelines with dynamic rendering, draws, binary semaphores) and a swapchain through `VK_KHR_display`, whose one display is the screen the host lends. Its images are Venus memory exported as dma-bufs that QEMU's display shows in place (`SET_SCANOUT_BLOB`): no copy per frame, FIFO at 60 Hz, nothing allocated per frame. Under `make run GPU=venus` (VS Code: "os.net: boot", BIOS, venus), `run triangle` turns an RGB triangle in QEMU's window for 30 s (`start triangle 0`, `stop triangle` for longer); frame times and pacing go to the console. `gpu present copy` makes new swapchains copy frames the V3 way, to compare.
- V5: a harness for all of it. Five samples share their Vulkan glue (`apps/Vulkan`): `vkcompute`, and four scenes on a swapchain (`triangle`; `cubes`, new: depth, an indexed and instanced draw, blending; `mandelbrot` and `text3d`, which moved from copying into the screen to the swapchain), each with `--frame N` (a still), `--offscreen`, `--size` and `--dump`. `make venus-test` compares every scene with a reference image rendered by the host's own RADV from the same assemblies (`tests/gpu-reference`), off screen, from the swapchain and as the scanout shows it, and judges nineteen measurements (thirteen at V5) against `tests/gpu-baseline.json` only when the host's GPU is quiet. It skips, saying why, without KVM, a render node or Venus.

**os.net's own UI, HTML and CSS drawn by a managed engine through Vulkan ([UI-Plan.md](UI-Plan.md), [UI-Engine-Plan.md](UI-Engine-Plan.md)): started.** U1 begins with the front-end stages it needs.
- S38: samplers and image descriptors (combined image samplers, sampled and storage images, immutable samplers) in the Vulkan front end. `run textures` samples an uploaded palette and a compute shader's storage image three ways; the harness finds it bit-identical to host RADV.
- S39: small allocations measured (a host-visible one costs 0.25 ms in the guest, mostly round trips; its blob adds about 0.06 ms): the front end keeps one blob each, and the renderer suballocates its own buffers.
- S41: `MAILBOX` presentation beside FIFO; a frame drawn on change is shown about 2 ms after its present (`run triangle 3 --every 100`).
- U1.0: Liberation fonts vendored; Chromium references of the first pages, screenshots and geometry in 1/64 px (`make ui-reference`); the engine's skeleton under `ui/` with its tests in `make unit`.

**Optional hard isolation (OS-Plan P9): done, opt-in.** Apps are trusted native apps of the one runtime by default, sharing objects for performance; isolation is a mode reserved for later use with untrusted code.
- An app runs isolated when asked: `run -i APP` or `start -i APP` in the host's shell, or every time if it is listed in `Apps:Isolated` (comma-separated, from the kernel command line as `Apps.Isolated=...`). `ps` marks it.
- It gets a type universe of its own (`src/Kernel/Execution/Isolation.cs`): its own CoreLib and framework, loaded from the same ramdisk images, with their own MethodTables, statics, string literals, compiled code, thread pool and finalizer thread; every assembly it references from the disk is given to that universe, and the host's own assemblies never load there. Its BCL calls the host's ABI as any app's does: files and sockets it opens are its own and close when it stops; `/disk/cache` is private to the host, so no app can plant code in the JIT code cache.
- It reaches other apps' and the host's services through the same contracts, by copy: for each `[ServiceContract]` interface the proxy generator also writes a copying proxy and a dispatcher; calls travel as bytes through the kernel to the host's broker and back (`OsNetApps_Cross*`). Strings, primitives, dates, enums, lists and positional records are copied; a wrapped callback crosses as a handle its universe serves; an unwrapped private object is refused, as for trusted apps.
- When it ends, crashes or is stopped, its universe is torn down: its descriptors and socket engine close, its threads end at their next wait, the GC handles and native memory its code allocated are freed, and the universe is unloaded whole, its type-system objects included (`unload-trace` names what keeps one). An isolated app's `Environment.FailFast` or abort ends it, not the machine.
- Code compiled in an isolated universe is cached per app (`/disk/cache/apps/isolated/NAME.jitcache`) and keyed to isolated universes; trusted code is never linked into one, nor the other way round.
- Under TCG on 4 CPUs: an isolated `hello` starts in 0.6–0.9 s cold and 0.3–0.4 s from its cache unit (4–72 ms trusted) and holds about 0.2 MiB of code, 128 KiB of types and statics and 1.8 MiB of GC heap; a copying call costs 144–156 µs against 1.6–1.8 µs forwarding. Trusted-only boots and calls are as fast as before P9.

**Boot and startup speed (OS-Plan P8): done.**
- JIT-compiled code is cached (`src/Kernel/Execution/Caching`). Code is compiled relocatable, and every address in it is recorded by what it names (a MethodTable, a method's cell or entry point, a static, a string literal, a helper, a dispatch cell), so a later boot links the code instead of compiling it: it resolves the names anew, copies the code, patches it and registers its unwind, EH and GC data. An image is keyed to the kernel's build id, the JIT's instruction sets and the GC's configuration, and checks each assembly's MVID; a damaged, stale or foreign image costs a compilation, never a crash.
- The boot set is compiled at image build time: `make` boots the finished image once with `jitcache.train`, without tiering, and the images carry what its host compiled as `/system/osnet.jitcache` (about 1 MiB, some 2,000 methods, optimised).
- The host keeps the rest on the disk: `/disk/cache/shared.jitcache`, the shared code beyond the boot set, written when the host stops; `/disk/cache/apps/NAME.jitcache`, an app's own code, written when it ends and linked into its next run's context, which frees it with the app. The shell's `jitcache` prints what was linked and compiled; `jitcache=off` on the kernel command line links nothing, `jitcache-trace` logs what an image refuses.
- Tier-0 code that optimised code replaced is freed once a collection's stack scan finds nothing in it; the code heap grows by 64 MiB segments. FAT writes batch their FAT updates per sector (5.5 MiB in about 1.6 s under TCG, from about a minute).
- Under TCG on 4 CPUs, cold (`jitcache=off`) → warm (the disk cache a run of the same workload left): boot to the host's shell 8.9–9.1 → 5.3 s under BIOS and 8.9–10.1 → 6.0–6.4 s under UEFI (5.1–5.2 and 5.7–6.1 s with only the boot image's cache); apps/Web's first request 4.3–4.6 → 1.4–2.0 s; Roslyn compiling and running `greet.cs` 38.0–38.7 → 20.2–20.8 s; apps/Net's first `HttpClient` exchange 1.4–1.5 → 0.4 s. KVM figures are owed: no KVM on the measuring machine.

**Memory and GC (OS-Plan P7): done, with conservative stacks.**
- The collector is dotnet/runtime's standalone GC (`src/coreclr/gc`, v11.0.0): generational, compacting, regions, workstation. `tools/build-native-gc.sh` builds it freestanding into the nucleus; `native/gc` is the glue (`GCToOSInterface`, `IGCToCLR`) over the kernel's C# (`Runtime/GcEnvironment.cs`). Any GC knob is `gc.<Key>=<number>` on the kernel command line; the host's shell prints pauses and fragmentation with `gc` (`gc reset` starts a new window).
- The heap is all memory but a fixed reserve (3/8 of what is free at boot, at least 128 MiB, `gc.Reserve` in MiB): mapped at boot into one range and handed to the GC once, never decommitted. The boot log prints both.
- NativeAOT's card-marking write barriers; per-thread allocation contexts bumped with interrupts off; the GC's handle table and finalization queue. Stacks, registers and TLS are scanned conservatively and pin what they point at; precise roots are left for later (OS-Plan D38).
- Unloading uses upstream's collectible types: each app context's statics hang off a pinned keeper object, which every live object of its types, delegate into its code and stack word in its code keeps alive.
- `make test-gcstress` collects every 2000 allocations with the GC's heap verification after each.
- Under TCG, against the mark-sweep collector: Roslyn's pauses total 2.8–3.0 s (3.0–3.5), at most 310–337 ms (418–447), with 34–40% fragmentation (42–45%); apps/Web's heap is 54–56 MiB with 42–45% fragmentation (85 MiB, 64%), but its pauses are longer (at most 226–236 ms, from 129–135); allocating in parallel scales 1.6–4.2x on 8 CPUs (1.5–2.9x). Boot to the shell takes 8.0–8.7 s (7.8–7.9).

**Apps as scoped components (OS-Plan P6): done.**
- The host's app manager (`host/OsNet.Host/Apps`) starts each app on a thread of its own, in a load context of its own (the app's id) and a scope: a container of host facades (`IAppManager`, `IServiceExports`, logging, configuration), a cancellation token, the descriptors it opens and the services it exports. `OsNet.Runtime.App.Current` is the calling app's scope; it flows to the threads, work items and continuations the app starts. `AppContext.BaseDirectory` is the app's own directory.
- Disk apps resolve through their `deps.json` (read with `Microsoft.Extensions.DependencyModel`) and `runtimeconfig.json`; libraries every app shares live in `/disk/shared` (ASP.NET Core in `/disk/shared/Microsoft.AspNetCore.App`) and load once, into the shared context; an assembly an app loads by name is asked of the host when the engine meets it. `apps` lists assemblies with an entry point or a `runtimeconfig.json`.
- Two entry shapes: a classic `Main`, or a host-aware app naming an `IAppStartup` with `[assembly: AppStartup]`, whose hosted services run until it is stopped (`apps/GreetServer`).
- The host's shell: `start APP ...` (background), `ps`, `stop ID|NAME`; `run` waits for the app. Stopping cancels the app's token, waits 3 s, closes its descriptors (which wakes threads blocked on them), waits again, revokes its exports and disposes its container. `apps/Leaky` leaks files and sockets and blocks; stopping it closes all of them and frees its port.
- Unloading: a stopped app's load context goes once a collection finds nothing outside it referencing its types or code. Its MethodTables and statics live in its own chunks of a type heap (addresses never reused), its code returns to the code heap's free list, its objects and statics are swept, and a reclaimer thread clears the engine's tables (`os.net: unloaded NAME (ID): ... KiB code, ... KiB types and statics`). `unload-trace` on the kernel command line logs what keeps a context. Under TCG, `apps/Churn` loaded and stopped 20 times (`ee.unload_reclaims`): each context gives back 52 KiB of code, 64 KiB of types and statics and 24 KiB of native memory, within half a second of the app's end; what stays per cycle is about 100 KiB of type-system records in the kernel heap (Tech-Debt E23) and shared code tiering up.
- Sharing (OS-Plan §3.11): `IServiceExports.Export<TContract>` publishes an object under a contract interface of a shared assembly; `Import` returns a revocable proxy, written by a source generator (`framework/OsNet.Generators`) for each `[ServiceContract]` interface; `Wrap` hands out a callback the same way. Proxies refuse objects of an app's private types. When the exporter stops, calls throw `ServiceRevokedException` and the importer carries on (`apps/GreetClient` against `apps/GreetServer`, over `OsNet.Samples.Greeting` in `/disk/shared`).
- Fault containment: an exception nothing handles on any app thread, pool work item or finalizer unwinds its thread and stops the app with exit code 255; `Environment.FailFast` ends the calling app. The host carries on.

**M0 — toolchain and first light: done.**
- A C# kernel, compiled by ILC (used only as the boot-image writer), boots through Limine on BIOS and UEFI.

**M1 — CPU and memory: done.**
- Own GDT/TSS with IST stacks and a 256-vector IDT. Interrupt entry saves the full register and XSAVE state and dispatches to C# handlers.
- Unhandled exceptions panic with a register dump and a frame-pointer stack trace, which the host symbolises against the kernel ELF.
- A bitmap frame allocator, the kernel's own 4-level page tables (W^X kernel image, NX direct map), a kernel virtual-range allocator, and guard-paged stacks.
- TSC and each CPU's local APIC timer, one-shot since P4: set for the running thread's slice end or the CPU's earliest timed wait, so idle CPUs are tickless.

**M3 — console: done.**
- A framebuffer text console (Terminus 8×16, drawn through a RAM shadow buffer) shows the nucleus log during boot, panics and the recovery shell. While the system host runs, its terminal holds the framebuffer and the nucleus log is serial-only (P3, below).
- Input comes from the PS/2 keyboard and the serial port, routed through the I/O APIC (ACPI MADT, honouring interrupt source overrides).
- Line editing feeds the shells: the system host's terminal (below), and the nucleus's recovery shell when the host is not running: `help`, `echo`, `clear`, `mem`, `gc`, `threads`, `uptime`, `pci`, `run APP ARGS...` (ramdisk apps: the disk is the host's), `init` (start the host again), `crash`, `poweroff`, `reboot`.
- `make run` opens the VM window at the host's shell; `make run CMDLINE=recovery` boots straight into the recovery shell.

**M2 — runtime in the kernel: done.** Decision: a managed runtime written in C#, with no NativeAOT C++ runtime (OS-Plan.md D2).
- [x] Object, array and boxing allocation on a walkable, on-demand-committed heap, plus asm write barriers.
- [x] Module initialisation: GC static bases (including pre-initialised data), eager and lazy class constructors, module initializers.
- [x] Casting, type tests, virtual and interface dispatch. These come from NativeAOT's managed runtime layer (`Runtime.Base`, now part of the real CoreLib below), whose native imports the kernel implements in C#.
- [x] Stack walking and exception dispatch. A C# DWARF CFI unwinder over ILC's `.eh_frame` and an EH clause decoder for ILC's unwind blocks support upstream's managed two-pass dispatcher: catch, filter, finally, rethrow, and exceptions thrown inside catch/finally/filter. `eh-trace` on the kernel command line logs the walk.
- [x] Threads and a preemptive scheduler (all CPUs since M6, per-CPU run queues since P4): kernel threads with guard-paged stacks committed on demand, timer preemption, yield/sleep/join, events, and per-thread exception chains.
- [x] GC: upstream's standalone GC since P7 (below), replacing the mark-sweep collector M2 started with. App objects are finalized with NativeAOT's protocol over the GC's finalization queue, and the app CoreLib's finalizer loop runs them on its own thread. The kernel world runs no finalizers.
- [x] Switch to the real CoreLib. The kernel is an ordinary NativeAOT static library over the full BCL (stock publish pipeline). The kernel implements CoreLib's runtime contract (`Rh*`) and the BCL's OS ABI (`SystemNative_*`: native heap, futex, low-level monitor, time, random, errno), plus per-thread TLS via the FS base.

**M9 — networking: in the host since P5.**
- [x] virtio-net (`host/OsNet.Drivers/Virtio/VirtioNet.cs`): a receive ring of 256 posted buffers whose MSI-X line wakes a receive thread; a transmit ring of 256 slots, reclaimed lazily, without interrupts.
- [x] An IPv4 stack (`host/OsNet.Network`): Ethernet, ARP (answered and cached; frames for a neighbour being resolved wait in a queue), IPv4 (checksums verified, fragments dropped), ICMP echo (answered and sent), UDP, TCP, and a DHCP client. QEMU's user-mode network gives 10.0.2.15 with gateway 10.0.2.2. The host's shell has `net`, `ping` and `host`.
- [x] Sockets for apps: the BCL's socket ABI (`SystemNative_Socket/Bind/Connect/Listen/Accept/SendMessage/ReceiveMessage/...`, socket addresses, poll, and event ports for SocketAsyncEngine, edge-triggered as epoll) as host adapters over socket descriptors in the one descriptor table. A blocking call sleeps on its socket until the stack signals a change. `apps/Net` uses `UdpClient` and `TcpClient` against a host echo server that `make test` starts (the guest reaches the host as 10.0.2.2).
- [x] TCP: active and passive open with a backlog, in-order receive (out-of-order segments re-acknowledged), segmentation by MSS within the peer's window, go-back-N retransmission with back-off and after three duplicate acknowledgments, zero-window probes, FIN-WAIT-2 and TIME-WAIT timers, RST, initial sequence numbers by RFC 6528. Loopback (127/8 and our own address) stays inside the stack.
- [x] Async socket calls: `ConnectAsync`/`WriteAsync`/`ReadAsync`/`AcceptAsync` through SocketAsyncEngine on the event ports (System.Net.Sockets is runtime-async in .NET 11; see Tasks below). `apps/Net` serves itself over loopback; `apps/Httpd` is a small HTTP server on port 8080 that the system test queries from the host through a QEMU port forward (`make run` forwards host port 8080, or `$OSNET_HTTP_PORT`: `run httpd`, then `curl localhost:8080/`).
- [x] DNS (`host/OsNet.Network/DnsResolver.cs`): a stub resolver for A records (CNAME chains followed, answers cached for their TTL) against the DHCP-supplied server or `Network:Dns:Server`, behind `SystemNative_GetHostEntryForName`, so `Dns.GetHostEntry` and connecting by name work. The tests use a fixed zone served next to the echo server.
- [x] `HttpClient` (SocketsHttpHandler, HTTP/1.1): `apps/Net` GETs and POSTs against a test web server next to the echo server, by name. This needed `read`/`write` on socket descriptors (System.Net.Sockets uses them for flag-less stream I/O) and Linux's zero-byte-read semantics.
- [ ] TLS (needs a managed or ported crypto provider: System.Security.Cryptography's Unix PAL is OpenSSL).

**M6 — SMP: threads run on every CPU.**
- [x] Application processors start through Limine's MP request. Each gets its own stack, GDT, TSS and IST stacks, the shared IDT, its local APIC and timer, and the BSP's CPU state (SSE, write protection, XSAVE). It then adopts its start stack as its idle thread.
- [x] Per-CPU state through the GS base: current and idle thread, handler nesting, and kernel lock depth. The current thread is read in one gs-relative instruction, so it stays correct when a thread moves between CPUs.
- [x] Locks: IRQ-safe spinlocks for the scheduler, wait objects, interrupt lines and the frame allocator; the kernel lock (`InterruptGuard`, a recursive, CPU-owned spinlock with interrupts masked) for the rest. Interrupt handlers take no kernel lock (P4, below).
- [x] A run queue per CPU, with stealing and targeted wake IPIs (P4, below).
- [x] Stop-the-world across CPUs. A collection sends a stop IPI; every other CPU parks in its handler with its registers spilled and its stack pointer recorded, and the collector scans from there. A CPU with interrupts off (a lock, the GC's allocator) parks once that section ends.
- Tests run with `-smp 4`, and `make test-smp` on 1, 2, 4 and 8 CPUs: busy threads spread over CPUs, and lists stay intact while four threads allocate and collections run.
- [x] Halted CPUs are woken by IPI when a thread becomes ready, and the idle loop runs ready threads before halting.
- [x] Apps see every CPU (`Environment.ProcessorCount`), so the thread pool and `Parallel` use them. `apps/Primes` counts primes sequentially and with `Parallel.For` (numbers under P4, below).
- [x] TLB shootdown before unmapped kernel frames are reused (P4).

**M7 — storage: done; in the host since P3.**
- [x] PCI(e) through ECAM (ACPI MCFG): `pci` in the recovery shell lists the devices and whether the host holds them. The host enumerates through the configuration window (below).
- [x] virtio 1.x PCI transport (capabilities, feature negotiation, split virtqueues, MSI-X) and virtio-blk. `make run` attaches `build/osnet-disk.img`, a 128 MiB FAT32 image built from `disk/` with mtools; test runs boot from copies of it.
- [x] FAT16/FAT32 (`host/OsNet.Storage/FatVolume*.cs`): BPB, cluster chains, long file names, NT lower-case short names. Writing: files and directories are created (long names with unique `~N` aliases), written, truncated, extended and deleted; clusters are allocated in every FAT copy; directories grow. Changes are written through immediately. `make test` keeps the writes of its disk copy and checks it with `fsck.fat` afterwards; the host unit tests check FAT images with it too.
- [x] VFS (`host/OsNet.Storage/Vfs.cs`): `/system` and `/apps` are the boot ramdisk (read-only), `/disk` the FAT volume on the first virtio-blk disk (`Storage:Mounts` in the configuration). The BCL's file ABI (`SystemNative_Open/Read/Write/PRead/PWrite/LSeek/FTruncate/FStat/Stat/Unlink/MkDir/RmDir/OpenDir/ReadDir`, …) runs over it, so `File`, `FileStream`, `FileInfo` and `Directory` work unchanged in apps, for reading and writing. os.net's errno values are the PAL error codes. The host's shell has `ls` and `cat`.
- [x] Apps load from disk: the host's app manager reads `NAME.dll` from `/disk/apps`, with the assemblies it references from there and from `/disk/shared`, and hands them to the engine (P6, above). `apps/DiskHello` ships only on the data disk; `run diskhello` runs it, and `apps` lists disk apps too. Their reflection metadata is built with the image's.
- [x] Rename: `File.Move` and `Directory.Move` (POSIX rename within FAT, replacing a target file; `EXDEV` across file systems). Stat reports a distinct device and inode per file.
- [ ] Timestamps set by apps; a block cache.

**Network in the host (OS-Plan P5): done.**
- The host's PCI enumerator gives virtio-net to a host driver (`net0`), and the network stack is a host service (`OsNet.Network`) over the `INetworkInterface` port; the nucleus keeps no network code. `NetworkService` attaches the interface and gets an address by DHCP in the background; `Network:Dns:Server`/`Port` override the resolver's server.
- The driver's receive thread blocks on its MSI-X line, drains the receive ring and hands each frame from DMA memory to the stack, which wakes the endpoints that changed. Callers sleep on their own socket until it changes: no socket wait polls any more, and app threads no longer run the protocol.
- Sockets are descriptors in the host's one table, with the files and the console. `poll` covers every descriptor; event ports take sockets (others get EPERM, as from epoll). A datagram `MSG_PEEK` works.
- The stack and its resolver exist before the host starts, so loopback sockets work for apps run without it (the kernel's tests, the recovery shell).
- Under TCG on 4 CPUs (`make net-bench`): TCP through the host's echo server 18.1–18.5 MiB/s (4.8–5.7 before), a 100 KB round trip 2.0–2.3 ms (8.3–9.2), loopback 326–341 MiB/s (3.1–3.5); `apps/Web` serves 9,110–9,490 requests/s over eight connections (7,130–7,350) with a median of 0.50–0.70 ms one at a time (0.64–0.72). Small round trips are slower: 56–61 µs over TCP and 74–82 µs over UDP (46–54 and 50–71). Boot to the host's shell is unchanged at 7.4–7.5 s.
- The host unit tests run TCP between two stacks over a cable that loses, reorders and corrupts frames, on a simulated clock; the system test types a command on the PS/2 keyboard through QEMU's monitor.

**Scheduling and locks (OS-Plan P4): done.**
- A run queue per CPU under a spinlock: a thread made ready goes to its last CPU if that one idles, else to an idle CPU with one wake IPI, else back to its last CPU; idle CPUs steal before they halt. Woken threads run before preempted ones with what was left of their waker's slice, and a thread an interrupt wakes runs when the handler returns. Each CPU's timer is one-shot: the running thread's slice end (10 ms) or the CPU's earliest timeout, so idle CPUs are tickless.
- Locks: IRQ-safe spinlocks for the scheduler, every wait object, interrupt lines, console input and the frame allocator; the big kernel lock for the native heap and page tables (since P7 the GC has its own locks). Interrupt dispatch takes neither, and MSI-X vectors go to the CPUs in turn.
- Threads have roles (pool worker, pool gate, timer, socket engine, driver, service, app, nucleus) and their waits kinds (idle park, blocked, sleep, I/O), shown by the thread dump and the recovery shell's `threads`. The pool's idle workers park in the kernel, and the kernel counts pool workers blocked in anything else; a compensation thread reports each change to the pool, so queued work starts within milliseconds when every worker blocks (450–960 ms before).
- Stacks are committed as they grow, by a page-fault handler on its own IST stack, from 8 MiB slots that are pooled; unmapped kernel memory is shot down on every CPU before its frames are reused. A blocked thread costs 4–9 KiB instead of about 265 KiB.
- Small objects come from per-CPU allocation contexts without a lock; memset and memmove use SSE2 (13–15 GB/s and 1.2–1.5 GB/s under TCG, from 1.1 GB/s and 33 MB/s); compilations run in parallel.
- Under TCG on 4 CPUs: `apps/Primes` runs 2.8–3.3x faster in parallel (3.4–3.9x on plain threads; 4.7–4.9x and 6.3–6.4x on 8 CPUs); allocating 48 MiB in small objects takes 300–370 ms sequentially and 155–280 ms on every CPU, against 790–950 and 930–1020 ms before, the collections being the serial part. Roslyn compiles in 31–38 s instead of 70–77 s, and boot reaches the host's shell after 7.7 s (BIOS) and 7.9 s (UEFI) instead of 11.6 s and 13.8 s.

**Capabilities, interrupt lines, storage in the host (OS-Plan P3): done.**
- The nucleus grants hardware as capabilities (`OsNetCap_*`, `src/Kernel/Platform/Capabilities.cs`): a PCI function's configuration space, its memory BARs and MSI-X interrupt lines, DMA memory, port-I/O ranges (minus the ones the nucleus drives) and the framebuffer. A function has one driver at a time; closing it masks its lines, stops its DMA and frees it. The host's classes over them are in `host/OsNet.Drivers/Hardware`.
- Interrupt lines are waits: in interrupt context the nucleus only counts and signals. `InterruptLine.Wait` blocks a thread (with a timeout; -1 once closed); `WaitAsync` completes a task through one dispatcher thread for every awaited line.
- `OsNet.Drivers`: a PCI enumerator walks configuration space and matches drivers to functions; each match becomes a keyed singleton (`disk0`), started on first use and disposed when the host stops. virtio-blk keeps up to 16 requests of 64 KiB in flight, each with its own DMA buffer; a completion thread blocks on the queue's line, drains the used ring and completes blocking or awaiting callers. `devices` in the host's shell lists the functions and their drivers.
- `OsNet.Storage` (FAT, VFS) depends on the block-device port only: one node per directory entry, `Lookup` instead of listing directories, directory listings cached, and a cursor per open file, so sequential I/O continues where it left off and adjacent clusters go to the disk as one request.
- `OsNet.Platform` is the host side of the BCL ABI: the engine binds a BCL P/Invoke to the method marked `[AbiExport(name)]` there, as a plain managed call. Files, the console and sockets share one descriptor table of descriptor objects; sockets themselves stayed in the nucleus until P5.
- The terminal is a host service: line editing over the nucleus's keyboard and serial input, output to serial and to a text screen on the framebuffer, which redraws only the rows a write changed. The nucleus log is serial-only while the host holds the framebuffer.
- What an assembly may bind is decided by where it came from: apps and most of the framework get the app ABI (`SystemNative_*`, `CryptoNative_*`, `OsNetApps_*`), the system assemblies in `/system` also the privileged entry points, and `System.Private.*` the whole runtime contract.
- Sequential reads of a 4 MiB file through `FileStream` (`run diskbench`, under TCG, BIOS): 54–64 MiB/s with 4 KiB reads, 272–308 MiB/s with 64 KiB reads, 341–376 MiB/s with 1 MiB reads, against 2.8–3.1, 12.3–13.2 and 15.5–16.3 MiB/s with the nucleus's driver before. Boot to the host's shell takes 13.5–15.0 s from QEMU start under BIOS and 16.6 s under UEFI: the host JIT-compiles its drivers, FAT and terminal first.
- `make test` starts the host in the background (without its shell) for the tests that need the disk, collects the host's self-tests of its drivers, and finally stops it on request and runs a new one with its shell.

**System host as init (OS-Plan P2): done.** Once the nucleus is up (memory, CPUs, the GC and the engine; until P5 the network too), it runs `OsNet.Host` from the ramdisk's `/system` on the boot thread, as it runs an app.
- `OsNet.Host` (`host/`) is a Generic Host (`Host.CreateEmptyApplicationBuilder`). `IConfiguration` reads the kernel command line (`Shell.MaxFailures=2` is `Shell:MaxFailures`; a bare flag is `true`); `ILogger` writes to the nucleus log (`info: Category: message`), filtered by the `Logging` section; options bind through the configuration binder's source generator.
- The shell is a hosted service: sessions run one after another on a dedicated thread, as getty runs them. `help`, `apps`, `run APP ARGS...`, `start`, `ps`, `stop` (since P6), `echo`, `ls`, `cat`, `time`, `uptime`, `config [SECTION]`, `exit` (a new session starts), `crash` (fails the session on purpose), `recovery`, `poweroff`, `reboot`. A failed session is logged and restarted; after `Shell:MaxFailures` failures (3) within `Shell:FailureWindowSeconds` (60) the host stops with exit code 1.
- When the host returns, for whatever reason, the nucleus takes the console and the framebuffer back (a host thread still reading it sees end of input) and runs its recovery shell, whose `init` starts the host again. The disk is the host's, so the recovery shell runs ramdisk apps only. `poweroff` and `reboot` go through `IPowerControl`: the host stops its services, then the nucleus acts. `IHostApplicationLifetime` is the machine's lifetime: no signals reach init.
- The ports assembly `OsNet.Abstractions` (`framework/`) holds `IAppManager` and `IPowerControl`; `OsNet.Runtime.AppManager` implemented the first over the engine and replaced `AppLauncher` (since P6 the host's `OsNet.Host.Apps.AppManager` does).
- The ramdisk carries the host's closure: `Microsoft.Extensions.Hosting`, the DI container, configuration, logging and options from the ASP.NET Core shared framework (19 assemblies, 1.3 MiB), which the data disk no longer duplicates.
- Boot to the host's shell under TCG (4 vCPUs, no KVM), cold: 11.9–12.9 s from QEMU start under BIOS (kernel entry at 3.1 s, the shell ready 8.8–9.7 s later) and 14.4 s under UEFI (entry at 5.0 s, ready 9.4 s later), against 3.0 s and 5.1 s to the kernel shell before (0.4 s after kernel entry). KVM was not available on the measuring machine. The extra time is JIT-compiling the Generic Host; the persistent code cache (P8) is the answer.

**ASP.NET Core and the Generic Host (OS-Plan P1): done.** Two apps are on the data disk with what they reference of the ASP.NET Core shared framework from the SDK (42 of its 132 assemblies, found at build time by `metadata-gen --closure-in`), less the `Microsoft.Extensions.Hosting` closure, which the system host needs and the ramdisk carries (P2); their reflection metadata is in the image.
- `run web` (`apps/Web`): Kestrel and a minimal API built with `WebApplication.CreateEmptyBuilder`, listening on port 8080. The system test fetches `/` (text), `/json` (`System.Text.Json` over an anonymous type) and `/quit` (a handler that takes `IHostApplicationLifetime` from DI) through the port forward. Routing compiles its request delegates as expression trees, which run on the LINQ interpreter.
- `run generichost` (`apps/GenericHost`): `Host.CreateEmptyApplicationBuilder` with in-memory configuration bound to options, simple console logging, a singleton and a `BackgroundService`, which greets three times and stops the host; start, stop and disposal run cleanly.
- What it took, beyond the engine work below: `SystemNative_GetProcessPath` (`/system/osnet`, so `AppContext.BaseDirectory` is `/system/`), the `PosixSignalRegistration` exports, `MSG_PEEK` on stream sockets (the BCL turns every zero-byte read into a one-byte peek), and `System.Net.WebSockets`, `System.ComponentModel.TypeConverter`/`Annotations` and `System.Diagnostics.Process` in the image.
- Startup under TCG (4 vCPUs, no KVM), everything JIT-compiled cold: `web` listens after 9–13 s and answers its first request about 5 s later (about 12,000 methods compiled in all); `generichost` is started after 7.5 s and done after 9 s (about 6,400 methods), or 1.9 s when `web` ran before it.

**C# compiler on os.net: done.** Roslyn (`Microsoft.CodeAnalysis.CSharp` from the SDK) runs as an ordinary app. `run csc /disk/greet.cs` compiles a top-level-statements program against the framework in `/system` and writes `/disk/apps/greet.dll`; `run greet` then JIT-compiles and runs it. `ee.csc_compiles_and_runs` does both (about 55 s under TCG, almost all of it JIT-compiling Roslyn).
- `run csi` is interactive C#: each line is compiled in the same process and run from memory (`OsNet.Runtime.AppManager.RunImage`, the engine's `OsNetApps_RunImage`); an expression's value is printed. Once Roslyn is JIT-compiled, a line takes one to two seconds under TCG.
- `apps/Csc` and `apps/Csi` host the compiler; they and Roslyn's two assemblies ship on the data disk. Their reflection metadata is in the image, since Roslyn formats enums and finds resources by type name.
- Roslyn needed: `System.Reflection.Metadata`, XML and `CodePages` in the framework set; arrays dispatching `System.Array`'s own interfaces (`ICollection.Count`); hashing; `run APP ARGS...` passing arguments to `Main`.
- Hashing: System.Security.Cryptography's native shim for digests and HMAC (`CryptoNative_Evp*`, `CryptoNative_Hmac*`) is implemented in C# (`Platform/CryptoNative.cs`, `Security/Digests.cs`): MD5, SHA-1, SHA-256, SHA-384, SHA-512, `IncrementalHash`, `HMAC*`. No SHA-3, ciphers or keys.
- Guests get 512 MiB of RAM.

**S1 — RyuJIT in the kernel: done.** RyuJIT (dotnet/runtime `v11.0.0`) is built with kernel flags into `libosnet-jit.a` and linked into the kernel image (`spikes/s1-clrjit/README.md`).

**M4/M5 — execution engine: done.** `run hello` in the shell runs an unmodified top-level-statements `hello.dll`. It prints a string literal and `42`, the latter formatted by JIT-compiled CoreLib code. `run smoke`, `run objects`, `run threads` and `run tasks` exercise the engine further. All the apps are ordinary IL `.dll`s in the ramdisk.

- **Ramdisk.** Limine modules carry the app world's framework as IL: NativeAOT's `System.Private.CoreLib`, every small framework assembly (facades) plus selected larger libraries (`FRAMEWORK_LIBS` in the Makefile), and os.net's own framework pieces (`framework/`). The apps ride alongside. The module list is generated from the staged files.
- **Type system and compiler pieces.** Upstream ILC sources, compiled unmodified into the kernel as two assemblies, as upstream splits them:
  - `src/TypeSystem`: `Internal.TypeSystem`.
  - `src/Compiler`: NativeAOT field layout, MethodTable encoding, JIT-EE types, and ILC's IL provider (intrinsic IL, delegate and array methods).
- **JIT-EE host in C#** (`src/Kernel/Execution`):
  - methods, signatures, tokens, inlining;
  - direct, virtual, interface and constrained calls;
  - fields, statics and thread statics;
  - casting, boxing and allocation helpers;
  - string literals, raw-handle intrinsics;
  - x86-64-v2 instruction sets.
- **Lazy compilation.** Each method has a precode, a stable entry point that direct calls (`call rel32`), vtables, delegates and function pointers all reach. The precode jumps through a cell that the first call patches to the compiled code; once that code is final (optimized), the precode's jump is rewritten as a direct jump to it (`jit.nobind` keeps it indirect). Code goes to a double-mapped code heap (W^X) within rel32 reach of the kernel image.
- **Tiered compilation.** Methods are first compiled at tier 0 (quick JIT, unoptimized); the JIT still optimizes methods with loops at once, since there is no on-stack replacement. A tier-0 method's cell points at a call-counting stub; after 30 calls a background thread recompiles it optimized and repoints the cell. Cold Roslyn compiles in 54 s instead of 75 s under TCG. `notiering` on the kernel command line compiles everything optimized.
- **Types made at run time.** `MakeArrayType`, `MakeGenericType`, pointer and byref types, and types reflection meets only in metadata (custom attribute types, `Type.GetType`) get their MethodTables from the engine, so reflection and compiled code agree on one MethodTable per type. NativeAOT's type loader would build them from ILC's template MethodTables; instead its entry points (`TypeLoaderEnvironment.TryGet...Type...`, `TryGetNamedTypeForMetadata`) compile to calls into `OsNet.Runtime.TypeServices` (`Execution/AppTypeLoader.cs`). Mapping-table lookups match exact types and instantiations rather than canonical forms, as nothing is shared. `MakeGenericMethod(...).Invoke` lists the exact instantiation in the invoke map on request (`TryGetMethodInvokeMetadata` asks the engine first). `System.Text.Json`'s reflection-based serializer round-trips in `apps/Bcl`.
- **JIT failures.** A RyuJIT fatal error (bad IL, an implementation limit) during a compilation fails that method only: the app gets `InvalidProgramException`.
- **Value-type and attribute equality.** As ILC does, structs whose fields cannot be compared bitwise (references, floating point) and attributes with fields get a synthetic `__GetFieldHelper` override, so the default `Equals`/`GetHashCode` compare field by field: strings by value, `0.0` equal to `-0.0`, structs usable as dictionary keys.
- **App types.**
  - MethodTables are built at run time in NativeAOT's dynamic-type format: vtable, interface list, dispatch map, GCDesc and generic composition. The kernel's allocator, GC, casting and interface resolver handle app objects unchanged.
  - Generic code is never shared: every exact instantiation is compiled, so there are no dictionaries or runtime lookups.
- **Statics.**
  - Non-GC statics live in unmanaged memory. GC statics live in pinned, rooted holder objects. Thread statics are per thread, in a block the thread owns and frees when it exits.
  - RVA data is read in place.
  - Lazy and precise `.cctor` semantics as NativeAOT has them: a type with a class constructor has a construction context before its statics, which compiled code tests inline, and the static-base helpers run the constructor through the app CoreLib's `ClassConstructorRunner` (one thread runs it while others wait, cycles are broken, a failure becomes a `TypeInitializationException` that every use rethrows).
- **Exceptions.**
  - Each JIT-compiled function and funclet gets a frame description with the JIT's CFI unwind codes, plus an LSDA in ILC's format. The kernel's dispatcher therefore handles app frames like AOT frames.
  - Typed catch, filters, finally and fault all work. Hardware faults in app code (#DE, null #PF) become app-world exceptions.
  - Exception-object callbacks follow the exception's domain.
  - A method that cannot be compiled (its assembly, type or member does not load, or the JIT fails) throws the matching app exception (`FileNotFoundException`, `TypeLoadException`, `MissingMethodException`, ...) at the call; the kernel carries on. `apps/Missing` calls into an assembly left out of the image and catches it.
- **Binding without IL.**
  - `[RuntimeImport]` binds to the app CoreLib's own `[RuntimeExport]`, else to a kernel export.
  - P/Invokes bind by entry point: to the host's `[AbiExport]` implementation, the engine's, a privileged nucleus entry point (system assemblies only), or a kernel export (the app ABI).
  - The export table is generated at build time (`tools/gen-export-table.sh`). It includes musl's libm, which the JIT also uses.
- **Threads.**
  - `System.Threading.Thread` runs on kernel scheduler threads. Thread creation, the entry point, the stack size and the exit callback bind per domain, so the app cannot replace the kernel's callbacks.
  - `[UnmanagedCallersOnly]` methods compile with reverse P/Invoke frames.
  - `Interlocked`, `lock`/Monitor under contention, and `Join` work.
- **Tasks.** The thread pool, `Task.Run`, `WaitAll`, `async`/`await` and `Task.Delay` (the timer queue) work. Runtime-async methods (.NET 11's `MethodImpl.Async`, used by the framework and by apps built with `runtime-async=on`) compile through ILC's async variants, Task-returning thunks and resumption stubs; continuation types get MethodTables sized by the JIT's GC map (`Execution/ContinuationLayout.cs`). Timed futex waits and the CMOS real-time clock back them; the clock gives `DateTime.UtcNow`.
- **Console input.**
  - Apps use the framework's own `System.Console` (its Unix layer). Descriptors 0, 1 and 2 are the console as a character device (`host/OsNet.Platform/Descriptors.cs`): reads return a line at a time from the terminal's line editor, which echoes and edits; writes decode UTF-8. It reports itself as no terminal, so System.Console treats input as a stream: `ReadLine` works, `ReadKey` does not. Synchronized methods (`SyncTextWriter`) use the monitor helpers.
- **Fault containment.**
  - App entry points run inside `OsNet.Runtime.AppHost`. An exception the app does not handle is reported, the app exits with 255, and the kernel and the shell carry on.
  - On any other app thread (its own threads, thread-pool workers, timers, the finalizer), an exception nothing catches is caught at that boundary (`ExceptionHandling.SetUnhandledExceptionHandler`): the thread unwinds, running its `finally` blocks, and the app whose code threw ends with 255 and is stopped (`run fault thread`, `run fault pool`, P6).
  - A P/Invoke with no os.net export binds to a stub that throws `EntryPointNotFoundException` only if called.
- **SIMD.** Hardware-intrinsic classes are recognised as ILC recognises them, including nested `X64` classes. Vectorised CoreLib text and number code runs.
- **Diagnostics.** In test mode a watchdog dumps every thread's stack after 300 s, naming JIT-compiled frames, with each thread's role and wait. Each test logs its duration. Ctrl+\ on the console (serial or keyboard) dumps every thread's stack at any time; the system test sends it when a step fails.
- **App domain setup.** At domain creation the app CoreLib's AppContext switches are set as a runtimeconfig would set them: resource keys, invariant globalization, no EventSource.
- **Delegates.**
  - Construction goes through NativeAOT's `Delegate.Initialize*` methods, chosen as ILC's DelegateCreationInfo chooses them. The JIT calls these as alternate constructors.
  - Delegate types carry ILC's synthetic methods (invoke thunks, the `GetThunk` override), so open static, closed instance, virtual (`ldvirtftn`) and multicast delegates all work.
- **Generic virtual methods.** Calls go through `CORINFO_HELP_GVMLOOKUP_FOR_SLOT` with a cell naming the method. The kernel resolves the override (class, interface, explicit, variant) on the object's type and returns the exact instantiation's entry point; the cell caches the targets of the first few receiver types, and a global cache serves the rest and `ldvirtftn`.
- **Default interface methods.** Dispatch maps carry ILC's default entries; the implementations sit in a sealed vtable (relative pointers, in the code heap). Reabstracted and diamond cases throw as in NativeAOT.
- **Multi-dimensional arrays.** Allocation goes through CoreLib's `Array.Ctor`; `Get`/`Set`/`Address` are JIT intrinsics, with ILC's array method IL as the fallback.
- **Reflection.**
  - The app world runs NativeAOT's own reflection stack (`System.Private.TypeLoader`, `System.Private.Reflection.Execution`), initialised at domain creation as ILC's startup code does.
  - Its data comes in ILC's format. `tools/MetadataGen` runs upstream's `MetadataTransform` on the host over every assembly in the image (complete metadata with type, method and field handle maps; about 14 MiB with the disk apps, Roslyn and the ASP.NET Core assemblies the disk carries). The kernel serves it through the blobs of one run-time type manager.
  - ILC's mapping tables (type map, invoke map) are not built, since types keep appearing at run time. The type loader's lookups are redirected to the engine instead: a type's metadata handle and back, `Activator`'s default constructor, what `MethodInfo.Invoke` calls (the method's entry point and ILC's dynamic-invoke thunk for its signature), and `Delegate.Method`. `ldtoken` of a method or field yields ILC's handle layout, so expression trees and `GetMethodFromHandle` work.
  - Working: `GetType()`, `Type.Name`/`Namespace`, `Enum.ToString`/`Parse`, `[Flags]`, `IsDefined`, generic type definitions, member listing, `PropertyInfo.GetValue`, `MethodInfo.Invoke` (a virtual or abstract method reaches the receiver's override through a small virtual-call stub), `Activator.CreateInstance`, `Delegate.Method`, expression trees (interpreted).
- **Stack traces.** `Exception.ToString()` and `StackTrace` name JIT-compiled frames (`at Namespace.Type.Method(ParameterTypes)`). os.net's own `System.Private.StackTraceMetadata` (`framework/`) replaces NativeAOT's: instead of ILC's tables, it asks the engine, which records what it compiled where. There are no line numbers yet. Unhandled app exceptions are reported with their stack trace.
- **Interface dispatch cache.** `RhpInterfaceDispatch` probes CoreLib's dispatch cache before resolving, as upstream's stub does, so polymorphic interface calls stay off the slow resolver. `RhpDispatchResolve` does the same for generic virtual methods in kernel code.
- **Randomness.** `SystemNative_GetCryptographicallySecureRandomBytes` reads RDRAND; without it the call fails, as there is no other entropy source yet.
- **BCL conformance.** `apps/Bcl` (`ee.run_bcl`) runs about 80 checks: collections, arrays through their collection interfaces, hashes and HMAC, LINQ, formatting, strings, spans, records, tuples, iterators, pattern matching, default and static abstract interface members, multi-dimensional arrays, exceptions, closures, math, dates, GUIDs, encodings, `BigInteger`, concurrent and immutable collections, `Uri`, `Regex`, reflection, GC under allocation pressure (about 400 MB through 512 MiB of RAM), `WeakReference` and finalizers. Checks of known gaps would be reported as `gap`; there are none at present.
- [ ] Not yet (scheduled in [OS-Plan.md](OS-Plan.md) §6):
  - on-stack replacement;
  - hardware isolation (ring 3) for untrusted apps, and quotas: an isolated app is kept apart by its type universe (P9);
  - `Console.ReadKey` and colours (a terminal mode for the console).
  - TLS for Kestrel and `HttpClient` (no crypto provider yet), and signals: `PosixSignalRegistration` registers, but nothing raises SIGINT or SIGTERM.

## Prerequisites

- .NET SDK 11.0.100 (pinned in `global.json`).
- Fedora packages:

  ```
  qemu-system-x86-core edk2-ovmf xorriso clang lld llvm mtools dosfstools python3 git curl
  ```

  Optional: `gdb`.
- Fetched automatically on first build:
  - the ILCompiler and NativeAOT runtime packages, from NuGet at the SDK's runtime version;
  - dotnet/runtime sources `v11.0.0`, pinned by commit in `tools/fetch-runtime-sources.sh`. RyuJIT, the type system and the metadata generator are built from them;
  - musl 1.2.5 (libm), `tools/fetch-musl.sh`;
  - Limine 12.11.1, pinned with SHA-256 in `tools/fetch-limine.sh`.

## Build and run

| Command | Effect |
|---|---|
| `make` | Build `build/osnet.iso`; on the way, one headless boot of the image (`jitcache.train`) compiles the boot set for `/system/osnet.jitcache` |
| `make run` / `make run-uefi` | Boot in QEMU; serial on the terminal |
| `make test` / `make test-uefi` | Headless boot of the test image (kernel command line `test`): runs the in-kernel suites and exits 0 iff all pass. On failure, panic stacks are symbolised. `TESTS=<prefix>` runs only the tests whose names start with the prefix, e.g. `make test TESTS=ee.run_bcl`. |
| `make host-test` | Host-side unit tests (`tests/HostTests`) for hardware-independent kernel and host logic, FAT over images mkfs.fat builds |
| `make system-test` / `make system-test-uefi` | Boots the normal image and drives the host's shell and the recovery shell over serial (`tools/system-test.py`) |
| `make check` | The full gate: host tests, plus kernel and shell tests under BIOS and UEFI, and the virtio-gpu test. Smaller tiers (OS-Plan.md §7): `make unit`, `make kernel`, `make e2e`, `make check-fast` (unit + kernel), `make matrix` (UEFI, SMP, GC stress); `ONLY="run text3d"` limits the system tests to matching shell steps |
| `make gpu-test` | Boots the normal image with virtio-vga and checks the virtio-gpu driver (`tools/system-test.py --gpu`): the console and colour bars through QEMU's `screendump`, the cursor, a mode change asked for through QEMU's VNC server, the recovery shell back on VGA, and present timings (`gpu bench`) |
| `make run GPU=2d` | Boot with virtio-vga instead of the standard VGA: the host's virtio-gpu driver shows the console in QEMU's window, and resizing the window changes the mode (`tools/qemu.sh --gpu=2d`) |
| `make run GPU=venus` | Boot with virtio-gpu-gl, Venus and a 1 GiB host-visible region in a GTK window with GL (`tools/qemu.sh --gpu=venus [--hostmem=SIZE]`); no VGA, so boot is on serial until the host shows the console. Needs KVM and a host GPU |
| `make venus-test` | Opt-in, the GPU harness: the shell's `gpu` 3D commands, the Vulkan samples, the presented triangle (read back through QEMU's VNC server), a window resize under a swapchain, every scene compared with its reference image off screen, from the swapchain and from the scanout (mismatches and difference maps in `build/gpu-harness`), and the submission, copy, pacing and present timings judged against `tests/gpu-baseline.json` (`tools/system-test.py --venus`, `tools/gpu_harness.py`); then the kernel and host self-tests (`host.virtio_gpu_*`: capsets, contexts, a Venus round trip, blobs, fence order, errors; `host.vulkan_*`: the compute samples, an app stopped with GPU work in flight or with a live swapchain, device loss), on virtio-gpu-gl with egl-headless. Needs KVM, a host GPU's render node and QEMU with Venus; skips without |
| `make ui-reference` | Renders the UI engine's Chromium references (`tests/ui-reference`): a screenshot and the geometry of every element and text line of each page in `tests/ui-reference/pages`, with the vendored fonts only; `PAGES="02-text"` for some. Look at them before committing; `make ui-reference-check` renders again and reports drift |
| `make gpu-reference` | Renders the harness's reference images (`tests/gpu-reference`) with the sample apps on stock .NET and the host's own Vulkan driver; `SCENES="cubes"` for some. Run on purpose, and look at the images before committing them |
| `make gpu-baseline` | Makes the last Venus run's measurements (`build/gpu-harness/measured.json`) the baseline (`tests/gpu-baseline.json`); refuses an incomplete run or one measured on a busy host unless `FORCE=1` |
| `make venus-protocol` | Regenerates the Vulkan types and Venus encoder (`host/OsNet.Vulkan/Generated`) from `third_party/venus-protocol` and `tools/venus-subset.txt` (`tools/gen-venus.py`); `make host-test` fails when they are stale |
| `make test SMP=8` / `make test-smp` | The in-kernel suites on 8 CPUs; on 1, 2, 4 and 8 CPUs one after another (logs `build/serial-bios-smpN.log`). `SMP` applies to `run` and the system tests too. |
| `make test-gcstress` | The runtime, GC, threading, exception and type suites, the engine's apps and unloading with a collection every `GCSTRESS` allocations (2000; generations 0, 1 and 2 in turn) and the GC's heap verification after each (`gcstress=N gc.HeapVerify=1` on the kernel command line). `TESTS` takes comma-separated prefixes. |
| `make test TESTS=bench SMP=4` | Scheduling benchmarks (`bench.*`, `apps/SchedBench`): prime counting on `Parallel.For` and on plain threads, parallel allocation, queued work behind blocked pool workers, bytes per blocked thread, memset/memmove. The plain suites skip them. |
| `make net-bench` | Boot time to the host's shell, `net bench` (TCP throughput through the host's echo server and over loopback, round trips) and apps/Web's HTTP latency and throughput through the port forward |
| `make run CMDLINE=jitcache=off` | Boot without linking cached code (`jitcache-trace` logs what a cache image refuses and what cannot be cached) |
| `make test PROFILE=1` | Also samples every CPU at each timer tick (instruction address and two callers) and reports at the end; `tools/profile-report.py build/serial-bios.log build/kernel/osnet-kernel.elf` sums the samples per function. |
| `make run CMDLINE=crash` | Boot with a kernel command line. `crash` triggers a deliberate page fault to show the panic path. |
| `make debug` | Boot paused, with the GDB stub on `:1234` (`gdb build/kernel/osnet-kernel.elf -ex 'target remote :1234'`) |
| `tools/venus-guest.sh` | The Venus reference (GPU-Plan.md V0): a Fedora Cloud guest (downloaded into `.tmp/venus/`) with QEMU's Venus device prints `vulkaninfo --summary` and checks host-visible memory, then powers off |

KVM is used when `/dev/kvm` is accessible; otherwise QEMU falls back to TCG.

## Layout

```
apps/         IL apps for the ramdisk (plain SDK projects)
disk/         files for the FAT32 data disk image
boot/         asm shim (entry, privileged instructions), linker script, Limine config
native/jit/   C/C++ glue that lets RyuJIT run in the kernel
native/gc/    C++ glue for upstream's standalone GC (GCToOSInterface, IGCToCLR) over the kernel's C#
third_party/  vendored data: Terminus font (OFL-1.1); venus-protocol's XMLs, parser and analysis with vk.xml (MIT), for tools/gen-venus.py
spikes/       reproducible feasibility spikes (S1: freestanding RyuJIT)
src/Kernel/   kernel (C#): Arch/X64, Boot, Memory, Runtime, Threading, Time, Console, Drivers (PCI window, PS/2, serial), Security,
              Platform (the capabilities, and the BCL ABI the nucleus still serves), Execution (the engine), Diagnostics, Testing
src/TypeSystem/  upstream ILC type system (ILCompiler.TypeSystem), built from the pinned runtime sources
src/Compiler/    upstream ILC compiler-side pieces: field layout, MethodTable encoding, JIT-EE types, IL provider
src/MetadataTransform/  upstream ILC reflection metadata generator and NativeFormat writer
framework/    os.net's own framework assemblies: the ports (OsNet.Abstractions), the app API (OsNet.Runtime), the
              revocable-proxy generator (OsNet.Generators, build time), and replacements substituted by name
              (System.Private.StackTraceMetadata)
host/         the system host (OsNet.Host: its app manager in Apps/), the Generic Host the nucleus starts at boot, and its system assemblies:
              OsNet.Drivers (capabilities, PCI, virtio-blk, virtio-net, virtio-gpu, text screen), OsNet.Storage (VFS, FAT),
              OsNet.Network (IPv4, TCP, UDP, DHCP, DNS), OsNet.Platform (BCL ABI); and OsNet.Vulkan (the Vulkan front end, its window system,
              its backend interface, the Venus backend and its generated encoder)
tests/        host-side unit tests (kernel sources compiled against the real BCL; host-world assemblies as they are); the GPU
              harness's reference images (gpu-reference) and performance baseline (gpu-baseline.json)
tools/        build, run and symbolisation helpers; MetadataGen (host-side reflection metadata for the image); gen-venus.py
              (Vulkan types and Venus encoder), venus-vectors (reference streams), spirv-cs.py (shaders into IL), gpu_harness.py
              (reference images, their comparison, baselines)
```

## Pipeline

C# → IL → x86_64 object (`dotnet publish`: stock NativeAOT, `NativeLib=Static`, x86-64-v2; NativeAOT's C++ runtime is not linked) → `ld.lld` with the asm shim and `boot/linker.ld` → Limine hybrid ISO (`xorriso`).

## Kernel-world rules (current)

The kernel world runs the real System.Private.CoreLib and BCL on its own runtime. These rules apply to code compiled into the boot image. In the target architecture that is only the nucleus (OS-Plan.md §5.1); app and host code is ordinary .NET.
- **Garbage collection.** Upstream's generational, compacting GC (stop-the-world). Kernel-world finalizers do not run.
- **GC roots.** Only thread stacks, saved registers, TLS blocks, statics, GC handles and thread arguments are roots. Stacks, registers, TLS and thread arguments are scanned conservatively, which pins what they point at; everything else may move. An object referenced only from unmanaged memory must also be reachable from a root, and must not move under the code that holds its address: copy what native code keeps (as the engine does for RyuJIT), or pin it.
- **No GC under the kernel lock.** Code holding the kernel lock or a spinlock must not reach the GC's slow path (a managed allocation that refills, a lazy class constructor): that panics. Allocate before taking the lock.
- **Exceptions.** They work in thread context, including `NullReferenceException` and `DivideByZeroException` raised by CPU faults. An unhandled exception panics the kernel.
- **No managed code before module start.** Code that runs before `Modules.Initialize` must not touch reference-type statics; CoreLib's `InitializeModules` sets them up.
- **Faults with interrupts off.** A null dereference or division by zero inside an `InterruptGuard` section (or anywhere interrupts are disabled) panics instead of throwing: unwinding past the guard would leave the kernel lock held.
- **Threads.** In the kernel world, `System.Threading.Thread` is not wired to kernel threads (`SystemNative_CreateThread` is bound for apps only). Use `Scheduler.Create`. `lock`, `Monitor` and `[ThreadStatic]` work. A blocked thread costs about 9 KiB: stacks are committed as they grow.
- **Globalization** is invariant. The kernel world has no files: the file system is the host's.

Interrupt handlers have further constraints:
- They run with interrupts disabled, on the interrupted thread's stack (#DF, NMI, #MC and #PF use IST stacks; #PF because stacks grow by page faults).
- The timer handler, and any handler that wakes a thread on its CPU, may switch threads on return.
- They must not allocate or block. They take only IRQ-safe spinlocks (`Threading/SpinLock.cs`), or the kernel lock in device handlers: interrupts arrive only in code that holds neither. The kernel lock is never taken under a spinlock.

RyuJIT treats allocation helpers as free of observable side effects. It may reorder a `new` relative to neighbouring calls and loads, so runtime-internal counters cannot be used to observe individual allocations.

ILC devirtualises interface calls when whole-program analysis allows. Tests that must exercise runtime dispatch need receivers it cannot predict (see `TypeSystemTests`).

## License

os.net is under the [MIT License](LICENSE). The third-party components it builds on are listed with their licenses in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

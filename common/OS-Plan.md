# os.net — Plan

os.net is an x86-64 operating system built the way a clean ASP.NET Core application is built. A small ahead-of-time compiled **nucleus** brings up the machine and hosts the .NET runtime and JIT. Everything else runs as ordinary JIT-compiled .NET code wired together by dependency injection, including drivers, file systems, networking, the shell and apps. IL is the executable format. There are no processes, no POSIX ABI and no native user code.

- What is built and working: [README.md](../README.md).
- Known defects and cleanups, with the phase each belongs to: [Tech-Debt.md](Tech-Debt.md).
- Threads, the thread pool and async, analysis and design: [Scheduling-Plan.md](../1-boot/threading/Scheduling-Plan.md).
- Background research and measurements (a dated snapshot): [OS-Research.md](OS-Research.md).

Paths cited below are in this repository unless they name dotnet/runtime.

---

## 1. Principles

These are the goals the design answers to. Each is followed by the refinement that makes it buildable.

1. **Minimal bootstrap; everything else is regular .NET.** Only what cannot be JIT-compiled, or must run before the JIT exists, is compiled into the boot image. That means memory, the GC, trap handling, CPU bring-up, the scheduler core and the execution engine itself. Drivers, services and apps are IL, loaded and compiled at run time.
2. **Official sources first; author glue in C#.** For hardware, the official source is the specification, and code cites it (§5.2). We take components from dotnet/runtime wherever one fits, unmodified and pinned to one release. That covers RyuJIT, ILC's type system, NativeAOT's managed runtime layer, CoreLib and the BCL, and later the standalone GC (§3.13). We write only what binds them to bare metal: the JIT-EE host, the OS ABI, the unwinder, and the GC's glue. Upstream C/C++ is acceptable inside the nucleus, as RyuJIT already is. We don't author new native code beyond thin glue.
3. **The runtime owns the machine.** It gets all RAM and all cores, since nothing else on the system needs them. Memory management and scheduling are therefore simpler than on a general-purpose OS, though not absent:
   - paging stays for the null page, guard pages and W^X;
   - collection and compaction stay because garbage and fragmentation still accumulate;
   - a small preemptive scheduler stays because BCL code blocks.
4. **Async where it pays; blocking where it is simpler.**
   - **Use async** where waits fan in: many concurrent requests, sockets, timers, and app-facing APIs. There, async saves threads and composes.
   - **Block** where a thread has nothing else to do while it waits. Examples: a driver's receive loop waiting on its one interrupt line, the tier-up compiler, the finalizer, nucleus internals. A blocking wait there is simpler and no slower.
   - **The rule** is the sane level, not async everywhere. An API that apps call is async when the operation can take long. Its implementation may still block a dedicated thread underneath.
   - **Threads.** Kernel threads stay cheap enough that a dedicated thread per driver loop is fine. The thread pool runs everything else.
5. **Interrupts are .NET waits.** A device interrupt does the minimum in interrupt context: acknowledge, then signal. Managed code sees the signal as an ordinary wait: a blocking `Wait()` for a dedicated driver thread, or a `WaitAsync()` awaitable where completions fan into async callers. CPU exceptions (page faults, divide errors) remain the hardware mechanism behind .NET's own exceptions.
6. **Composition by dependency injection.** The OS boots as a Generic Host. Drivers are services: singletons per device, with scoped handlers where a per-request lifetime fits. OS services (files, terminal, network) are services layered over drivers. A component receives exactly the services it asks for, which makes DI double as capability passing.
7. **Apps are hosted components, not processes, in one shared runtime.** An app runs in its own DI scope, with its own load context, its own scheduler context and its own cancellation token.
   - Apps can pass each other ordinary managed objects (services, data, delegates), not only messages. That is the benefit of a shared runtime and is kept on purpose.
   - The app unit is the seed of isolation: lifetime, ownership and fault containment. It is not a memory boundary.
   - How objects cross between apps without breaking unload or stop was settled in P6: shared types only, services and callbacks through revocable proxies (§3.11).
   - Apps are trusted, native apps of this one runtime by default, for performance. An opt-in isolated mode exists for later use with untrusted code (P9): a type universe of its own, reaching the same contracts through proxies that copy instead of forwarding (§3.11).
8. **Hexagonal structure.** Ports are interfaces in a contracts assembly that depends on nothing os.net-specific. Adapters are drivers, platform code and the BCL ABI. OS service logic (FAT, TCP/IP) depends only on ports, so it is testable on stock .NET.
9. **Above the platform layer, everything is just .NET.** The layers are:

   AOT kernel (nucleus) → JIT kernel (system host) → JIT drivers and OS services → managed apps.

   - Only the layers below the apps are os.net-specific.
   - Apps, and the libraries they use, run unchanged on any .NET runtime: os.net, Linux, Windows.
   - They reach the system only through three things:
     - .NET's standard APIs, which os.net implements through the BCL ABI;
     - Vulkan's API;
     - the contracts assembly, whose services may be absent.
   - Dependencies point down the layers only. The rules are in §3.14 (D64).

**Non-goals for now:**
- POSIX or Linux compatibility, and native (non-IL) user code;
- multiple users, a window system or compositor (the UI shows one full-screen document at a time, [UI-Plan.md](../4-apps/ui/UI-Plan.md)), globalization (invariant mode);
- `Reflection.Emit`;
- hardware memory isolation between apps: an isolated app is kept apart by its type universe, not by page tables (see §3.11).

## 2. Where we are

Milestones M0–M7 are done: boot on BIOS and UEFI, CPU and memory, console, the C# runtime and GC, the execution engine (JIT, tiering, reflection, runtime-async), SMP, storage and networking. They are described in [README.md](../README.md). The system runs Roslyn (`csc`, `csi`), `HttpClient`, `System.Text.Json`, ASP.NET Core (Kestrel with a minimal API) and the Generic Host as apps (P1). Boot hands over to the system host, a JIT-compiled Generic Host whose shell is a hosted service; the kernel shell remains as the recovery shell (P2). Storage runs in the host: a PCI enumerator matches drivers to devices it reaches through nucleus capabilities, virtio-blk, FAT and the VFS are host services, the file part of the BCL ABI is host code over one descriptor table, and the terminal draws on the framebuffer from the host (P3).

Since P4 the scheduler has a run queue per CPU, one-shot timers and the pool's blocking compensation in the kernel; blocked threads cost under 10 KiB, and compilations run in parallel. Since P5 virtio-net and the IPv4 stack are host services too, and sockets are descriptors of the host's table: the nucleus has no device drivers left beyond the console's. Since P6 apps are scoped components: each runs in a load context of its own, is stopped by cancellation, releases what it opened, is unloaded once nothing references it, and shares services with other apps through revocable proxies. Since P7 the collector is upstream's: generational and compacting over a whole-RAM heap, with conservative stack roots. Since P8 JIT-compiled code is cached: the boot set ships compiled in the ramdisk, the host keeps the rest on the disk, and tier-0 code is freed once replaced. Since P9 an opt-in isolated mode exists, reserved for later use with untrusted code: an app can run in a type universe of its own, with its own copies of CoreLib and the framework, reaching shared services through the same contracts by copy, and be torn down whole when it ends. Apps are not heading there: the primary model stays trusted apps sharing objects in one runtime (D34).

**The remaining gaps are precise roots and hardware isolation.** Stacks are still scanned conservatively, which pins what they point at and keeps stop cooperative (D38); isolated apps run in ring 0 in one address space, kept apart by their type universe.

| Area | Today | Target |
|---|---|---|
| Boot image | Nucleus only: storage and the terminal moved out in P3, the network in P5 | Nucleus only |
| Services | Storage, the network, drivers and the terminal are DI services in the host, behind ports (P3, P5) | DI services in the host world behind ports |
| BCL ABI (`SystemNative_*`) | Files, the console and sockets: host adapters over one descriptor table whose descriptors belong to the app that opened them (P3, P5, P6) | Thin adapters onto host services; descriptors owned per app scope |
| Interrupts | Interrupt-line capability with blocking and awaitable waits; virtio-blk's completion thread and virtio-net's receive thread block on their lines (P3, P5) | Every driver in the host on its lines |
| Scheduling | Per-CPU run queues under spinlocks, one-shot timers, kernel-aware pool compensation, demand-committed stacks (P4) | Finer locks where measurement shows contention |
| Apps | Scoped components: load context, container, cancellation, descriptors; unloaded when unreferenced; services shared through revocable proxies (P6); an opt-in isolated mode (own type universe, copying proxies) reserved for later use (P9) | Trusted apps sharing objects, for performance; isolation opt-in only |
| GC | Upstream's standalone GC: generational, compacting, regions over a whole-RAM heap; conservative stacks, which pin (P7) | Precise roots; parallel collection |
| Boot cost | Kernel code precompiled; the boot set's code cached in the ramdisk, the rest of the host's and apps' on the disk (P8) | Host and drivers JIT-compiled; persistent code cache |

The reviews behind this plan also found correctness defects. Examples are an idle wake-up race, unsynchronised JIT frame tables, FAT nodes going stale after unlink, and a DHCP parser that can panic the kernel. They are listed in [Tech-Debt.md](Tech-Debt.md) and scheduled into phase P0 or into the phase that rewrites the affected code.

## 3. Target architecture

```
┌──────────────────────────────────────────────────────────────────────┐
│ Apps: IL assemblies, each a hosted component in its own scope         │
│   own load context · TaskScheduler · CancellationToken · descriptors  │
├─ contracts: shared types · by reference, or by copy if isolated §3.11 ┤
│ Host world (JIT): Generic Host = composition root, "init"             │
│   OS services: VFS + FAT · TCP/IP + DNS · terminal · app manager      │
│   drivers: virtio-blk · virtio-net · PCI enumerator · (later NVMe…)   │
│   BCL ABI adapters: SystemNative_* / CryptoNative_* → services        │
│   own copy of CoreLib + BCL + Microsoft.Extensions.*                  │
├────────────── ports: OsNet contracts assembly (interfaces only) ──────┤
│ Nucleus (AOT boot image, C#)                                          │
│   memory: frames, paging, kernel VA · GC heap and collector           │
│   CPUs: GDT/IDT, traps, APIC, SMP, scheduler core, timers             │
│   execution engine: type system, JIT-EE host, RyuJIT, code heap       │
│   capabilities: MMIO · DMA · interrupt lines · port I/O · PCI config  │
│   boot log (serial) · recovery shell                                  │
├──────────────────────────────────────────────────────────────────────┤
│ asm shim (entry, ISR stubs, context switch, Rhp* stubs) · RyuJIT C++  │
│ Limine (BIOS + UEFI) · x86-64                                         │
└──────────────────────────────────────────────────────────────────────┘
```

### 3.1 Nucleus

**What stays ahead-of-time compiled:**
- what the JIT needs in order to run: memory, the GC, the execution engine, the native heap and RyuJIT;
- what runs before any managed world exists: CPU bring-up and boot-module parsing;
- what runs in interrupt context or under the scheduler lock: trap dispatch, context switch and stop-the-world.

Everything else is a candidate to leave the boot image. The test for each piece is: *does it need to run before the host world exists, or in interrupt context?*

**What the nucleus provides:**
- **Capabilities.** It exposes hardware as capability objects rather than raw addresses (§3.4), and it grants them to the host's driver framework. It enumerates no devices on the host's behalf beyond what boot needs. It keeps ACPI table discovery and the PCI configuration window, which serve both early boot and the host enumerator.
- **Boot log and recovery shell.** It keeps a serial log and a recovery shell. If the host world fails to start or dies, the machine still answers on serial. The framebuffer console becomes a host service once the host is up. Until then, early output is serial only, or a minimal framebuffer writer.
- **Kernel-world rules (§5.1).** The nucleus is the only place they apply. Host code is ordinary .NET.

**Size goal.** The nucleus shrinks as phases P3–P5 move code out. Execution, Runtime, Memory, Arch and Threading are about 11k lines and stay. P3 moved FileSystems, virtio-blk and the file ABI out (about 1.8k lines) and added the capabilities (about 0.5k); P5 moved Net, the virtio-net driver, its virtio transport and the socket ABI out (2.9k lines).

### 3.2 Host world and boot sequence

The host world is an app world like the one apps use today: its own CoreLib and BCL compiled from IL, plus `Microsoft.Extensions.*`. Apps share this world and its runtime by design (§3.11).

**Boot sequence:**
1. Limine loads the nucleus, then the nucleus initialises memory, CPUs, the GC and the execution engine. This is today's boot up to `Modules.Initialize` plus SMP.
2. The nucleus creates the host domain and runs the host entry point (`OsNet.Host`, an IL assembly in the boot ramdisk), as it runs an app today.
3. The host builds a Generic Host:
   - configuration comes from the kernel command line;
   - logging goes to the nucleus log;
   - the driver framework enumerates devices through nucleus capabilities and registers driver services;
   - OS services register on top of the drivers;
   - the shell and auto-started apps are hosted services.
4. `IHostApplicationLifetime` maps to shutdown and reboot.

**The boot ramdisk must carry the host's closure.** That means CoreLib, the BCL subset, `Microsoft.Extensions.DependencyInjection`/`Hosting`/`Logging`/`Options`/`Configuration`, the host, and every driver and service needed to reach the data disk. The disk is mounted *by* the host, so nothing on the disk can be needed to start it. Today the DI container and Hosting implementations are in the ASP.NET Core shared framework, which is on the data disk. They move to the ramdisk.

### 3.3 The nucleus–host boundary

There are two directions:
- **Host to nucleus.** The host calls capability operations: map an MMIO region, allocate DMA memory, bind an interrupt line, read PCI configuration. These are P/Invokes bound to nucleus exports, which is today's mechanism for `SystemNative_*`. They are wrapped in host-side classes implementing the port interfaces, so no driver sees a P/Invoke.
- **BCL to host services.** Unmodified BCL code calls `SystemNative_Read`, `SystemNative_Socket` and so on. These calls must reach host services.

**Options for the BCL-to-host path:**

| Option | Trade-off |
|---|---|
| A. The nucleus keeps the exports and calls the host through function pointers the host registers at start | Works with the P2 binder. Each call crosses from app code to the nucleus and back into app code: two transitions plus a dispatch table. The ABI stays split between two places. |
| **B. The engine binds BCL P/Invokes directly to host methods** that declare which entry point they implement | **Chosen (D18).** One managed-to-managed call, so the ABI lives next to the service it adapts. The binder (`Execution/NativeBinding.cs`) already resolves P/Invokes per entry point; it gains a source. The target methods need a calling convention compatible with the P/Invoke call site. The implementer decides between `UnmanagedCallersOnly` targets and a direct managed binding that skips the transition. |

Whichever is chosen, an entry point that nothing implements keeps today's behaviour: it binds to a stub that throws `EntryPointNotFoundException` when called.

### 3.4 Ports and capabilities

**Ports** live in a contracts assembly (name to decide). It contains interfaces and data types only, and depends only on the BCL and `Microsoft.Extensions.*.Abstractions`. Initial set, grounded in today's code:

| Port | Today | Notes |
|---|---|---|
| Block device | `Drivers/Storage/IBlockDevice.cs` (exists) | Becomes async, with multiple requests in flight |
| Network interface | `INetworkInterface` (exists, P5): `Send` copies a frame and never blocks; received frames go to an `IFrameReceiver` on the driver's thread, each batch ended by `Flush` | Several interfaces; offloads |
| File system / VFS node | `FileSystems/Vfs.cs` `VfsNode` | Needs a `Lookup(name)`; today path resolution enumerates whole directories |
| Terminal | `Console/ConsoleInput`, `FramebufferConsole`, `ConsoleDevice` | Line-mode and key-mode input; output with dirty-row flushing |
| Display surface | `IDisplaySurface` (exists, GPU-Plan V1): the firmware framebuffer or a virtio-gpu scanout; apps borrow the screen through `IScreen` (V3) | Rows of 32-bit pixels, damage presents, modes the display asks for; grows into GPU-Plan §4.0's presentation port |
| Clock and timers | `Time/*` | Use `TimeProvider` rather than inventing a port |
| Logging, configuration | Nucleus `Log`, `Boot/CommandLine` | Use `ILogger` and `IConfiguration` |

**Capabilities** are the nucleus-granted resources a driver needs, as in Singularity and Fuchsia:
- an MMIO region (mapped uncached, accessed with volatile reads and writes at register width), or a BAR's memory mapped write-combining or write-back (D47); every mapping is checked against the BAR's size, sized at enumeration;
- a DMA buffer pool (physical frames, never the GC heap);
- an interrupt line (an MSI-X vector or legacy IRQ);
- a port-I/O range;
- a PCI function's configuration space.

Since P3 they are nucleus handles (`1-boot/devices/capabilities/Capabilities.cs`, the `OsNetCap_*` entry points) behind host classes (`3-system/common/OsNet.Drivers/Hardware`: `PciFunction`, `MmioRegion`, `DmaBuffer`, `InterruptLine`, `PortRange`), plus the framebuffer for the terminal. A driver receives its capabilities through DI, from the enumerator that matched it, and cannot reach others. That keeps a later move of drivers out of ring 0, or out of the shared domain, a refactor rather than a rewrite.

### 3.5 Drivers

- **Matching.** A driver declares what it binds to (PCI vendor, device or class) and what it needs (BARs, interrupt count, DMA). The host's PCI enumerator matches devices to drivers and creates one driver instance per device. Keyed services address instances, for example `disk0` and `net0`. Consumers that want all devices of a kind inject the collection, or subscribe to a device registry that also covers hotplug later.
- **Lifetimes.** Driver instances are singletons per device. Request-scoped handlers are allowed but not required. A per-packet or per-block DI scope is too expensive (§3.10).
- **Interrupts.**
  - **In interrupt context** the nucleus acknowledges or masks the device, records the event and wakes the waiter. It never allocates and never runs managed code there.
  - **In thread context**, the interrupt-line capability offers both a blocking wait and an awaitable wait. The driver picks whichever is simpler for its shape.
  - **Default shape:** one completion thread per device queue blocks on its line and drains the queue until empty before re-arming, as Linux NAPI does. It then completes per-request waiters, which are awaitable for callers that benefit, such as block requests in flight or socket reads. That thread has nothing else to do while it waits, so blocking costs nothing. Today's virtio-net receive thread already has this shape.
  - **A purely awaitable path** (no dedicated thread) is worth it only if many lines wait at once and threads become the cost. It stays an option, not the default.
- **Existing drivers to move:** virtio-blk (P3), then virtio-net (P5). Serial and PS/2 stay in the nucleus at first, because they serve the boot log and the recovery shell, and the host terminal service consumes them through a port.

### 3.6 OS services

- **Storage.**
  - The VFS and FAT become host services over block-device ports. `FatVolume` is already per-instance over `IBlockDevice` (`FileSystems/FatVolume*.cs`); its only kernel dependency is the real-time clock.
  - The ramdisk stays a read-only file system that the nucleus exposes to the host.
  - Mounts come from configuration instead of being hard-coded.
  - Open files share one node per directory entry, which fixes the stale-entry defect in [Tech-Debt.md](Tech-Debt.md).
- **Network.** The Ethernet, ARP, IPv4, UDP, TCP, DHCP and DNS stack is a host service over network-interface ports (P5, D28). Its receive path is one NAPI-style receive thread per interface, which wakes the endpoints that changed; callers sleep on their own endpoint.
- **Terminal.** A host service owns line editing, the framebuffer renderer and key decoding over nucleus input. A real key mode lets `Console.ReadKey` and colours work.
- **BCL ABI adapters.** The `SystemNative_*` and `CryptoNative_*` implementations move next to the services they adapt (§3.3).
  - Descriptors become one table of descriptor objects (file, socket, console, event port), each with its own read, write, poll and close. Today files and sockets use separate tables and are routed per call.
  - The table belongs to the calling app's scope, so an app's exit closes what it opened.
  - Digest and HMAC code (`Security/`) moves as is.

### 3.7 Apps

- **App model.** An app is an IL assembly. Two entry shapes are supported:
  - a classic `Main` (today's apps, Roslyn, `dotnet build` output), run by a generic hosted-service adapter;
  - a host-aware component that registers its own services and hosted services.

  Both run inside a per-app scope.
- **What the per-app unit owns:**
  - a DI scope (its descriptors, its service facades, its configuration view);
  - a load context (its assemblies, statics and compiled code);
  - a scheduler context (a `TaskScheduler`/`SynchronizationContext` its work runs on, for accounting and for stopping);
  - a `CancellationToken` signalled on stop.
- **Stopping an app.** Stop means cancel, then dispose the scope (which closes descriptors), then unload the load context once no code of the app is on any stack.
- **Unloading is engine work.** The NativeAOT CoreLib has no collectible `AssemblyLoadContext`, so the engine has its own load contexts (D32) and the collector decides when one goes (D33).
- **Since P6:** the host's app manager (`OsNet.Host.Apps`) gives each app a load context (whose id is the app's), a container of host facades, a cancellation token and the descriptors it opens (and, since GPU-Plan V3, the Vulkan instances it makes, released with its scope through `IAppResources`, D48); `OsNet.Runtime.App.Current` is its scope, flowing with the execution context. There is no per-app `TaskScheduler`: the execution context tags work for attribution, and stop is cancellation plus closing descriptors (D36). A stopped app's context is unloaded by the collector and its memory reclaimed.
- **Since P9:** an app can be run isolated (`run -i APP`, `start -i APP`, or listed in `Apps:Isolated`). This mode is opt-in and reserved for later use with untrusted code; it is not the direction apps are heading: the default and primary model is the trusted app above, sharing objects in the main runtime (D34) for performance. The engine gives it a type universe of its own (D45): its own CoreLib, framework, statics, code and thread pool, loaded from the same images, and every assembly it references is provided to that universe. Its scope lives inside the universe (`OsNet.Runtime.Isolated`): `App.Current` for all its threads, an `IServiceExports` whose imports are copying proxies (D44). Its first thread is the engine's, in the universe; when it ends, or a crash stops it, the host closes its descriptors and the engine tears the universe down: its threads end where they wait, its handles are freed, and the whole universe, type-system objects included, is reclaimed.
- **What apps may inject.** Apps inject app-facing services: facades scoped to the app, so that the app's resources are tracked and released with it. Injecting a driver directly is reserved for system components.
- **Apps share managed objects.** An app can export services and pass objects, delegates and data to other apps by reference. There is no copying and no serialization; that is the point of a shared runtime. The rules that keep stop and unload working are in §3.11.
- **Contract shape.** Cross-app contracts are interfaces and types from shared assemblies (the BCL, contract assemblies), not from an app's private assemblies. Operations that can take long are async; quick ones need not be.
- **The shell** is a host component that starts, lists and stops apps through an app-manager service. Since P2 it is the host's `ShellService` over `IAppManager`; stopping apps comes with P6.

### 3.8 Concurrency and scheduling

**The model.** Use async where it pays and block where that is simpler (principle 4).
- **The BCL thread pool** runs async work and short tasks, with its own sizing and work stealing. We do not force one worker per core. The pool's starvation logic injects workers when code blocks, and that is wanted: Roslyn, `lock`, `.Result` and synchronous file I/O all block.
- **Dedicated threads** run loops that wait on one thing: driver completion threads, the tier-up compiler, the finalizer.
- **Apps choose freely.** A blocking `Main` is as valid as an async one.

**Two layers, unified by information, not merged** ([Scheduling-Plan.md](../1-boot/threading/Scheduling-Plan.md)).
- **What stays:** kernel threads, scheduled 1:1 and preemptively. They already cost what green threads cost (a stack swap, no mode or address-space change), so M:N would add a second mechanism for nothing.
- **Async stays stackless**, as upstream built it. Running async on stack-switching threads either breaks `Task` semantics or costs about 40× the memory per pending operation.
- **The pool keeps its own queues; the kernel feeds it exact signals.** The kernel learns each thread's role and wait kind, tells the pool the moment a worker blocks or unblocks in *any* wait (today only `Task.Wait` does, and everything else waits up to 500 ms for starvation detection), and owns the pool's idle parking, so it picks which worker runs where.
- **Blocked threads become cheap:** demand-committed, pooled stacks of about 10 KiB instead of 256 KiB.
- **A merged queue holding both work items and ready threads** stays an end state behind a measurement gate.

**The scheduler stays, small and preemptive.**
- **Per-CPU run queues** with simple stealing, an IPI to wake *one* idle CPU, and a one-shot timer for preemption and sleeps.
- **Wake bias:** a woken thread runs before preempted ones and inherits the waker's quantum, so interrupt → driver → socket → app chains flow without waiting for a tick.
- **Preemption is kept for three reasons:**
  - a runaway loop must not own a core;
  - stop-the-world must reach threads in loops without GC polls;
  - timeouts must fire.
- **Threads stay cheap:** a demand-committed, guard-paged stack and a small control block. A dedicated thread per driver queue or per blocking job is affordable.
- **Locks.** Today one kernel lock (`Threading/InterruptGuard.cs`, `KernelLock.cs`) serves everything, and it always disables interrupts. It is replaced by three kinds, chosen by who else touches the data:

  | Kind | Interrupts | For |
  |---|---|---|
  | **IRQ-safe spinlock** (disables interrupts, then spins) | Off | Only state an interrupt handler also touches: run queues, wait and event signalling, the timer list, per-device completion flags |
  | **Spinlock with preemption off** (a per-CPU counter, not `cli`) | On | Short sections no handler touches: page tables, the native heap, the JIT frame tables |
  | **Sleeping mutex** | On | Long sections, or ones that allocate: the JIT, the VFS, the network stack |

  This works because handlers only acknowledge the device and signal (§3.5), so very little state is shared with interrupt context. When the timer fires inside a preemption-off section, it only marks "reschedule pending", and the switch happens when the section ends. The first sections to move off the global lock:
  - the allocator (per-thread allocation contexts: the fast path takes no lock);
  - the scheduler (per-CPU queues);
  - the JIT (per-compilation context instead of one global compile lock);
  - the runtime-type and statics lookups that compiled code reaches on hot paths;
  - the log (a per-CPU ring buffer drained by a thread).

  **Since P4** (D25): IRQ-safe spinlocks (`Threading/SpinLock.cs`) guard the run queues, timers, every wait object, interrupt lines, console input and the frame allocator; interrupt dispatch takes no kernel lock; small objects are bumped from per-CPU allocation contexts with interrupts off and no lock; compilations run concurrently with their state per thread, and the engine's tables keep their own sleeping locks. The kernel lock remains for the native heap, kernel page tables, the GC's slow path and the collector (Tech-Debt R27). No preemption-off kind exists yet: every spinlock disables interrupts, so the timer never fires inside one. The log keeps its own bounded spinlock. Since R35 (D60) an idle CPU under a hypervisor polls its queue briefly before it halts, so most wakes need no IPI.
- **TLB shootdown** comes before any kernel range is reused or re-protected (done in P4: one IPI per unmapped batch).

### 3.9 Memory and GC

- **Whole-RAM heap (P7).** At boot the nucleus carves physical memory into:
  - a fixed reserve: page tables, stacks, the native heap (JIT arenas, metadata, images), the code and type heaps, DMA, and the GC's bookkeeping. By default it is 3/8 of what is free at boot, at least 128 MiB (`gc.Reserve` on the kernel command line, in MiB);
  - one GC heap with everything else: every remaining frame, mapped (2 MiB pages where frames allow) into one range in the lower half of the address space, and handed to the GC as its regions range of "large pages", committed once and never decommitted (D37).

  There is no on-demand commit, decommit or heap growth; the GC's own budgets and its hard limit (the heap) decide when to collect. Inside the reserve, the native heap gives frames back: after a context is reclaimed it unmaps the interiors of free blocks of 256 KiB or more and its unused end (`NativeHeap.Trim`), so what an unloaded app's JIT arenas and metadata held serves the code heap, stacks and DMA again; the code heap and the GC's bookkeeping still keep theirs (Tech-Debt R31). Regions are sized from the heap (1 MiB at 512 MiB of RAM, D56), since the range has no slack beyond it (Tech-Debt R36).
- **Paging stays.** It provides the null page that turns null dereferences into `NullReferenceException`, guard pages for stack overflow, W^X for JIT code, NX and uncached MMIO.
- **GC: upstream's standalone GC** (`src/coreclr/gc`, v11.0.0), the same collector CoreCLR and NativeAOT use: generational, compacting, regions, workstation, no background GC. the `GcLibrary` target of `1-boot/layer.targets` builds it freestanding into the nucleus, as the `clrgcexp` configuration builds it (`BUILD_AS_STANDALONE`, `USE_REGIONS`, `FEATURE_CONSERVATIVE_GC`).
  - **Integration (D37).** `1-boot/memory/gc-native` is the glue: `GCToOSInterface`, `GCEvent` and the minipal pieces over the kernel's C# exports, an `IGCToCLR` that forwards to `Runtime/GcEnvironment`, and the entry points C# calls (allocation, collection, handles, finalization). Any GC knob is `gc.<Key>=<number>` on the kernel command line.
  - **Cooperative mode is "interrupts off":** the stop IPI cannot reach such a CPU, so no thread is stopped half-way through the GC's allocator or between an allocation and its MethodTable. The GC's entry points record whether it may open a preemptive window (interrupts on) to wait. Entering the GC under the kernel lock or a spinlock panics.
  - **Suspension** stops every other CPU, as before, but no longer under the kernel lock; parked CPUs and the stopper answer TLB shootdowns.
  - **Allocation:** per-thread contexts, as upstream has them (the GC may let a thread wait, and move, in the middle of refilling one); the fast paths (`RhpNewFast`, `RhpNewArrayFast`, in `1-boot/machine/boot/entry.S`) bump with interrupts on and are restarted by the interrupt entry when cut off before their commit (D57). Large objects go to the LOH, static holders and keepers to the POH.
  - **Write barriers** are NativeAOT's card-marking ones (`1-boot/machine/boot/entry.S`): software write watch, card, card bundle. Bulk copies of references mark their cards.
  - **Roots:** stacks, saved registers and TLS conservatively (pinned, promotion only); kernel statics precisely; handles and the finalization queue are the GC's own. App statics hang off their context's keeper (§3.11, D33).
  - **Conservative still (D38).** Precise roots need the JIT's GC info decoded per frame (kept since P7, `FrameDescription.GcInfo`), transition frames, and threads stopped at safe points; they move to Later (Tech-Debt R29, C30, C31). Until then what a stack word points at is pinned, and a stale word keeps garbage.
  - **Serial collections.** Server GC needs GC threads running while app threads stop, so suspension of threads rather than CPUs (Tech-Debt R30).
  - **Stress.** `dotnet build -t:GcStress` collects every N allocations with the GC's heap verification after each collection.
- **DMA buffers and pinned objects.** DMA buffers stay outside the GC heap. Data the kernel hands to native code that keeps it (RyuJIT's IL and handles) is copied to native memory: objects move.

### 3.10 Performance considerations

- **Boot JIT cost.** Moving services to the host world moves their compilation to boot time. The first app costs about 0.26 s under TCG (`ee.run_hello`); the Generic Host with its shell costs about 9 s (P2), and a network stack and a file system will add seconds under TCG and much less under KVM. Mitigations, in order:
  1. tiering, which exists;
  2. keep cold paths cold;
  3. a persistent code cache (done in P8, D39–D42).
- **DI.** The NativeAOT CoreLib reports no dynamic code, so `Microsoft.Extensions.DependencyInjection` activates services through reflection. That is slower to start but fine. Resolve services when a component is constructed, never per operation. A source-generated container is an option if startup shows it.
- **Hot paths.**
  - Interface calls on hot paths are cheap once tier-1 code runs. Porting the JIT's devirtualisation callbacks (stubbed today in `Execution/JitHost.*.cs`) makes them cheaper.
  - Per-I/O allocation must stay near zero: pooled `IValueTaskSource`s, spans, ring buffers instead of `List<byte>`, one copy from the DMA buffer.
  - No DI scope per packet or per block.
- **Engine hot paths the host hits hard** (DI, logging, async state machines) were reworked in P1: generic virtual methods are cached per call site, static bases are tested inline and thread statics live in a per-thread block, and the type loader asks the engine instead of ILC's mapping tables, which had to be rebuilt as types appeared.
- **JIT strategy:** §3.12.

### 3.11 Sharing objects between apps (settled in P6)

**The goal.** Apps in one runtime pass managed objects to each other directly: services, data, delegates. Channels are one tool among several, not the only path. Even so, stopping an app must release its resources, and unloading it must free its code and statics.

**The problem.** A reference from app B into an object of app A creates three issues:
- **Unload.** The object's type, and therefore A's code, is pinned for as long as B holds the reference.
- **Stopped owner.** B can keep calling into A after A has stopped.
- **Crashes.** A crash in A while B is mid-call, or mid-mutation of shared state, leaves that state as A left it.

Between trusted apps there is no memory boundary: any app can reach anything through `unsafe`. The rules manage lifetime and ownership; they do not enforce security. An untrusted app runs isolated instead (below): it shares no object with anyone.

**Load contexts.** Assemblies load into a *shared* context or an app's own *collectible* context (D32):
- **Shared:** CoreLib and the framework (the ramdisk's `/system`) and libraries installed for every app (`/disk/shared`: shared frameworks such as ASP.NET Core, contract assemblies). Loaded once, never unloaded.
- **Private:** the app's own assembly and what its `deps.json` or directory holds that no shared location has. A shared location always wins, so a type that crosses between apps is one type.
- A type or method belongs to the collectible context of its definition or of any type it is instantiated over (`List<AppType>` is the app's); everything else is shared.

**The rules** (D34):

| Mechanism | Rule | How it is checked or built |
|---|---|---|
| **Shared-type rule** | Only types of shared assemblies cross between apps; an app's private types never do. | At export, the contract must be an interface of a shared assembly (the engine knows each type's context). Generated proxies check every argument and result of a non-sealed reference type and throw `ArgumentException` for an object of a private type. What a task completes with is not checked. |
| **Revocable service references** | A service crosses as a proxy for its contract interface, never as the exporter's object. Stopping the exporter cuts its proxies; calls in progress finish, later ones throw `ServiceRevokedException` (an `ObjectDisposedException`). | `IServiceExports` (`Export`, `Import`, `Wrap`); a source generator (`4-apps/common/tools/OsNet.Generators`) writes the proxy of each `[ServiceContract]` interface into the contract's own assembly. A proxy forwards each call inside the owner's scope, so what the call opens belongs to the owner. |
| **Callbacks and private objects** | An app hands one of its objects (a listener, a callback) to another as a revocable proxy too: `IServiceExports.Wrap`, cut when the app that wrapped it stops. | Same proxies, owned by the wrapping app. |
| **Data by reference** | Objects of shared types pass by reference: strings, records and collections of shared types, immutable or not. | Nothing to check: no app owns their types. Consistency of shared mutable state after a crash is the apps' problem, as for trusted code. |
| **Ownership transfer** | A convention for mutable data handed over (`Channel<T>`, a sender that stops using what it sent). | Not enforced. |

**What unloading relies on.** A stopped app's context goes once the collector finds nothing outside it that references its types or code (D33): no live object of its MethodTables, no live delegate into its code, no stack word in its code, no engine operation for it. Since P7 this is upstream's collectible-type mechanism: the context's keeper object, which its statics hang off, is marked by every live object of its types and delegate into its code, and a full collection that lets it die collects the context. The rules above make that the normal case; an app that broke them (a private object handed out unwrapped, a handler left in a shared event or static, a timer still scheduled) is not unloaded, which is safe, and the host logs it.

**Crashes.** An exception nothing handles on any of A's threads ends A (D35): the failed thread unwinds, running its `finally` blocks, A is stopped and its proxies cut. A call from B into A that fails gets the exception, as a call into any library would.

**Isolated apps (P9, D44, D45): opt-in, reserved for later use.** Trusted apps sharing objects stay the default and primary model, for performance; isolation is there for untrusted code when it comes. An isolated app gets a type universe of its own: a type-system context with its own copies of CoreLib, the framework and every assembly it uses, so its MethodTables, statics, code, string literals, thread pool and finalizer loop are its own. No object of one universe is ever referenced from another:
- **Services cross by copy.** For each `[ServiceContract]` interface the generator also writes a copying proxy and a dispatcher. A call is encoded (primitives, strings, dates, enums, lists, positional records), sent to the host's broker through the kernel (`OsNetApps_Cross*`, D44), dispatched on the real object inside its owner's scope, and its result or exception encoded back. Other contracts cross as handles to a broker's entry, usable only by the universe they were handed to; an object the app wrapped (`IServiceExports.Wrap`) is reached back through its universe's broker thread; anything else is refused (`ArgumentException`), as the shared-type rule refuses private objects. Revocation is the same: a stopped exporter's calls fail with `ServiceRevokedException`, and so do calls into a torn-down universe.
- **The BCL ABI is the host's.** The isolated BCL's `SystemNative_*` P/Invokes bind to the trusted universe's host adapters (D18), whose arguments are pointers and numbers; descriptors are attributed to the isolated app by its code on the stack and close when it stops. The host's own assemblies (`OsNet.Host`, `.Platform`, `.Drivers`, `.Storage`, `.Network`) never load in an isolated universe, so it binds no privileged entry point (D19).
- **Teardown** ends the universe: calls into it fail, its threads end at their next wait (its code's waits bind to doom-aware variants), routed finalizers are dropped, the GC handles its code allocated are freed once its last thread is gone, and its one load context is unloaded (D33), which drops the universe and its type-system objects with it; the native memory its code allocated is freed once it is collected, since its frozen objects live there.
- **Trust.** What isolation does not give: a memory boundary (an isolated app may still use `unsafe`; the type universe keeps it from naming another's objects, not from forging addresses), and quotas (it shares the GC heap, the CPUs and the code heap: its own allocation that finds the heap full throws its `OutOfMemoryException`, but a trusted allocation failing meanwhile still halts the machine, Tech-Debt C33). A thread that never waits, or waits in host code nothing wakes, keeps its universe loaded (as C30 keeps a trusted app's).

**Path:**
1. **Soft isolation (P6, done).** The rules above, with per-app scope, load context, cancellation and descriptor ownership. A crash ends the app, its resources are released, its proxies are cut, and the system continues.
2. **Type-universe isolation (P9, done; opt-in, not used by default).** For untrusted code: a separate type universe (its own CoreLib), where only proxies that *copy* data work. Contracts are proxy-shaped since P6, so the same contracts serve both modes; only the proxy implementation changes.
3. **Hardware isolation (later).** Ring 3 or per-domain page tables, behind the same contracts.

An AsyncContext (`ExecutionContext`/`AsyncLocal`) alone is not an isolation unit: work escapes it through unsafe queueing, timers, new threads and suppressed flow, and it cannot stop running code. Inside the per-app unit it tags work (`OsNet.Runtime.App.Current`): descriptors and faults are attributed by it, and by the code on the stack when it is absent.

### 3.12 JIT strategy

**RyuJIT and CoreCLR.** RyuJIT (`src/coreclr/jit`, shipped as `libclrjit.so`) is the official .NET JIT, the one CoreCLR loads. It is only the compiler:
- **In:** one method's IL.
- **Out:** machine code, GC info, unwind info and exception clauses.
- **Everything else it asks its host** through the JIT-EE interface (`ICorJitInfo`).

CoreCLR is a runtime around it: type loader, GC, exception handling, stubs, interop. ILC (NativeAOT) and crossgen2 (ReadyToRun) are build-time hosts of the same compiler. os.net is a fourth host (`Execution/JitHost.*.cs`), modelled on ILC's `CorInfoImpl`, that compiles at run time inside the kernel. The object model is NativeAOT's, which is why kernel and app code share one runtime, and why CoreCLR's ReadyToRun code cannot run here.

**Today:**
- Every method starts as a precode; the first call links its code from a cache unit of its load context, or compiles it at tier 0 (P8).
- Methods with loops compile optimised at once, because there is no on-stack replacement.
- After 30 calls a background thread recompiles at tier 1 (`notiering` turns tiering off); the shared context's tier-0 code is freed once no stack holds it (P8).
- Calls go to the callee's precode (direct calls by `call rel32`); once the callee's code is final, its precode jumps straight to it (D55), so a direct call takes no indirect branch and a virtual, interface or delegate call one.
- Generics are never shared.
- Compilations run concurrently, one per thread (P4); threads first calling one method wait for its single compilation.
- **Code cache (P8, D39–D42).** Code is compiled relocatable (`CORJIT_FLAG_RELOC`, as ILC compiles), and every relocation is recorded by what it names: a MethodTable, a method's entry point, a static, a string literal, a helper, a JIT-EE handle, a per-call-site dispatch cell, a kernel-image address. A unit stores each method's code with its relocation sites zeroed, its unwind codes, EH clauses, GC info and the modules it depends on; linking resolves the symbols in this boot, allocates and patches the code and registers its frames.
  - The boot set (about 2,000 shared methods) is compiled optimised by one boot at image build time (`jitcache.train`) and ships in the ramdisk (`/system/osnet.jitcache`, 1 MiB).
  - The host keeps the rest on the disk: the shared context's further code (`/disk/cache/shared.jitcache`, written once the engine has been quiet for 30 s and when the host stops; Tech-Debt E26) and each app's (`/disk/cache/apps/NAME.jitcache`, written when it ends, linked into its next context and freed with it).
  - Units are keyed to their universe (D43): the boot image and the shared disk unit to the trusted universe, an isolated app's (`/disk/cache/apps/isolated/NAME.jitcache`) to isolated universes of that app; the codec names entities in the universe it is given. Only the host writes the cache: `/disk/cache` is private to its own code.
- Costs under TCG: see P8's results (§6).

**Options:**

| Option | Gain | Cost | When |
|---|---|---|---|
| Engine hot paths (generic-virtual-method cache, statics fast path, incremental reflection maps) | Less time in the host and in lookups; DI-heavy code benefits most | Small | P1 |
| Concurrent compilation (per-compilation context) | Several CPUs compile at once | Real locks in the native glue | Done (P4) |
| Optimisation callbacks (devirtualisation, static-readonly folding, type layout) | Faster tier-1 code | Port upstream `CorInfoImpl` logic one callback at a time | Any (Tech-Debt E13) |
| **Persistent code cache**, pre-filled by one boot at image build time | Warm starts skip the JIT. This is the main answer to the boot cost of a JIT-compiled host. | Code must be relocatable: relocations recorded symbolically, handles not baked in | Done (P8) |
| On-stack replacement | Methods with loops can start at tier 0 too | Patchpoints and frame transitions in the engine; RyuJIT's side exists | Later |
| Dynamic PGO | Guarded devirtualisation of interface-heavy code | Instrumentation support in the host | After the optimisation callbacks |
| Shared generics (canonical code plus dictionaries) | Fewer compilations when instantiations multiply | Large engine work; slower lookups at run time | Only if measurement shows a blow-up |
| CoreCLR interpreter compiler (`src/coreclr/interpreter`) for cold code | Code that runs once is never compiled | Its executor is bound to the CoreCLR VM and must be written in C#; a second execution model | Unlikely |

**Alternatives to RyuJIT that were considered:**
- **An IL interpreter in C#:** too slow (roughly 10–50x), and a second execution model to keep correct.
- **Mono** (mini JIT, interpreter, LLVM): a different VM and object model, so no shared runtime with the kernel; maintained only for mobile and WASM.
- **Our own IL-to-x64 compiler** (Cosmos IL2CPU, MOSA, tysila, I3L style): every precedent stalled on code quality.
- **Porting CoreCLR with its JIT:** needs a near-POSIX OS.
- **LLVM- or Cranelift-based backends:** large native dependencies, and the IL frontend would be ours.
- **WebAssembly as the app format:** IL would no longer be native.
- **ReadyToRun images and ILC-compiling the host into the boot image:** see decisions D3 and D11.

### 3.13 Reuse from upstream

What dotnet/runtime provides and where it lands. Each item is verified against the pinned `v11.0.0` sources when its phase starts. The ReadyToRun reader and EventPipe are not in today's sparse checkout; the GC is since P7.

| Piece | Upstream location | Use | Phase |
|---|---|---|---|
| RyuJIT, `gcinfo` encoder | `src/coreclr/jit`, `src/coreclr/gcinfo` | The JIT | In use |
| ILC type system, compiler pieces, `MetadataTransform` | `src/coreclr/tools/Common`, `tools/aot` | Type building, JIT-EE types, reflection metadata | In use |
| NativeAOT managed runtime, CoreLib, BCL, TypeLoader, Reflection.Execution | `src/coreclr/nativeaot`, `src/libraries` | Both worlds | In use |
| `Microsoft.Extensions.*` (DI, Hosting, Logging, Options, Configuration) | `src/libraries` | The host as init | P1–P2 |
| `src/tests` (JIT, GC, exceptions, threading), library tests | `src/tests`, `src/libraries/*/tests` | Conformance: they are IL apps | From P1 |
| `Microsoft.Extensions.DependencyModel`, `deps.json` and `runtimeconfig.json` formats | `src/libraries` | App dependency resolution and per-app runtime config for load contexts | P6 |
| Standalone GC | `src/coreclr/gc` | The collector (§3.9) | In use (P7) |
| NativeAOT GC glue, write barriers, suspension and hijack | `src/coreclr/nativeaot/Runtime`, `src/coreclr/runtime/amd64` | Ported: `StompWriteBarrier`, bulk-copy card marking, the barriers; hijack waits for precise roots | P7, Later |
| GC info decoder | `src/coreclr/nativeaot/Runtime/gcinfodecoder.cpp` (C++), `ILCompiler.Reflection.ReadyToRun` (managed) | Precise roots in JIT-compiled frames | Later (D38) |
| ILC object writer | `ILCompiler.Compiler` (`ObjectWriter`, managed, ELF with relocations) | Considered for the code cache; not used (D39) | — |
| EventPipe and the diagnostics server | `src/native/eventpipe` | `dotnet-trace`/`dotnet-counters` from the host over TCP | Later |
| minipal | `src/native/minipal` | Replace parts of our JIT platform layer (`2-runtime/code/jit-native/osnet_pal.cpp`) | Any (Tech-Debt B19) |
| OSR and tiering logic | `vm/jithelpers.cpp`, `tieredcompilation.cpp`, `callcounting.cpp` | Port the logic; the code is tied to the VM | Later |

Not reused, by design:
- **CoreCLR's type loader, binder, stubs and interop:** they build CoreCLR's object model, not NativeAOT's.
- **CoreCLR's unwinder and libunwind:** our C# DWARF unwinder works.
- **`libSystem.Native` and the OpenSSL shims:** the C# ABI replaces them (D6).
- **The debugger stack (DAC, ICorDebug):** too heavy for now.
- **ReadyToRun code:** it is built for CoreCLR's ABI.

### 3.14 Layers and dependencies

os.net is layered so that everything above the platform layer is portable .NET (principle 9, D64).

| Layer | Assemblies | May depend on | os.net-specific |
|---|---|---|---|
| L0 AOT kernel (nucleus) | `1-boot`, `2-runtime` (with the upstream ILC pieces in `2-runtime/types/upstream` and the native glue in `1-boot/memory/gc-native` and `2-runtime/code/jit-native`) | itself, upstream sources | yes |
| L1 JIT kernel (system host) | `3-system/host/OsNet.Host` (composition root, app manager, shell), `3-system/host/OsNet.Platform` (BCL ABI adapters, `SystemNative_*`), the engine bindings in `3-system/common/OsNet.Runtime` | L0's exports, L2, L3 contracts | yes |
| L2 JIT drivers and OS services | `3-system/common/OsNet.Drivers`, `3-system/io/storage/OsNet.Storage`, `3-system/io/network/OsNet.Network`, `3-system/graphics/OsNet.Vulkan` (the Venus front end behind the Vulkan API) | L3 contracts, nucleus capabilities | yes; their logic is testable on stock .NET (principle 8) |
| L3 contracts | `3-system/common/OsNet.Abstractions` | nothing | no: interfaces and plain types, loadable anywhere |
| L4 portable libraries | Blazor Native, a project of its own consumed as packages: `BlazorNative`, `BlazorNative.Text`, `BlazorNative.Vulkan`, `BlazorNative.Components`, the portable core of `BlazorNative.App` | .NET, L3, other L4 libraries, portable packages (Vortice.Vulkan) | no |
| L4 platform layers | the per-OS parts of a portable library (Blazor Native's Wayland, X11, Win32 and Android platforms; os.net's `4-apps/ui/platforms/BlazorNative.Platform.OsNet`), each in its own assembly | the OS's interfaces; for os.net, L3 and the portable app API | yes, each to its OS; chosen at run time |
| L5 apps | `apps/*` | .NET, L3, L4 | no, unless marked as an os.net system app |

**Rules:**

- **Dependencies point down only.** A layer never references a layer above it. The composition root (`OsNet.Host`) is the one assembly that references every lower layer, to compose them.
- **Portable code (L3–L5) names nothing os.net-only:**
  - no `osnet` P/Invoke;
  - no host assembly;
  - no driver type;
  - no hard-coded os.net path (`/disk`, `/system`, `/apps`).

  Locations come from the app's base directory, configuration or the environment, with os.net's paths as defaults supplied by its platform.
- **os.net services are optional for portable code.** A portable app or library that uses an L3 contract gets it at run time, and its absence has defined behaviour:
  - no input service means no input;
  - no app scope means stop by Ctrl+C or the window closing;
  - no exported service means the feature is off.

  Absence must not be detected by catching a `FileNotFoundException`: the assembly that offers the lookup ships with the app and works on any runtime.
- **The system boundary for portable code is a published API:**
  - .NET's own (files, sockets, threads, the console), which os.net serves through the BCL ABI;
  - Vulkan's C API, which os.net serves through the Venus front end and other systems through their loaders;
  - L3's contracts.

  New capabilities that apps need are added at one of these three, never as a private path into L1 or L2.
- **Every UI is on Blazor Native (D65).** An app with a user interface builds it on Blazor Native's packages, never on a toolkit or Vulkan code of its own. A test of Vulkan or a driver is not a UI, and does not depend on Blazor Native.
- **os.net system apps are marked as such.** Some apps exist to test or drive os.net itself: storage and isolation tests (`Bcl`, `Hostile`, `Leaky`, `DiskBench`), the system UI (`Desktop`), the admin service (`Admin`, Remote-Diagnostics-Plan.md), and the Vulkan samples (`vkcompute`, `mandelbrot`, `text3d`, `triangle`, `cubes`, `textures`), which test the Vulkan front end and its drivers on their own glue (`4-apps/common/Vulkan`) and present only to os.net's screen (D65). They may use L1 services and os.net paths, and their project says so. Everything else is portable by default.
- **Proof:** portable projects build without referencing L0–L2. Their tests run on stock .NET (HostTests' logic tests; the UI engine's in Blazor Native). A portable app's smoke run on the Linux host belongs to its own test once a platform layer exists (Blazor Native's Cross-Platform-Plan).

## 4. Decisions record

The decisions taken so far, kept so they are not reopened by accident:

| # | Decision | Status | Why |
|---|---|---|---|
| D1 | Stock ILC as the boot-image writer | Done | Proven route (Cosmos gen3); optimising codegen; real CoreLib. Writing our own IL compiler (IL2CPU style) stalled every precedent. Porting the C++ CoreCLR VM needs a Win32-like layer. |
| D2 | Managed runtime in C# | Done | The NativeAOT C++ runtime needs about 110 libc/pthread functions and Linux signal semantics (OS-Research §9). The managed layer (`Runtime.Base`) is reused; we wrote the allocator, GC, unwinder and thread store. |
| D3 | In-kernel RyuJIT (the official .NET JIT) driven by a C# JIT-EE host on ILC's type system | Done | Same compiler and object model as the boot image, so JIT-compiled and AOT code interoperate. Spike S1 proved a freestanding RyuJIT. Alternatives (interpreter, Mono, our own compiler, LLVM, WASM) are in §3.12. |
| D4 | The app world has its own type universe, separate from the nucleus's (its own CoreLib from IL) | Done | No mapping from AOT types to metadata. The host and the apps share this one universe so they can share objects; that is the primary model. Extra universes exist only as an opt-in mode for untrusted code (D45). |
| D5 | Ring 0, single address space, trusted apps | Current | Simplest and fastest. An opt-in isolated mode by type universe exists since P9 (D45) for later use; hardware isolation is Later (§3.11). |
| D6 | The BCL's `SystemNative_*` function shapes as the OS ABI, implemented in C#; app-supplied native libraries refused | Done | Unmodified BCL. We borrow function shapes, not Linux semantics. Where the Unix implementation drags in too much, an os.net assembly of the same name replaces the framework's (`2-runtime/common/System.Private.StackTraceMetadata`). |
| D7 | Limine | Done | BIOS and UEFI from one ISO, SMP start, modules, framebuffer. |
| D8 | The real CoreLib and BCL in the nucleus through the stock NativeAOT pipeline (`NativeLib=Static`) | Done | Contract measured at 74 `Rh*` + 57 `SystemNative_*` + TLS (OS-Research §11). |
| D9 | Own freestanding C runtime pieces (`2-runtime/code/jit-native/*`) and musl libm; no libunwind or libc++abi | Done | The JIT throws only on fatal errors. Those are caught by the C# side and fail one method. |
| D10 | x86-64-v2 ISA floor for the boot image; JIT-compiled code gets the ISA whose state the kernel saves (D59) | Done (Runtime-Perf-Plan S3) | The image boots on any x86-64-v2 CPU; interrupt entry saves XSAVE state sized from CPUID for what XCR0 enables, and since S3 that includes AVX and AVX-512 where the CPU has them. |
| D11 | **Nucleus plus a JIT-compiled host built as a Generic Host** | **New** | Principles 1, 6 and 8. |
| D12 | **Async where it pays, blocking where simpler: the BCL thread pool plus dedicated threads, over a small preemptive 1:1 scheduler; the two layers are unified by information (kernel-aware blocking compensation, kernel-owned pool parking), not merged** | **New** | Principle 4 (§3.8, [Scheduling-Plan.md](../1-boot/threading/Scheduling-Plan.md)). Rejected: a scheduler-free thread-per-core design (BCL code blocks; stop-the-world needs preemption); green threads / M:N (our threads already cost the same); async on green threads (breaks `Task` semantics or costs about 40× the memory); async everywhere (needs a rewritten BCL). A merged queue is deferred behind measurement. |
| D13 | **Device interrupts are ordinary .NET waits (blocking or awaitable) behind an interrupt-line capability; CPU exceptions stay hardware traps** | **New** | Principle 5 (§3.5). Pure polling wastes a core per device, and badly so under QEMU. NAPI-style draining under load. |
| D14 | **App = scope + load context + scheduler context + cancellation, in one shared runtime; apps share managed objects** | Done (P6); the sharing rules are D34, and the scheduler context became execution-context tagging (D36) | Principle 7. Messages only would give up the shared runtime's benefit. An AsyncContext alone was rejected as the isolation unit. |
| D15 | **Upstream's standalone GC replaces our mark-sweep** (conservative mode first, then precise roots) | Done (P7), conservative (D38) | Principle 2 (§3.9, §3.13). Growing our own GC to production quality was rejected. Cost: more upstream C++ in the nucleus. |
| D16 | **The host (`OsNet.Host`, in the ramdisk's `/system`) runs on the boot thread; when it returns, for any reason, the nucleus takes the console back and runs the recovery shell. The ports assembly is `OsNet.Abstractions`.** | Done (P2) | The boot thread has nothing else to do, and its return is the one signal that the host is gone. The shell's restarts are the host's business (a getty-like hosted service), so the nucleus needs no supervisor. The ports name follows `Microsoft.Extensions.*.Abstractions`. |
| D17 | **Until P6, an unhandled exception on an app thread other than its main thread ends that thread only** | Superseded by D35 (P6) | With the host as init, upstream's fail-fast would take the machine down for one failed work item (Tech-Debt C28). Ending the owning app needs P6's per-app scope. |
| D18 | **BCL entry points bind to static methods of `OsNet.Platform` marked `[AbiExport(name)]`, called as ordinary managed methods** | Done (P3) | Option B of §3.3. The os.net ABI is blittable and P/Invokes are already compiled as plain calls, so a managed target with the P/Invoke's signature needs no transition and no stub. The engine indexes the attribute in one fixed system assembly; an entry point nobody implements still binds to the throwing stub. |
| D19 | **What a P/Invoke may bind depends on its assembly: `System.Private.*` from `/system` binds anything, the system assemblies (`OsNet.Host`, `.Platform`, `.Drivers`, `.Storage`, from `/system`) also bind the privileged `OsNetHost_*`/`OsNetCap_*`, everything else binds `SystemNative_*`, `CryptoNative_*` and `OsNetApps_*` only** | Done (P3); `OsNetNet_*` gone in P5, and `OsNet.Network` binds nothing | Closes Tech-Debt E19. Trust follows where the module was loaded from, so an image from the disk or from memory never gains it by its name. Privileged entry points are not in the export table at all; `RuntimeImport` is the runtime layer's alone. |
| D20 | **Interrupt lines are nucleus handles: an interrupt counts and signals; `Wait` blocks (count, timeout, -1 when closed); awaitable waits go through one host dispatcher thread on a nucleus interrupt group** | Done (P3) | §3.5. The completion thread per queue stays the default shape (virtio-blk's); the awaitable path costs one thread for all awaited lines, not one per line. |
| D21 | **Host-world assemblies by layer: `OsNet.Drivers` (capabilities, PCI enumerator, all drivers), `OsNet.Storage` (VFS, FAT; ports only), `OsNet.Platform` (BCL ABI adapters, descriptor table, terminal)** | Done (P3) | One drivers assembly until there are enough drivers to load selectively. Storage depends on ports only, so it is tested on stock .NET. |
| D22 | **The host's terminal draws on the framebuffer it claims as a capability; the nucleus log is serial-only while it holds it. The nucleus keeps its minimal framebuffer console for boot, panics and the recovery shell, and gets the screen back when the host stops** | Done (P3) | Recovery must not depend on the host. A panic takes the screen back unconditionally. |
| D23 | **The nucleus does not read the disk: the host's app manager hands the engine an app from `/disk/apps` with the assemblies it references from there** | Done (P3) | A callback from the engine into host code during a compilation would re-enter the JIT, whose state is global until P4 (E15). Assemblies loaded by name alone wait for P6's load contexts (Tech-Debt S26). |
| D24 | **The kernel counts pool workers blocked in any wait other than an idle park, and a compensation thread passes the count to the pool's own `NotifyThreadBlocked`/`NotifyThreadUnblocked`; the pool's semaphore parks idle workers in the kernel. The app world is wired in by JIT-time IL edits of the unmodified CoreLib (`Execution/SchedulingRedirects.cs`)** | Done (P4) | Scheduling-Plan S2–S4. Socket and device waits block inside the nucleus without passing through managed code, so redirecting `WaitSubsystem` would miss them, and notifying from inside a wait inverts the pool's lock order; a thread that holds nothing does neither. Waits inside the JIT are not counted, and the pool adds up to eight workers per CPU for blocked ones before it spaces new ones out, since blocked threads are cheap (D26). |
| D25 | **Two lock kinds in the nucleus: IRQ-safe spinlocks for the scheduler, wait objects, interrupt lines and the frame allocator, and the big kernel lock for the rest; interrupt dispatch takes neither. The scheduler has a run queue per CPU, wake bias and a one-shot timer** | Done (P4) | §3.8, Scheduling-Plan S5. The preemption-off kind and deferred preemption are not needed while every spinlock disables interrupts: the timer cannot fire inside a section. The kernel lock is never taken under a spinlock, so a CPU that parks for a collection holds none. Splitting the kernel lock further waits for measurement (Tech-Debt R24, R27). |
| D26 | **Thread stacks are committed on demand by a page-fault handler on its own IST stack, from 8 MiB slots with one page committed, and pooled; unmapping is shot down on every CPU** | Done (P4) | Scheduling-Plan S6: a blocked thread costs under 10 KiB, so a thread per blocking job and the pool's compensation threads are cheap. #PF therefore stays an interrupt gate (Tech-Debt R25). |
| D27 | **Compilations run concurrently; the state of the one in progress is thread-static rather than a context object passed as the JIT's `this` handle** | Done (P4) | Tech-Debt E15. A compilation never leaves its thread and never nests, which is what a context object would encode; RyuJIT keeps its own state per thread the same way. Shared engine tables keep their own locks, the native glue has real guards and critical sections. |
| D28 | **The network stack is one host service (`OsNet.Network`, ports only) under one sleeping lock. Received frames are handled on the interface's receive thread; every operation ends by delivering its loopback frames, waking the endpoints that changed outside the lock, then sending the acknowledgments it owes. Sending never blocks: unresolved neighbours queue frames, a full transmit ring drops them** | Done (P5) | §3.6, §3.8's sleeping mutex for the network. Per-connection locks would buy nothing at this scale: the lock is held for one frame or one call. Waking before acknowledging lets the woken caller run while the receive thread still works; a send that could block under the lock would stall every socket. |
| D29 | **The socket ABI runs on one static stack and resolver (`OsNet.Platform.SystemNetwork`), as the file ABI runs on one static namespace; the host attaches its interface and configures it (`Network` section). Loopback works without the host** | Done (P5) | The ABI is bound statically (D18). Apps run without the host (the kernel's tests, the recovery shell) still get loopback sockets, as they get the ramdisk; the network on the wire is the host's, as the disk is, so the recovery shell lost `net`, `ping` and `host` to the host's shell. Descriptor ownership per app is P6's (S1). |
| D30 | **Event ports take sockets only (EPERM otherwise, as epoll); poll takes every descriptor, but only sockets wake a waiting poll** | Done (P5) | Tech-Debt S25. Files are always ready, as POSIX has them; the console's input cannot be asked without waiting for a line (Tech-Debt S27). |
| D31 | **One descriptor table for the system; every descriptor belongs to the app that opened it (its scope, or its listener's for an accepted socket), and stopping the app closes them** | Done (P6) | Tech-Debt S1. Ownership is what stop needs; a table per app would only renumber. One numbering keeps a descriptor meaningful to every app and host service, as objects are shared too. Closing wakes threads blocked on a descriptor, which is how a blocked app is stopped. |
| D32 | **Load contexts: one shared context (the ramdisk's `/system`, `/disk/shared`) and one collectible context per app; a shared location wins over an app's copy; a private assembly name is loaded by one live app context at a time (contexts app code makes may hold it too, D81); an assembly no context has is asked of the host's resolver thread** | Done (P6) | §3.11. Reflection maps metadata to types by assembly name (one image-wide metadata blob), so two live copies of a name would be ambiguous. The nucleus does not read the disk (D23): the host resolves, and the asking thread waits with a timeout, as it may hold engine locks the resolver's code needs. |
| D33 | **A context is unloaded when a collection finds nothing outside it referencing its types or code; its MethodTables and statics live in its own chunks of a type heap whose addresses are never reused; its code returns to the code heap's free list; a reclaimer thread purges the engine's tables** | Done (P6) | §3.11. While a context unloads its statics are not roots; it stays if a live object has one of its MethodTables, a live delegate or any stack word points into its code, objects of its types wait for their finalizers, or the engine is building something of it. Never-reused MethodTable addresses make every cache keyed by MethodTable (cast, interface dispatch, generic virtual, reflection) safe without flushing. The context switch clears caller-saved registers, so an idle CPU's interrupt frame does not keep the last app's references in front of the conservative collector. The type system's own caches are not purged (Tech-Debt E23). |
| D34 | **Sharing between apps: shared types only (checked at export and by proxies), services and callbacks through revocable proxies that a source generator writes into the contract assembly; a call after the exporter stopped throws `ServiceRevokedException`** | Done (P6) | §3.11, open decision 9. A generator needs no engine support and runs at build time; JIT-time proxies would need synthetic types in the engine. Proxies are the contract shape hard isolation (P9) will reuse with copying proxies. |
| D35 | **An exception nothing handles on any app thread, work item or finalizer is caught at that boundary (`ExceptionHandling.SetUnhandledExceptionHandler`), the thread unwinds, and the app whose code threw is stopped with exit code 255; `Environment.FailFast` ends the calling thread and its app** | Done (P6) | Tech-Debt C28. Upstream ends the process; here the process is the app. The exception's recorded frames name the app, so attribution does not rely on the execution context. Unwinding releases the locks the failed frames held, which ending the thread in the first pass (D17) did not. |
| D36 | **App model: an app is a classic `Main` or a host-aware `IAppStartup` (named by `[assembly: AppStartup]`) in a container of host facades; no per-app `TaskScheduler`** | Done (P6) | §3.7. The execution context already carries the app's scope to its threads, work items and continuations, which is what attribution needs; a scheduler of its own would not stop running code either. Stop is cancellation, then closing the app's descriptors. |
| D37 | **The GC is upstream's standalone GC built into the nucleus with C++ glue forwarding to C# (`1-boot/memory/gc-native`, `Runtime/GcEnvironment`): regions over a premapped whole-RAM range in the lower half, handed over as large pages; cooperative mode is "interrupts off"; per-thread allocation contexts; suspension parks CPUs; collectible contexts use upstream's collectible types (a keeper per context, the Collectible flag on an unloading context's MethodTables and on every delegate type)** | Done (P7) | §3.9, open decision 7. The `BUILD_AS_STANDALONE` interface is the narrow one CoreCLR and NativeAOT both use; the glue stays thin because the kernel's C# owns threads, memory and the stack walk. Large pages are upstream's own "committed once, never decommitted" mode, which is the whole-RAM heap. Regions tell an offset from an address by sign, so the heap cannot be in the higher half. Interrupts-off cooperative mode keeps the stop IPI out of the allocator without GC polls. The unload check moved into marking because the GC exposes no point between marking and sweeping; keepers reproduce every condition of D33. |
| D38 | **P7 ships with conservative stack roots; precise roots and safe points move to Later** | Done (P7) | Precise roots need, besides the GC info now kept: a C++ GC info decoder driven by the C# unwinder's register sets, ILC frames' GC info (or conservative scanning of them), transition frames, and threads stopped at safe points (return-address hijack from the stop IPI, or GC polls), since a thread stopped at an arbitrary instruction is precise only in fully interruptible code. That is a phase of its own; conservative mode already gives the generational, compacting collector its gains (P7 results). Tech-Debt R29, C30, C31. |
| D39 | **The code cache's own flat image format, keyed to the engine: the kernel's build id, the JIT's instruction-set fingerprint and the GC configuration refuse an image whole; each module is checked against its MVID when first used, and a method whose dependencies changed or whose symbols no longer resolve is compiled instead** | Done (P8) | Open decision 8. ILC's object writer (ELF with relocations) was the candidate container; the cache needs lookup by a method's encoded identity, symbols that are type-system entities rather than linker names, and lazy linking per method, all of which ELF would only wrap. Units are checksummed (FNV-1a) against corruption, not signed: only the host writes them (D43). |
| D40 | **Every compilation is relocatable and recorded; nothing the JIT is told depends on run-time state** | Done (P8) | Tech-Debt E17. `CORJIT_FLAG_RELOC` makes RyuJIT report every handle and address it embeds; each callback notes what the address it hands out stands for, so a relocation becomes a symbol. A class with a constructor is always reported needing initialisation (the inline check is a compare and a branch), since the constructor may not have run in the boot that runs the code. Code never embeds a GC-heap address: GC statics and string literals are reached through their holder or handle, re-resolved per boot; write barriers are helpers called by symbol. Its steady-state cost, measured in Runtime-Perf-Plan.md S0, is within noise, so it stays. |
| D41 | **The boot set's cache is made at image build time by a training boot and ships in the ramdisk; the rest of the shared context's code and each app's is cached on the data disk by the host. App code is cached per app and linked into the app's own context, so it is freed with it** | Done (P8) | The host compiles itself before it can mount the disk, so the boot set's cache must be in the ramdisk; one boot of the finished image (`jitcache.train`, no tiering, so the code is optimised) is the only way to produce it, since the engine runs only in the kernel. Units are per load context: an app unit's symbols resolve against the app's context, and its records and memory go at unload (D33). The shared disk unit is written when the host stops; an app's when it ends, after its context was asked to unload (its private assemblies are then free for the next app) and while the engine still holds it. |
| D42 | **Tier-0 code of the shared context is freed once optimised code replaces it and a collection's conservative stack scan finds no word in it** | Done (P8) | Tech-Debt E14. After the precode's cell leads to the optimised code, only stacks (return addresses, saved registers) can still reach the tier-0 code or its counting stub, and the collector already scans every stack word. An app's tier-0 code goes with its context. The code heap grows by 64 MiB segments in the near-kernel range and throws `OutOfMemoryException` when that is used up. |

| D43 | **A code cache unit is keyed to its universe (the trusted one, or isolated universes of one app) and linked only into a universe of that key; the codec names entities in the universe it is given. The cache is in a directory private to the host's own code: apps, trusted or isolated, cannot open anything under `/disk/cache`** | Done (P9) | Tech-Debt E26. Units name entities by MVID and token, the same in every universe, so the key is what keeps one universe's code out of another's. Keeping the store where only the host writes closes the trust gap without signatures: a signing key would have to live somewhere the host reads and apps do not, which is the same private directory. Trusted apps lost nothing they used. |
| D44 | **Opt-in, reserved for later use: isolated apps reach services through copying proxies and dispatchers the contract's generator writes, over a kernel transport that copies byte requests and replies between universes (`OsNetApps_Cross*`) to one broker per universe; references to services cross as handles usable only by the universe they were handed to** | Done (P9) | Open decision 10. Copying needs no engine support beyond moving bytes, so no object of one universe is ever reachable from another; the generator already knew every contract. A thread hop per call (to the host's pool) keeps each universe's code on its own threads, so a universe's teardown never leaves another's frames on a dead thread; it costs a few tens of microseconds per call under TCG. Calls into an isolated universe time out (30 s), so an app that stops answering holds no trusted thread. Transfer (moving a buffer instead of copying it) and cancellation across universes are left for later (Tech-Debt E28). |
| D45 | **Opt-in, reserved for later use: an isolated universe is an `AppTypeSystemContext` of its own whose one load context is collectible: its own CoreLib, framework copies, statics, string literals, JIT helpers, class-constructor runner, thread pool domain and finalizer loop. Its threads are tagged with it; teardown wakes and ends them at their next wait from its own code, frees the GC handles its code allocated, and unloads its context, which drops the universe whole** | Done (P9) | The engine's tables were already keyed by type-system entity, so a second universe needed the remaining globals made per universe (Tech-Debt E23's fix for isolated apps). Duplicating the framework costs memory and start time per isolated app (P9 results), and isolation is for untrusted apps only: trusted apps keep sharing objects. Ending threads only at their universe's own waits never abandons another universe's locks; one that never waits keeps the universe, which the teardown logs (Tech-Debt C32). |
| D46 | **virtio-gpu is a host driver like virtio-blk and virtio-net (`OsNet.Drivers`, `gpu0`), 2D for now: fenced control commands in pooled DMA slots, each submitter blocking until the completion thread finishes its command; the cursor queue reclaimed lazily; display events on the configuration interrupt. The console draws on a display surface (`IDisplaySurface`, the seed of GPU-Plan §4.0's presentation port): the GPU's scanout when there is one, else the firmware framebuffer, which the host claims either way. The display asks for a mode; the surface's one consumer applies it under its own lock** | Done (GPU-Plan V1) | §3.5, GPU-Plan §4.0. Blocking submitters keep the console's present path free of allocations and continuations; an awaitable completion (virtio-blk's shape) waits for a swapchain that queues frames (V4). One consumer per surface lets a mode change replace the pixel memory without a lock on every row: the new resource goes on the scanout at the next present, once drawn. Claiming the framebuffer keeps D22: the nucleus log stays on serial while the host holds the screen, and virtio-vga shows its VGA side again when the host's driver resets the device, so the recovery shell is seen. Write-combining is not needed: a 2D resource's backing is guest RAM, which the host copies on each transfer. The tests need no host GPU, so they are part of `dotnet build -t:Check`. |
| D47 | **virtio-gpu's 3D plumbing in the same driver: contexts of a chosen capset (Venus), each ring a fence timeline whose fences the completion thread completes; a submitter blocks or awaits a pooled waiter, so neither allocates. Blob resources map into the host-visible region, which the driver maps whole once per caching mode the host's map info asks for; the guest picks each blob's offset. The capability API maps a BAR's memory uncached, write-combining or write-back, with 2 MiB pages, and refuses a range outside the BAR, whose size the nucleus probes at enumeration. A context owns its blobs; the driver releases everything when it stops, after the device reset that releases them in the host** | Done (GPU-Plan V2) | GPU-Plan §4.0, §4.2, §4.5a. QEMU holds a fenced command's answer until its fence retires, so the answer is the completion: a fence timeline per ring needs no fence memory and no polling. Fences are taken under the same lock as the enqueue, since the device retires every fence up to the signalled one on a ring. Waiting is the caller's choice: blocking for simple callers, an awaitable whose continuation runs on the pool for a swapchain (V4), so the completion thread never runs user code. A whole-region view per caching mode makes mapping a blob cost the device command only, and never consumes address space; one physical page is seen through two caching modes only across blob lifetimes, and the host backs each mapping with the blob's own pages. Write-back is what the host asks for its shared memory (Venus's reply and ring buffers); write-combining waits for VRAM (G1). Bounds come from the BAR, not the driver's request, which closes Tech-Debt S28. The Venus tests need KVM and a host GPU, so they are opt-in (`dotnet build -t:VenusTest`). |
| D48 | **The Vulkan front end (`OsNet.Vulkan`) is the loader and the driver at once: apps load `libvulkan.so.1` / `vulkan-1` by name through the BCL's NativeLibrary, which the host answers with a library of managed entry points (`SystemNative_LoadLibrary`, `SystemNative_GetProcAddress` in `OsNet.Platform`); `vkGetInstanceProcAddr` and `vkGetDeviceProcAddr` hand out the addresses of static methods with the C signatures, which app code calls through `delegate* unmanaged`. Handles are the front end's (kind, generation, slot), checked on every call; objects belong to the VkInstance that made them, and an instance to the app that made it, released when the app's scope ends (`IAppResources`). Backends implement an interface shaped for a native driver (memory types, command recording into backend command buffers, queue submission signalling fences, pipelines from SPIR-V); objects are created with the front end's handle, which Venus uses as its object id** | Done (GPU-Plan V3) | GPU-Plan §3.4, §4.0. Both common .NET bindings (Vortice.Vulkan, Silk.NET) load the loader with NativeLibrary and call everything through function pointers, so an IL library behind NativeLibrary serves them unmodified; on x86-64 the managed calling convention is SysV, and an unmanaged call needs no GC transition here (D18's reasoning), so a plain static method is a valid C entry point. `[DllImport("vulkan-1")]` bindings would need the binder to index the Vulkan assembly (not done: neither binding uses it). Checked handles keep a stale or forged handle from reaching another app's objects; generation counters make reuse safe. Handles that are valid Venus ids let structures that name objects pass to the host unchanged, and the AMD backend finds its objects through the front end (`IGpuObjects`). Releasing per instance matches Venus's per-context lifetime: one context per instance, destroyed whole. |
| D49 | **The Venus encoder is generated by `3-system/graphics/tools/gen-venus/gen-venus.py`, which imports venus-protocol's own parser and protocol analysis (`vkxml.py`, `vn_protocol.py`, vendored unmodified with vk.xml and the Venus XMLs in `3-system/graphics/tools/venus-protocol`) and writes C#; the output is checked in and `dotnet build -t:HostTest` fails when it is stale. Coverage is a manifest (`3-system/graphics/tools/gen-venus/venus-subset.txt`): the commands the front end forwards and the pNext structures it carries, everything they reach generated** | Done (GPU-Plan V3) | GPU-Plan §8 (encoder coverage). Reusing venus-protocol's analysis makes the C# encode exactly what Mesa's C encodes (array lengths, conditional members, partial output structures, renderer conditions on chains); the tests prove it byte for byte against streams from venus-protocol's C encoder (`3-system/graphics/tools/venus-vectors`). Checked-in output needs no generator to build or test, as the JIT callback tables. The generator handles the whole protocol; the subset keeps the assembly, its JIT work and the audited surface to what the front end implements, and grows a line per command. |
| D50 | **The Venus backend: one context per VkInstance; calls that need the host's answer (creations, queries) go on ring 0 with a seek of the reply stream and block for one round trip, the rest join the stream until something needs the renderer; each queue is bound to a ring of its own (VkDeviceQueueTimelineInfoMESA), and a vkQueueSubmit goes inline in a command fenced on that ring, so a VkFence is that ring fence: waiting needs no host call. Host-visible memory is a blob of the context (blob id = memory id) mapped in the host-visible region. A failed or unanswered submission, or a reply that never comes, loses the context: its rings fail, waiters wake, and every call returns VK_ERROR_DEVICE_LOST** | Done (GPU-Plan V3) | GPU-Plan §4.5, §4.5a. A ring retires a fence only after the empty submission virglrenderer queues behind it signals, which Vulkan defines as "everything submitted before is done", so the host's fence is signalled too. Synchronous creation (about 0.1 ms each) keeps every error the app's to see; Mesa's asynchronous creation is an optimisation left for later. Treating the first timeout or missing reply as device loss (Tech-Debt S36) turns a dead context into an error the app handles instead of a hang. Submitting and waiting allocate nothing. |
| D51 | **Vulkan graphics in the front end and Venus backend use Vulkan 1.3's dynamic rendering, not render passes: pipelines name their attachment formats (VkPipelineRenderingCreateInfo), command buffers render between vkCmdBeginRendering and vkCmdEndRendering; images, views, copies, clears, image barriers (both vkCmdPipelineBarrier and synchronization2's) and binary semaphores join the backend interface, and a submission reaches the backend as batches with their waits and signals. The front end clears what a pipeline or attachment ignores before forwarding, tracks each binary semaphore so no wait reaches the host without a signal before it, and rewrites the present layout to GENERAL for the host** | Done (GPU-Plan V4) | GPU-Plan §4.0, §4.6. Vortice.Vulkan's own samples render with dynamic rendering and synchronization2; a native backend begins and ends rendering directly, so render passes would only be a front-end lowering, left until an app needs them (Tech-Debt S38). Venus follows every pointer it encodes, and the specification lets apps leave garbage where state is ignored (dynamic viewports, a discarded rasterizer, depth state without a depth attachment), as with descriptor writes (D48). A wait without a signal would hang the host's queue until the 5 s timeout turned it into device loss; refusing it keeps the app's mistake the app's. The host device has no swapchain, so a present layout is invalid there; Mesa's Venus driver rewrites it the same way. |
| D52 | **Window-system integration is the front end's: VK_KHR_surface with VK_KHR_display, whose one display is the screen the host lends (`IScreen`) and whose one mode is the size that screen asks for, and VK_KHR_swapchain, FIFO and (since UI-Engine-Plan S41) MAILBOX. A swapchain presents through a presentation port (`IPresentationPort`, which the screen lease implements): its linear images sit at offset 0 of host-visible memory, which Venus exports as a dma-buf blob that SET_SCANOUT_BLOB shows in place; ports that cannot scan out get each frame copied into their surface. A present submits an empty batch that consumes its semaphores and signals the image's fence; a presenter loop per swapchain awaits the next refresh, takes the image (in MAILBOX the newest; the ones it replaced free once their fences signal), awaits its fence and the device's acknowledgement, through pooled awaitables. Acquiring hands out only images neither queued nor shown, so their semaphore and fence need no GPU work** | Done (GPU-Plan V4) | GPU-Plan §3.4, §4.0. Venus forwards no swapchain (Mesa's Venus driver also does WSI in the guest). With no window system, VK_KHR_display is the standard surface: Vortice exposes it, it needs no extension of ours, and display, mode and plane map onto the lent screen; VK_EXT_headless_surface presents nowhere by definition, and an os.net surface extension would not be callable through unmodified bindings. Blob scanout follows the sources of QEMU 11.1.3 and virglrenderer 1.3.0: a Venus context blob's fd is the resource's dma-buf, host-visible Venus memory is always exported (as a dma-buf when the host driver can), and QEMU imports a scanout blob at offset 0 with an implicit modifier, so a linear image at offset 0 is shown as drawn; `dotnet build -t:VenusTest` reads it back through QEMU's display (VNC over egl-headless). Without a copy, a frame costs the guest no CPU copy and no transfer, and the port shape lets G8's copy and G9's page flips slot in. Free images on acquire keep semaphores honest without importing host sync files; the queue they wait behind paces the app at the refresh rate, and a pacing thread's sleep stands in for a vertical blank that virtio-gpu does not report (a System.Threading.Timer was tried first; once its firing never came, Tech-Debt T13). |
| D53 | **The GPU harness is the Venus tier (`dotnet build -t:VenusTest`, opt-in): it compares every sample scene with a reference image three ways, as the app reads its still frame back off screen and from its swapchain (written to the data disk, copied out of the disk image) and as the scanout shows it (QEMU's VNC server over egl-headless). References are rendered by the same app assemblies on stock .NET with the host's own Vulkan driver (off screen, the frame `--frame` names, the harness's 640×400), kept as PNGs with a manifest of renderer and pixel digests in `4-apps/graphics/tests/reference`, and only `dotnet build -t:GpuReference` writes them. An image matches when no channel differs by more than a threshold, except where an edge moved by up to a pixel (the other image has a match within a pixel, both ways), and a small budget of pixels may still differ; the fixed-point Mandelbrot must match exactly. A mismatch leaves the image, the reference and a difference map in `build/gpu-harness`. The target skips, saying why, without KVM, a render node, QEMU's Venus device and egl-headless, or the guest's Venus capset** | Done (GPU-Plan V5) | GPU-Plan §2, §7. A reference from the host's driver shares the GPU and the SPIR-V with the guest but none of the path under test (front end, encoder, virglrenderer, blob scanout), so on one GPU the guest must match it bit for bit, which all twelve captures do; the tolerance matters only on another GPU or driver, and for the AMD backend (G7, G8). References the guest rendered would catch changes, not errors present when they were made. The shift rule excuses what rasterisation rules and interpolation precision move without excusing a one-pixel feature that vanished, which a plain per-pixel threshold cannot tell apart. A still frame makes the scanout the same whenever it is read; 640×400 keeps the four references at 200 KiB. The data disk already carries files between guest and host, and the FAT driver writes through; dumping megabytes over serial would scroll them through the console. The name stays `venus-test`: the tier, the docs and the VS Code picker know it, and the hardware track gets `gpu-check` (GPU-Plan §7). |
| D54 | **GPU performance baselines (GPU-Plan §4.5a) are a file in the repo (`4-apps/graphics/tests/harness/gpu-baseline.json`): nineteen metrics (virtio-gpu ring round trip, Venus reply, the vkQueueSubmit call, fence and dispatch round trips, GPU copy throughput within VRAM and into host memory, app-thread time per frame, FIFO interval and its spread, present to shown, showing a frame, the copy path's row copy; since S39, small buffers with host-visible or device-local memory of their own and freeing one; since S41, present to shown on an idle swapchain and in MAILBOX, and MAILBOX's interval), each with its rule, the host's load before its step, and the environment (host GPU, driver, QEMU, virglrenderer, kernel, CPU, commit). Every Venus run writes its own (`build/gpu-harness/measured.json`) and is judged against the file: a metric regresses beyond a ratio of its baseline plus a slack. A timing counts only when what it depends on was quiet in the second before its step, with the guest idle (the host's CPUs at most 50% busy, and for anything that touches the GPU its GPU at most 10%), and the environment's GPU, driver, QEMU and virglrenderer match; allocations always count (0 B per frame and per submission, asserted by the steps). A baseline is recorded on purpose only (`dotnet build -t:GpuBaseline`), from a complete run on a quiet host** | Done (GPU-Plan V5) | The host's GPU is also the desktop's and other workloads': in V4 a busy host moved an empty submission from 0.11 to 11–17 ms, and a native compute load that keeps it 100% busy moves it to over 100 ms; no fixed threshold tells that from a regression. Measuring the load with the guest idle separates everyone else's work from the guest's own, so a busy host turns those metrics into notes, and the run still passes. Pacing too: FIFO held 60 fps with the host's GPU 57–73% busy (V4), but a saturated GPU drops it to 11–18 fps and puts 150 ms between present and shown, with nothing wrong in the guest. Each benchmark stops after 10 s, so a busy host slows a run without timing it out. A ratio with a slack keeps medians of a tenth of a millisecond from failing on microseconds of noise. A driver or QEMU update moves the numbers legitimately, so a different environment asks for a new baseline instead of failing. |
| D55 | **Calls bind to final code through the precode: JIT-compiled code calls a method's precode directly (`call rel32`), and once the method's code is final (optimised, or tier 0 that tier-up gave up on) its precode's first instruction becomes a `jmp rel32` to that code, by one aligned 8-byte store while other CPUs may run it. Vtable slots, delegates and function pointers keep the precode; call sites and slots are never patched** | Done (Runtime-Perf-Plan E30) | Tech-Debt E30, T19. Indirect branches are the cost under KVM: a direct call went `call [cell]`, a virtual or delegate call reached the precode's `jmp [cell]`. Rebinding the precode removes the precode's indirect jump everywhere at once, keeps every entry point stable (delegate equality, `Delegate.Method`, unload keepers), and changes no fact in cached code: it still names the callee's entry point (D40), and a precode is never rebound to code that can be freed (D42) nor across contexts (D33: it lives and dies with its method's context). The store replaces one whole instruction at +0 with another that ends before +8 and reaches the same code, as CoreCLR's x64 precodes and HotSpot's call sites are patched; `jit.nobind` keeps precodes indirect. Patching call sites or vtable slots to the code itself was measured not worth it: a direct call to a bound precode costs what a direct call does (0.74 ns), and a slot would save one direct jump of an indirect call (about 0.4 ns of 7). |
| D56 | **The GC's regions are sized from the heap (a 256th, 1 to 4 MiB: 1 MiB at 512 MiB of RAM) instead of upstream's 4 MiB, and an allocation the GC refuses while a context is unloading waits for it: up to three full collections, each after the finalizers the last one queued ran, before the heap counts as exhausted. The host collects an ended app's context three times at once before backing off** | Done (Tech-Debt T15) | Runtime-Perf-Plan.md §11. Upstream picks its region size for a range at least twice the memory it may use; here the range is the memory (D37), so each generation's minimum of one region and LOH's and POH's large regions (8 units) are memory lost: 76 MiB of UEFI's 240 MiB heap at 4 MiB, 19 MiB at 1 MiB. A context whose last references are finalizable objects of its types (weak references, conditional weak tables) goes only a collection after their finalizers ran, so Roslyn's needed four collections, which the host's delays spread over 1.1 s while the next app (csi) already read 60 MiB of references; the refused-allocation wait makes memory an unloading context still holds count before the machine halts. The wait applies only where the thread may block (interrupts were on, no kernel lock or spinlock) and is bounded, since a finalizer may wait for the allocating thread. What is left is the range itself (Tech-Debt R36) and the type-system records a trusted app leaves (E23). |
| D57 | **Small objects, arrays and strings are allocated by assembly fast paths (`RhpNewFast`, `RhpNewArrayFast` in `1-boot/machine/boot/entry.S`) that bump the thread's allocation context with interrupts on and commit with one store; the interrupt entry moves a fast path interrupted before its commit back to its first instruction. GC stress counts down inside them** | Done (Tech-Debt R33) | Runtime-Perf-Plan.md §11. The C# fast path saved the flags, disabled interrupts and was reached through three calls: 7.8 ns per small object against stock's 3.4 ns, now 3.6 ns. Threads are stopped at any instruction (D38), so an allocation must never be seen half-done; upstream gets that from safe points, an interrupts-off section got it at a cost, and a restart range (as Linux's restartable sequences) gets it for free: until the commit the fast path writes only memory beyond the context's pointer, which belongs to no object, and its arguments stay untouched, so starting again is always correct, whether the interrupt was a collection's stop, a preemption, or a migration to another CPU. Contexts stay per thread, so nothing else writes one while its thread runs. |
| D58 | **The native heap is a two-level segregated fit (TLSF) with boundary tags in its 16-byte header: allocation and free take constant time and free blocks merge at once. The code heap keeps its address-ordered list of freed ranges out of band, found by binary search** | Done (Tech-Debt R34) | Runtime-Perf-Plan.md §11. First fit over one address-ordered list made every allocation and every free walk the list; unloading Roslyn's context (74,000 native blocks, 55,000 unwind records) spent 1.5 of its 1.6 s there, now 61 ms. TLSF bounds both operations without a per-CPU cache and without new memory: the header was already 16 bytes, and a free block holds its links in its payload. The code heap's metadata stays out of the code, so freed code can be filled with `int3`; its allocation is 0.5% of Roslyn's busy samples, so it stays first fit. The kernel lock still guards both (Tech-Debt R27). |
| D59 | **JIT-compiled code is given the highest x86-64 level the CPU and the saved state allow: v3 (AVX, AVX2, BMI, FMA) with the YMM state enabled, v4 (AVX-512 F/BW/CD/DQ/VL, and the VBMI groups the CPU has) with the opmask and ZMM state; the kernel image stays at v2. Interrupt entry saves the enabled state with XSAVEC where the CPU has it (XSAVE otherwise), sized from CPUID leaf 0xD, and issues VZEROUPPER before the handlers' legacy-SSE code; a switch at a call saves none, and clears every vector register whole. AVX-512 is on by default, under TCG as under KVM; `isa=v2`, `isa=v3` or `isa=v4` on the kernel command line caps the level. Vector&lt;T&gt; stays 16 bytes** | Done (Runtime-Perf-Plan S3) | Runtime-Perf-Plan.md §12. Interrupt entry is the only save path: the SysV ABI makes every vector and opmask register caller-saved, so a switch at a call needs none, and a preempted or stopped thread's state is on its own stack whatever CPU resumes it. XSAVEC skips components in their initial state, so an interrupt of code with clean upper halves costs what it did at v2 (166 ns round trip either way under KVM; 170 ns with every ZMM and opmask register dirty); XSAVEOPT's modified optimization is unsafe for a save area on reused stack. AVX-512 against AVX2 alone on the S0 host: faster on five of the six vector benchmarks (span search 14.5 against 25.4 ns, UTF-8 32–37 against 50–51 ns) and slower on one (`IndexOfAny` of chars, 67 against 48 ns, as stock .NET's own AVX-512 path), at stock .NET's numbers on all six; nothing else moved. TCG implements AVX2 and not AVX-512, so it runs at v3 there; its AVX2 code measured 1.1–1.9 times as fast as its SSE code, so no hypervisor check is needed (§12). Vector&lt;T&gt; is laid out by the app type system at 16 bytes and that size is part of every cached method's layout assumptions; widening it is Tech-Debt E35. A boot image's code cache is trained at the training machine's level, so a capped boot or another CPU refuses it (E37). |
| D60 | **A pool worker with nothing to do parks without spinning (`UnfairSemaphoreSpinLimit` 0, against upstream's 1,024), and under a hypervisor an idle CPU polls its run queue for 50 µs, interrupts on, before it halts; a CPU that polls needs no wake IPI (`sched.idlepoll`, 0 off; bare metal does not poll)** | Done (Tech-Debt R35) | Runtime-Perf-Plan.md §13. Upstream spins because waking a parked thread is dear; under KVM the dear part is the wake IPI and the halted CPU's exit, both hypervisor exits, which polling removes whenever the next wake comes within the poll (wake IPIs per request 1.3 → 0.1 in a closed loop). HTTP against 4-apps/web/Web: 25% more requests per second, p50 and p99 lower at every load, 18% less host CPU per request in the closed loop and 7% at 5,000 requests/s; a wake-up round trip 37 → 21 µs. Spinning less alone saved CPU and cost latency; polling longer bought latency with CPU at a fixed load, and 50 µs was the measured point that improved both against upstream. Polling counts as guest busy time; KVM's own halt polling (200 µs on the measuring host) costs the host as much while a vCPU halts. Compensation (D24) is unchanged. |
| D61 | **Methods of the async calling convention (runtime-async) are compiled optimized at their first call and never tier: each has one code version** | Done (Tech-Debt R35) | A continuation points at resume data in the code version that suspended it, and the resumption stub resumes through the method's precode. Tiering would resume tier-1 code with a tier-0 continuation (another layout and state numbering), and D42 freed the tier-0 code a pending continuation still read: 4-apps/web/Web crashed under a client that was not the bottleneck. It costs the first HTTP request to 4-apps/web/Web 382 → 417 ms (medians), as its async methods compile optimized cold. Letting them tier needs a resumption stub bound to the code version that suspended (Tech-Debt E38). |
| D62 | **A write barrier keeps its slot in rdi and its reference in rsi throughout, and the four barriers lie in one range: the interrupt entry marks the card of the saved rdi when it interrupts code in that range. Bulk reference copies and clears run in 16 KiB chunks with interrupts off** | Done (Tech-Debt C36) | Runtime-Perf-Plan.md §14. Threads stop at any instruction (D38), so a collection could see a store without its card, and once the barrier had shifted the slot out of rdi a compaction could move the parent and the card went to its old address. Marking the card on entry needs no fix-up of the interrupted code (a card set early is harmless), and the slot left in rdi is an interior pointer the conservative scan pins the parent by. memmove's and memset's byte loops could leave a collection half a reference; a chunk with interrupts off is atomic to a collection and bounds interrupt latency to microseconds. A region-aware barrier (CoreCLR's) was measured alongside and not adopted: it did not change the cards' share of a collection. |
| D64 | **Everything above the platform layer is portable .NET: apps and their libraries run unchanged on os.net, Linux and Windows; dependencies point down the layers only (§3.14)** | Rule since 2026-11-29; existing code under review (Tech-Debt §8) | Most of the OS is JIT-compiled .NET already, and only drivers and the nucleus need to be os.net's. Keeping apps portable lets them be developed, tested and run on any .NET, and makes the UI stack a cross-platform desktop stack (Cross-Platform-Plan.md). |
| D63 | **The GC's gen0 budget is an eighth of the heap, capped at the last-level cache, 8 to 32 MiB (32 MiB at 512 MiB of RAM), against P7's sixteenth** | Done (Runtime-Perf-Plan S4) | Runtime-Perf-Plan.md §14. P7 tuned it under TCG. Under KVM each collection has a fixed cost (stopping every CPU, scanning the old generation's cards) that small collections pay in full: the allocation benchmark spent 26–29% of its time in 173 collections at a sixteenth and 17–21% in 95 at an eighth; 4-apps/web/Web ran 17 instead of 29, Roslyn's compile time, pauses and peak heap and HTTP latency did not move beyond noise. 64 MiB cut the benchmark to 14% but turned 4-apps/web/Web's young collections into 28 ms gen1 ones and slowed Roslyn by 3%. The price is cache locality: allocation sweeps as much memory as the host's L3 between collections, so allocation microbenchmarks run 4–11% slower, the benchmark's sequential runs take as long as before and its parallel runs 12% less (Tech-Debt R40). |
| D67 | **os.net's own tools are C#, not Python: a single-file tool is a file-based program with no project, a project only for code that spans files or is shared** | Done (Build-Plan.md M4–M6, user, 2026-12-01) | One language for the project's code, run by the SDK the build already needs; `dotnet run --file` makes a one-file tool as light as a script. Exceptions: upstream's vendored Python (venus-protocol), and `gen-venus.py` over it, which a port would fork; its staleness check is .NET. Tools outside the repository (qq) may be Python. |
| D68 | **Host code is apart from image code, and the build's glue is .NET: what runs on the development machine is under a `tools/` or `tests/` folder (not `tests/apps/`), builds into `build/host/`, and the image takes nothing from there; the programs outside .NET the build and the tiers run are listed in one manifest (`common/build/prerequisites.targets`); fetches, native libraries and QEMU runs are MSBuild targets, C# tasks and one C# runner, not shell scripts** | Done (Build-Plan.md M7–M11, user, 2026-12-01) | Which code may end up in the image is then visible from its path and enforced (`TreeCheck`, the image targets), not a convention; a missing tool is named before the build starts; the QEMU machine is described once. The external tools themselves stay (clang, lld, llvm, xorriso, mtools, dosfstools, glslc, git, tar, QEMU); replacing one is new code to own. |
| D66 | **The build is MSBuild: `dotnet build` at the root builds everything, and the test tiers are its targets; make is gone** | Done (Build-Plan.md M1–M3, user, 2026-12-01) | The .NET SDK is required anyway; make and the shell tools its recipes used are not. One graph builds every project in parallel with MSBuild's own up-to-date checks, where make started an SDK per project from hand-written dependency lists. Native tools (clang, ld.lld, xorriso, mtools, QEMU) and the Python harnesses stay behind `Exec`: none fits MSBuild's normal flow. Interactive boots stay `dotnet run --project common/tools/qemu`, since MSBuild gives a tool no terminal. |
| D65 | **Every UI is built on Blazor Native; the Vulkan samples are driver tests and stay independent of it** | Decided (user, 2026-11-29) | One engine for every UI, as one portable library (§3.14). The samples (`4-apps/graphics`) test the Vulkan front end, Venus and later the native backends; a dependency on the UI engine would put it under every driver test. They keep their glue (`4-apps/common/Vulkan`), of which Blazor Native took a copy at the split that is now its renderer's own: the two may diverge. Closed Tech-Debt L4 (samples in a window elsewhere: not needed) and L10 (the copy: accepted). |
| D69 | **Manifest resources are served at run time, in ILC's own blobs, per assembly and in place: each loaded assembly with resources gets a run-time module of its own in its universe's NativeAOT module list, whose `BlobIdResourceIndex` covers only its resources and whose `BlobIdResourceData` is its own resources directory where the image lies; both are made at load and dropped when its context is reclaimed** | Done (Tech-Debt E41, 2026-12-01; per assembly since 2026-12-02, Tech-Debt E42) |
| D70 | **GPU firmware is the one non-IL input: AMD's microcontroller firmware is taken from `linux-firmware` at build time, checked against a hash manifest in the repo, carried only in device images, and never committed** | Decided (user, 2026-12-02) | It runs on the GPU's own microcontrollers, not the CPU, and the GPU does not run without it; its licence allows redistribution unmodified (GPU-Plan.md §4.1, GPU-Device-Plan.md §4.2). |
| D71 | **Shaders for the AMD backend are compiled on the development machine at build time by RADV (route B) and converted there into os.net's own format; a managed compiler (route A) replaces that step later, behind the same format** | Decided (user, 2026-12-02) | R3's census: 19 modules, all state static, so build-time compilation covers the samples and the UI now, while route A is 10–22k lines of C#. Converting at build time keeps Mesa's internal structures out of the image (GPU-Device-Plan.md §3.3, §10). R8 built it: the format is [GPU-Pipeline-Format.md](../3-system/graphics/GPU-Pipeline-Format.md), the bundle `/system/amd-gfx1103.pipelines`. |
| D72 | **Device memory is pinned and owned by its driver: it never moves and outlives the device's use of it. The AMD GPU's system memory is one pinned GC array (512 MiB, the GART's size) the driver takes at start, maps into VMID 0's GART once by its frames (`OsNetCap_PhysicalRuns`) and sub-allocates as managed memory; it lets the array go only after the GPU stopped using it, the GART was unmapped and the registers put back, and keeps it for the rest of the boot otherwise. Replaces GPU-Plan §4.5a's "device-visible memory never lives on the GC heap"** | Done (user, 2026-12-02; GPU-Device-Plan.md §10) | The user: per-allocation DMA memory (14 ms each, Tech-Debt R43) and a GART update per allocation were workarounds, and slow, for what one block in the pinned heap gives, which all code can read and write since it is managed. Sound because the GC heap is every frame left at boot, mapped once and never unmapped (D37; `KernelAddressSpace.Decommit` now refuses it), and a pinned object never moves, compacting collector or not; the rule's intent, nothing moving under a device, holds. The nucleus learns nothing about GPUs: it only names a mapping's frames. | NativeAOT's reflection reads resources only through those two blobs, per module (ExecutionEnvironmentImplementation.ManifestResources.cs): it enumerates the module list, looks the assembly's name up in each module's index and takes the offset into that module's data, on every lookup, keeping neither blob. Built into the image by MetadataGen, as ILC builds them, the data would copy every resource into the resident ramdisk (about 650 KiB for the framework's code page tables and DTDs alone, 160 KiB more for ASP.NET's strings), and an assembly loaded later (swapped in by `osnet-remote run`, compiled on the device) would have none or stale ones. The first version served them through the one run-time module every app's types share: one index over every loaded assembly, rebuilt after each load and unload, its data blob the whole 1 GiB near-kernel region, and ramdisk files' resource pages aliased there to come within 32-bit reach. The user judged those workarounds for the single module (Tech-Debt E42); a module per assembly is upstream's own shape and needs none of them: the index covers one assembly, its offsets are within that assembly's directory, and nothing is rebuilt, aliased or copied. Per assembly rather than per load context, because a context's images lie apart and one data blob per module would bring the common region back. Upstream builds its module list once, at startup; the engine compiles `ModuleList.EnumerateModules()` to bring the list up to the universe's resource modules first (`TypeServices.SyncModules`), swapping in a new ModuleMap as upstream's map is meant to be swapped and keeping the ModuleInfo objects already in it, so metadata readers keep their identity. A resource module carries an empty metadata blob, because the list enumerates only modules with metadata: with no scope, it adds no assembly or type, and every other per-module lookup (type and invoke maps, templates, interop stubs) finds none of its blobs. Lists are per universe, so an isolated universe sees only its own assemblies' resources, where the single index mixed them. Resource modules are listed newest first and an assembly hides an earlier-loaded one of the same full name until it is reclaimed, which keeps the later-loaded-wins precedence of the single index; each name is listed once. Which resources count is ILC's policy with resource keys on: no `ILLink.*.xml`, no `SR` strings. Reaching them still takes the assembly's reflection metadata, which stays built with the image (Tech-Debt S32, E42). Against the single index, the kernel's text grows by 4.0 KB and its data and bss shrink by 0.3 KB: swapping the module list outweighs the aliasing and rebuilding it replaces. At run time a resource module is a 64-byte run-time type manager, reused after an unload, plus its index (319 bytes for the fixture's and the code page tables' two assemblies) and the app world's ModuleInfo for it; nothing is mapped, where the single index spent 600 KiB of near-kernel address space on the fixture's ramdisk aliases and never gave it back. |
| D73 | **The display scale is the system's setting, 200 % unless set; pointer images come in device pixels.** `IDisplaySettings`: auto (Blazor Native's own rule over the EDID's size) or 100–400 % in steps of 25, from `display.scale=` at boot, the shell's `display scale` and the desktop's settings; the os.net UI platform applies it as `UiPlatform.DeviceScale` (not `BLAZOR_NATIVE_RATIO`, which is process-wide where apps share one process, and stays the tests' override). An app's cursor image names the ratio it was drawn for (`PointerCursor.Scale`), as Wayland's buffer scale and Windows' per-monitor cursors do; the system draws its own arrow, and resamples images drawn for another ratio. | Decided (user, 2026-12-03: the default and the pointer following the scale; the device-pixel contract the implementing agent's, for review) | The user wanted the UI larger on the device's 27-inch QHD monitor, whose density alone gives ratio 1; one setting for every app and the console's pointer (GPU-Device-Plan.md §10, "R12's follow-up"; Input-Plan.md §4). |
| D74 | **An image is a JSON definition: `common/images/NAME.json` gives its boot entries' kernel command lines as structured config, what it carries (an embedded data disk, the GPU's firmware, a reload image) and the machine it is meant for; `dotnet build -p:Image=NAME` builds it, `osnet-qemu --image=NAME` and `osnet-remote reload --image=NAME` build and boot or reload it, and the tiers name theirs** | Done (Build-Plan.md M17, user, 2026-12-03) | It is one OS for one architecture: the images differ in purpose (a test boot, the device's menu, the UI demo), not in platform, and their differences were MSBuild properties and command-line strings a newcomer could not find; a definition says them once, with its reasons, and a new variation is a file, not build code. |
| D75 | **The desktop is a tabbed desktop of app views on one site: a stock Blazor app whose apps are stock Blazor apps at `/apps/{name}/`, each shown in a tab's `iframe` through Blazor Native's nested documents and mirror, added to the engine's `BlazorNativeViews` by path and run in the desktop's os.net app, each in a collectible load context of its own. Blazor Native is used as published: os.net pins a package version, and the engine changes only for its own bugs or missing features, in its repository** | Decided (user, 2026-12-04; Desktop-Plan.md §3.1, §3.2) | Replaces the one-page desktop (System-UI-Plan U5.2–U5.5) and panels through exports (Panels-Plan U5.10–U5.12): the engine's nested documents already give a view its own sheets, viewport, input and focus, bound its layout and cost nothing when hidden, and its views unload with their load context. Apps as os.net apps of their own (`IAppManager`, a scope each) need a runtime-started guest and a transport over exports, and are deferred with isolation; what that gives up for now (one app in `IAppManager`'s list, per-app metrics counting views as the desktop, a fault outside a view's thread being the desktop's) is accepted. Keeping the engine as published keeps os.net's desktop a plain consumer of the hosting model, as any Blazor app is. |
| D76 | **The desktop runs in one of three modes, chosen by configuration that an image's definition defaults: local only (nothing listens for the desktop), local with a remote mirror (a browser shows and drives the one live session), and local with a remote web desktop (a browser runs the desktop's and the apps' WebAssembly builds as a session of its own, reading and driving the machine over HTTP). Security of the remote modes is out of scope for now and nothing may rule it out** | Decided (user, 2026-12-04; Desktop-Plan.md §2, §4.4–§4.6) | One mode a machine needs (a screen only, remote control of the screen's session, or remote use without the screen) follows from the hosting model: the desktop and its apps are portable .NET (D64), so their web builds run in a browser over HTTP clients of the system contracts, and the engine's web mirror streams a native document to browsers. Authentication and TLS come when the remote modes are meant for use beyond development. |
| D77 | **The mirror's HTTP server is Blazor Native's own, in the desktop's process, beside Kestrel: a second HTTP stack in the system, registered by the desktop's startup when its mode says so** | Decided (user, 2026-12-04; Desktop-Plan.md §3.5) | Remote-Diagnostics-Plan chose Kestrel as the system's HTTP stack. The engine's web mirror (its Web-Mirror-Plan WM1–WM5) serves on a small socket server of its own, and mapping it into an ASP.NET pipeline (WM6) is not built; its fan-out lives on the desktop's UI thread, so Kestrel would have to run in the desktop's process anyway. Revisited when WM6 exists, if one stack is wanted. |
| D78 | **The web desktop is people's remote front end; the admin service stays minimal, for tools. A web desktop service of its own (a system app on Kestrel, its own port) serves the web builds and an HTTP API over the host's contracts, and depends on neither the desktop nor the admin service. The admin service keeps the routes the development machine's tools call and loses its page once the web desktop covers it** | Decided (user, 2026-12-04; Desktop-Plan.md §3.5, DT9) | People act on the machine remotely through the web desktop's Shell, System Monitor with the log, and Settings, which are the desktop's own apps; growing the admin service into that front end would tie the tools' service, which must come back after every reload, to the desktop's needs. Remote-Diagnostics-Plan's page (A2) is removed in DT9, after the web desktop's tier shows the Shell, the state and the log. |
| D79 | **An app is charged for its own threads: the scheduler keeps each thread's run time and the owner the host gave it (an app's id, 0 for the system), and charges its time and its allocation context's bytes to that owner from when it got it; a thread an app's thread creates is the app's, a shared thread (the pool's, timers, the socket engine, the host's services) is the system's, and an isolated universe's are all its app's. Exited threads leave their share in a table the host clears when the app is gone. Live heap per app is not measured** | Done (Desktop-Plan.md DT5) | A system monitor needs per-app CPU time and allocation (`IAppMetrics`), and only threads have an owner the nucleus sees at a switch. The app's execution context, which tags work items, lives in the app world and changes at every work item, so charging the pool's work by it would cost a nucleus call per work item on every app's path. What is charged is therefore exact for an app's own threads, and leaves its `Task.Run` and its continuations that do not run inline with the system, as the contract says (Tech-Debt S144). One GC heap with shared objects (D34) has no per-app live size short of a heap walk per app. A switch adds a subtraction and two stores; a reading walks the thread list under its lock. |
| D80 | **The system's settings are one host store of named text values (`ISettingsStore`): a value set is persisted in `/disk/config/settings.conf` and read back once `/disk` is mounted; a value not set is the image's `config` under the same name (`display.scale=150` on the command line is `display.scale`'s default), else a built-in default; documented keys (`SettingKeys`) take only their values. The typed contracts stay over the same values: the store applies `display.scale` and `input.layout` to `IDisplaySettings` and `IInput`, and their setters write back. Readers follow by version and wait** | Done (Desktop-Plan.md DT6) | Settings were scattered: the scale the host's, the layout the input service's, the theme and their persistence the desktop's own file. One store lets the desktop, Settings and any app (and later the web mode's HTTP client) read and change them alike, with no callbacks into apps. Defaults by name keep "images are definitions" (D74) without a second syntax: the image says what a boot starts with, a person's choice on the disk wins until reset. Text values keep the store generic and the contract HTTP-shaped; the typed contracts keep their callers and their validation. |
| D81 | **A context app code makes (`AssemblyLoadContext`) is an engine context nested in its app's: it loads by path and through its `Load` override, shared names still bind shared (D32), and, unlike an app's context, it may load a private name its app or another such context holds; it unloads by itself or with its app. Reflection, which knows an assembly by name, picks among such copies by the flow's contextual reflection context (which loading by path enters), then the calling code's context. A `Type` and reflection's objects keep their types' context loaded, as in CoreCLR; shared libraries' caches of an unloading context's types are emptied (R41's rule, extended to Blazor's)** | Done (Desktop-Plan.md DT3) | Blazor Native's views give each guest its own copy of the engine beside the app (a collectible `GuestContext`), and two tabs of one app are two guests with the same app assembly: D32's one live context per private name forbade both. The alternative, the engine's assemblies in the shared context so that guests bind the desktop's copy, would share the engine's statics between the desktop and every guest (Blazor Native's own Tech-Debt S103 (3)), keep them loaded for good, and run guests on a path the engine supports only for apps added by assembly; it was rejected. The cost is reflection's ambiguity for names held twice (Tech-Debt E44), bounded because a guest's work runs on its own flow. The Type rule replaced a crash: a `Type` lived on CoreLib's frozen heap and held its MethodTable by pointer, so a Type cached by a shared library outlived its reclaimed context and faulted on next use. |

Rejected for now, kept for reference:
- an IL interpreter, our own IL compiler, Mono, LLVM- or WASM-based execution (§3.12);
- ReadyToRun images (built for CoreCLR's object model and helper ABI);
- install-time AOT per app (it brings back per-app runtimes);
- a fork of dotnet/runtime with a new target OS (heavy; reconsider only if the function-shape ABI stops scaling);
- running .NET on a Linux-compatible unikernel or a minimal Linux (fast, but then the kernel is not .NET).

## 5. Constraints carried forward

### 5.1 Nucleus coding rules
The rules for code compiled into the boot image live with the nucleus: [1-boot/README.md](../1-boot/README.md), "Kernel-world rules". They cover allocation-free paths, GC roots, faults with interrupts off, lock order, interrupt entry and handlers, the app ABI boundary, and citing the hardware manuals. They apply only to the nucleus. Host code is ordinary .NET.

### 5.2 Hardware access
- **MMIO** uses volatile accesses at the register's native width.
- **DMA memory** comes from the frame allocator.
- **Privileged instructions** go through the asm shim's small C# facade, which is also the seam for host unit tests.
- **Primary specifications.** Principle 2 applied to hardware: code follows the manual, not recalled practice or tutorials.
  - Privileged mechanisms cite the Intel SDM, AMD APM, ACPI or PCI section they implement (the 1-boot rules).
  - Drivers cite their device's specification: virtio 1.2 today; later NVMe and xHCI.

### 5.3 Version pinning
All vendored and compiled-in upstream pieces come from one dotnet/runtime release (11.0.x): RyuJIT, the type system and compiler sources, the NativeAOT CoreLib, and the runtime pack. The JIT-EE GUID, the MethodTable layout and CoreLib internals must match exactly. Upgrading .NET is an explicit task gated by the full test matrix.

Like any compatibility layer, the surface os.net binds to moves with every release. The policy:

- **Patch releases** (11.0.x) are taken when one fixes something os.net meets. They keep the JIT-EE GUID and the layouts, so the test matrix decides.
- **Major releases:** by default, the next LTS (12, November 2027). An STS release only for a feature a phase needs.
- **Every major upgrade starts with a spike** that diffs what os.net binds to:
  - the JIT-EE interface (`CorInfo*`, the GUID);
  - the GC's interfaces (`IGCToCLR`, `GCToOSInterface`);
  - the MethodTable layout and the CoreLib internals the runtime contract reaches;
  - ILC's type-system sources;
  - the `SystemNative_*` and other exports the BCL ABI serves.

  It records each diff's size. The upgrade becomes a phase of its own when the diffs call for one.
- **One version variable first** (Tech-Debt B6), so an upgrade starts from one edit.

### 5.4 Licensing
- os.net is MIT, like dotnet/runtime.
- Vendored or compiled-in code:
  - Limine (BSD-2);
  - the Terminus font (OFL-1.1);
  - musl libm (MIT);
  - dotnet/runtime pieces (MIT).
- No GPL code is copied or linked. Linux sources may be read for device behaviour only.
- **Dependencies and ported code must be under an open-source licence with no further conditions.** Packages that need a licence key, a registration, a revenue tier or a commercial licence alongside a conditional open-source one are not used, even where their terms would allow os.net. One example is the Six Labors Split License (SixLabors.Fonts, ImageSharp). Permissive licences (MIT, BSD, Apache-2.0, zlib, Unicode, OFL for fonts) may be ported or vendored, with notices. Copyleft code (MPL, LGPL) is read, never copied.
- `LICENSE` and `THIRD_PARTY_NOTICES` are missing and owed ([Tech-Debt.md](Tech-Debt.md)).

### 5.5 Safe code by default
Prefer safe .NET everywhere: nucleus, host, framework and apps. Use `unsafe` (pointers, `Unsafe.*`, `delegate* unmanaged`, fixed buffers) only where:

- safe code cannot express it: MMIO, DMA and page tables, C ABI entry points, runtime and GC interfaces; or
- it gives a measured, reasonable performance gain on a path that matters.

Where `unsafe` stays, keep it small and behind a safe API (`Span<T>`, `Memory<T>`, bounds-checked wrappers), and say in one line why safe code is not enough unless it is obvious, as for MMIO. All new code follows this. Existing `unsafe` code gets a separate refactoring pass later.

### 5.6 Porting a driver
1. Confirm a QEMU device model exists.
2. Pass the license gate: specs and permissive sources (Redox, rcore `virtio-drivers`, Haiku, BSDs, SerenityOS); Linux for behaviour only.
3. Write a short device note: registers, initialisation, queues, interrupts, errata.
4. Implement in C# against the ports and capabilities of §3.4.
5. Bring up with QEMU trace events: polling first, then interrupts.
6. Test with fault injection and stress.

C libraries are linked only where rewriting returns little, uACPI for AML being the likely one, behind a narrow C# interface.

## 6. Phases

Each phase ends with `dotnet build -t:Check` green on BIOS and UEFI. A phase also closes the [Tech-Debt.md](Tech-Debt.md) items tagged with it. Code that a phase rewrites is fixed in the rewrite rather than patched first.

### P0 — Stabilise
- **Scope:**
  - fix the correctness defects tagged P0: SMP races in the scheduler, frame tables, thread ids and kernel lock; a fault under the kernel lock; FAT stale nodes; DHCP bounds; class constructor failure; duplicate compiles; compile exceptions escaping;
  - make the build reproducible from a clean NuGet cache;
  - fix stale comments in code.
- **Exit criteria:**
  - the P0 items are closed;
  - a repeated `dotnet build -t:Check` loop (at least 5 runs) has no flakes;
  - a clean-clone build works.

### P1 — Generic Host in the app world (done)
- **Result:** `4-apps/web/Web` serves `/`, `/json` and `/quit` in the system test; `4-apps/web/GenericHost` starts a hosted service and stops cleanly. Startup under TCG, cold: Kestrel listens after 9–13 s, the Generic Host app is started after 7.5 s (README.md). The engine fold-ins are done; E5 keeps its remainder for P4.
- **Scope:**
  - ASP.NET Core starts, beginning with `SystemNative_GetProcessPath` and continuing through the missing exports;
  - DI, Hosting, Logging, Options and Configuration work in the app world;
  - restore the `run web` system-test step: the host fetches `/`, `/json` and `/quit` through the port forward.
- **Fold-in** (the engine hot paths DI exercises): generic virtual method dispatch cache; static-base and thread-static fast paths; incremental reflection maps; stack-trace name truncation.
- **Exit criteria:** `4-apps/web/Web` serves requests. A minimal Generic Host app with a hosted service starts and stops cleanly. Startup time is recorded.

### P2 — System host as init (done)
- **Result:** boot reaches the host's shell; the system test crashes the shell until the host gives up, drives the recovery shell, starts the host again with `init` and powers off through the host. Boot to the shell under TCG, cold: 11.9–12.9 s from QEMU start under BIOS, of which 8.8–9.7 s after kernel entry is the host JIT-compiling the Generic Host, and 14.4 s under UEFI (9.4 s after entry), against 3.0 s and 5.1 s (0.4 s after entry) to the kernel shell before (README.md). KVM was not available on the measuring machine, so the KVM figure is still owed; it belongs to P8's baseline in any case.
- **Calls made:**
  - R12 (the terminal as a host service) moves to P3: it was not in this scope, and the host's framebuffer renderer needs the capability API P3 brings.
  - C28 is contained per thread, not per app (D17); the app-level remainder stays with P6.
  - The host replaces the console lifetime with one tied to the machine, and binds options through the configuration binder's source generator: together about 2 s less boot JIT under TCG.
- **Scope:**
  - the nucleus starts `OsNet.Host` from the ramdisk at boot;
  - the shell becomes a hosted service, and the app manager replaces `AppLauncher`;
  - `ILogger` writes to the nucleus log, and `IConfiguration` reads the kernel command line;
  - the kernel shell remains as the recovery shell, reachable on serial when the host fails;
  - the ramdisk carries the host closure (§3.2);
  - the ports (contracts) assembly is created.
- **Exit criteria:**
  - boot reaches the shell through the host;
  - killing the host's shell restarts it or falls back to recovery;
  - boot time under KVM and TCG is recorded against the P0 baseline.

### P3 — Capabilities, interrupt lines, storage in the host (done)
- **Result:** the host enumerates PCI through the nucleus's capabilities, starts virtio-blk on the disk it finds, mounts FAT at `/disk` and serves the file and console part of the BCL ABI; no storage code is left in the nucleus. `dotnet build -t:Kernel` (with `fsck.fat` on its disk), the FAT host tests and the system test pass. Sequential reads through `FileStream` of a 4 MiB file under TCG (`run diskbench`), before → after, BIOS: 4 KiB reads 2.8–3.1 → 54–64 MiB/s, 64 KiB reads 12.3–13.2 → 272–308 MiB/s, 1 MiB reads 15.5–16.3 → 341–376 MiB/s (UEFI: 2.9/12.2/15.4 → 49/263/287 MiB/s). The gain is the cluster cursor and requests of adjacent clusters (one 512-byte request per cluster before, with a 4 MiB file on 512-byte clusters) and up to 16 requests of 64 KiB in flight. Boot to the host's shell under TCG: 13.5–15.0 s from QEMU start under BIOS (12.1–13.7 s before) and 16.6 s under UEFI (14.2 s): the host now JIT-compiles the PCI enumerator, virtio-blk, FAT and the terminal before its shell. `ee.csc_compiles_and_runs` takes 76 s against 84 s before.
- **Calls made:**
  - The BCL ABI binds to host methods as plain managed calls (D18); privilege follows the calling assembly's origin (D19, closing E19).
  - Sockets stay in the nucleus until P5, but are created, read, written and closed through the host's one descriptor table, under its numbers (`OsNetNet_*`); poll and the event ports still see sockets only (Tech-Debt S25).
  - The nucleus does not read the disk: the host's app manager provides a disk app and its static references to the engine (D23). Assemblies loaded by name alone, and disk apps from the recovery shell, wait for P6 (Tech-Debt S26).
  - The terminal fold-in (R12) is line mode on the framebuffer with dirty-row redraws; a key mode and colours are left open (Tech-Debt S27). The nucleus keeps its framebuffer console for boot, panics and recovery (D22).
  - Descriptor tables stay global; ownership per app scope is P6's (S1). The dispatch path still takes the kernel lock (R13, P4).
  - `dotnet build -t:Kernel` runs the host in the background without its shell for the tests that need the disk, collects the host's self-tests, then stops it on request and starts one with its shell for the scripted shell test.
- **Fold-in:** the terminal becomes a host service over a framebuffer capability and nucleus input, and the nucleus log goes serial-only once it is up (§3.6, Tech-Debt R12).
- **Scope:**
  - the nucleus capability API (MMIO, DMA, interrupt line, port I/O, PCI config) and the host PCI enumerator with driver matching;
  - interrupt-line capability with blocking and awaitable waits; the driver completion-thread shape (§3.5);
  - virtio-blk moves to the host with an async block port and several requests in flight;
  - FAT and VFS move to the host, with one node per entry, cluster-position caching and `Lookup`;
  - the file part of `SystemNative_*` becomes adapters, with one descriptor table of descriptor objects.
- **Exit criteria:**
  - file tests and `fsck.fat` pass;
  - no storage code remains in the nucleus;
  - sequential read throughput is recorded and is no worse than today.

### P4 — Scheduling and locks (done)
- **Result:** `-smp 1/2/4/8` runs are green (`dotnet build -t:KernelSmp`). Measured under TCG, BIOS, before → after (`dotnet build -t:Kernel -p:Tests=bench -p:Smp=n`, three runs each, ranges):
  - **Pool work behind blocked workers** (every worker blocked in `lock`, `Monitor.Wait`, `Sleep` or a socket read, then one item queued): 450–960 ms → 0 ms on 2, 4 and 8 CPUs (lock, monitor, sleep; a socket read 0–30 ms), and 0–132 ms on 1 CPU. `ee.pool_compensates_blocking` holds it under 250 ms.
  - **A blocked thread** (physical memory, 200 threads parked): kernel thread 265 → 8.1–8.7 KiB; app thread in `ManualResetEventSlim.Wait` 259–265 → 3.9–6.7 KiB (1.3 KiB of it GC heap, when the heap grew).
  - **`2-runtime/common/tests/apps/Primes`** (6,000,000, `Parallel.For` over 64 chunks), speed-up over sequential: 1 CPU 0.9–1.0 → 0.9–1.1x, 2 CPUs 1.5–1.9 → 1.8–1.9x, 4 CPUs 2.3–2.9 → 2.8–3.3x (2.1x on the first, JIT-compiling run), 8 CPUs 3.3–5.3 → 4.7–4.9x. The same count on one plain thread per CPU (`schedbench primes`): 4 CPUs 3.4–3.7 → 3.4–3.9x, 8 CPUs 6.3–6.4x. `Parallel.For` leaves the CPUs 78–92% busy: its ranges grow as it runs, so the last ones, the dearest here, run on fewer threads.
  - **Parallel allocation** (`schedbench alloc`, 48 MiB of 32-byte objects, 64 chunks): 4 CPUs sequential 790–950 → 300–370 ms and parallel 930–1020 → 155–280 ms, so 0.8–0.9 → 1.3–1.9x; 2.7–3.0x outside collections, which take 125–200 ms of either run and are serial (mark-sweep, stop-the-world). 8 CPUs 0.6–0.7 → 2.2–2.7x, 2 CPUs 1.0–1.3 → 1.4–1.6x.
  - **Memory primitives:** memset 1.1 → 13–15 GB/s, memmove 33 MB/s → 1.2–1.5 GB/s.
  - **Engine:** `ee.csc_compiles_and_runs` 70–77 → 31–38 s, `ee.run_bcl` 22 → 9–10.5 s, boot to the host's shell 11.6 s (BIOS) and 13.8 s (UEFI) → 7.7 s and 7.9 s, on 4 CPUs: compilations run in parallel, and heap zeroing and copies are faster.
- **Calls made:**
  - Blocking compensation is counted in the kernel and reported by a compensation thread (D24), not through `WaitSubsystem` redirects: socket and device waits never pass through managed code. Waits inside the JIT are not counted. The pool adds up to eight workers per CPU for blocked ones without its delay (`ThreadsToAddWithoutDelay_ProcCountFactor=8`), since blocked threads now cost under 10 KiB.
  - S4 releases the worker whose CPU idles; it does not hold releases back while every CPU runs a worker, which the pool semaphore's counts do not allow.
  - Two lock kinds, not three (D25): with every spinlock disabling interrupts, the preemption-off kind and deferred preemption are not needed. The kernel lock keeps the native heap, kernel page tables, the GC's slow path and the collector (Tech-Debt R27); nothing measures hold times yet (R24, retagged Any).
  - The timer is one-shot in count mode, not TSC-deadline. Exceptions keep interrupt gates: #PF runs on an IST stack and must not be interrupted (R25, retagged Any).
  - Stacks: 8 MiB slots committed from one page by an IST page-fault handler (D26); the frame allocator left the kernel lock so the handler never waits for it.
  - Allocation contexts are per CPU with an interrupts-off fast path and minimal (R8): upstream's GC brings its own in P7, and with it parallel collection, which the allocation benchmark is now bound by.
  - The JIT's per-compilation state is thread-static (D27). E5 (inlinee failures through RyuJIT's own trap) needs C++ exceptions through RyuJIT's frames and moves to Later; E13 (optimisation callbacks) was not reached and moves to Any. S26 can now ask the host mid-compilation but stays with P6's load contexts.
  - New: blocked-thread, Parallel.For utilisation, allocation (with GC pauses), memory and blocked-work benchmarks (`bench.*`); `dotnet build -t:KernelSmp`; `SMP=n` for every QEMU target (now `-p:Smp=n`).
- **Scope:**
  - the scheduling stages S2–S6 of [Scheduling-Plan.md](../1-boot/threading/Scheduling-Plan.md): thread roles and wait kinds, kernel-aware blocking compensation, kernel-owned pool parking, the scheduler core (per-CPU queues, stealing, targeted wake IPIs, wake bias, one-shot timer), and cheap demand-committed stacks. S1 is P0;
  - per-CPU allocation contexts;
  - a per-compilation JIT context instead of the global compile lock;
  - TLB shootdown;
  - vectorised memory primitives;
  - lock splits where measurement shows contention.
- **Exit criteria:**
  - `-smp 1/2/4/8` runs are green;
  - `2-runtime/common/tests/apps/Primes` and a parallel allocation test scale better than today's 2x on 4 CPUs;
  - pool work items blocked in `lock`, `Monitor`, `Sleep` or synchronous I/O no longer delay other queued work by hundreds of milliseconds;
  - a blocked thread costs about 10 KiB.

### P5 — Network in the host (done)
- **Result:** the host's PCI enumerator gives virtio-net to a host driver (`net0`) whose receive thread blocks on its MSI-X line and hands frames straight from DMA memory to the network stack, a host service (`OsNet.Network`, over the `INetworkInterface` port) with Ethernet, ARP, IPv4, ICMP, UDP, TCP, DHCP and DNS. Sockets are descriptor objects in the host's one table, and blocking calls, poll and the event ports sleep on their socket's endpoint, with no polling. The nucleus has no network code left (2.9k lines left it) and one virtio transport, the host's. `dotnet build -t:Check`, the network self-tests, the TCP loss tests and `run web` pass. Under TCG, BIOS, 4 CPUs, `dotnet build -t:NetBench`, three runs each, before → after:
  - **TCP through the host's echo server** (4 MiB both ways at once): 4.8–5.7 → 18.1–18.5 MiB/s; **100 KB round trip** (`3-system/io/network/tests/apps/Net`'s exchange, warm): 8.3–9.2 → 2.0–2.3 ms. `3-system/io/network/tests/apps/Net`'s own single exchange (`ee.run_net`, cold) is 16 → 62–64 ms: the first transfer JIT-compiles the host's TCP path, the boot-JIT cost every host service has (§3.10, P8).
  - **TCP over loopback** (16 MiB, one way): 3.1–3.5 → 326–341 MiB/s.
  - **HTTP against `4-apps/web/Web`** through the port forward: eight connections 7,130–7,350 → 9,110–9,490 requests/s; one at a time, median 0.64–0.72 → 0.50–0.70 ms (p90 0.76–0.86 → 0.58–0.80 ms); first request 4.3–4.9 → 3.5–3.7 s.
  - **Small round trips** (32 bytes): TCP 46–54 → 56–61 µs, UDP 50–71 → 74–82 µs; slower (Tech-Debt S29).
  - **Boot to the host's shell:** 7.3–7.6 → 7.4–7.5 s; DHCP and the stack's first compilations run in the background.
- **Calls made:**
  - One lock for the stack, endpoints woken outside it before the operation's acknowledgments go out, sends that never block (D28); one static stack and resolver behind the socket ABI, which the host attaches its interface to (D29). The recovery shell lost `net`, `ping` and `host`; the host's shell has them.
  - Event ports take sockets only, poll takes every descriptor (D30, closing S25).
  - TCP keeps go-back-N and adds fast retransmit, window probes, FIN-WAIT-2 and TIME-WAIT timers and RFC 6528 sequence numbers; congestion control, SACK, window scaling and an out-of-order queue are left out (Tech-Debt S30). No delayed ACKs: with slirp's side not measured, they risk Nagle stalls; small round trips pay for it (S29).
  - Loopback runs inside the stack, with 16 KiB segments and no checksums.
  - T10's TCP loss runs in the host tests, between two stacks over a cable that loses, reorders and corrupts frames on a simulated clock, instead of over a lossy echo server: deterministic, and seconds instead of minutes of retransmission timeouts. PS/2 input is tested by typing a command through QEMU's monitor (`sendkey`).
  - The echo server sets `TCP_NODELAY`: Linux's Nagle against its delayed ACK, between slirp and the server, added 40 ms to the 100 KB exchange after the change, and the baseline was measured again with it.
  - One `Errno` for the host, in the ports assembly (S3); the nucleus keeps the codes it reports. The move found two missing exports, `SystemNative_Calloc` and `CryptoNative_GetRandomBytes` (RDRAND), now in the nucleus.
  - T11 did not recur in about 25 boots; the DHCP thread it coincided with no longer runs in the kernel world. Retagged Any.
- **Scope:**
  - virtio-net moves to the host with a TX ring and NAPI-style receive;
  - the IPv4, TCP, UDP, DHCP and DNS stack becomes a service with per-socket waiters (awaitable for async callers);
  - the socket part of `SystemNative_*` becomes adapters.
- **Fold-in:** ring buffers instead of `List<byte>`, checksum verification, persist and FIN-WAIT-2 timers, connection lookup by dictionary, non-blocking ARP.
- **Exit criteria:**
  - network tests and `run web` pass;
  - throughput and latency (`3-system/io/network/tests/apps/Net` 100 KB round trip, HTTP requests per second) are recorded and are no worse than today.

### P6 — Apps as scoped components (done)
- **Result:** apps run in load contexts of their own under the host's app manager, are stopped by cancellation, release what they opened, are unloaded once nothing references them, and share services by reference through revocable proxies. `dotnet build -t:Check` passes with the new host self-tests (`host.app_releases_descriptors`, `host.apps_share_services`, `host.app_crash_contained`) and `ee.unload_reclaims`. Under TCG, 4 CPUs:
  - **Leaks released:** `2-runtime/contexts/tests/apps/Leaky` holds 6 descriptors (two files, a listener, both ends of a loopback connection, a UDP socket), ignores the stop request and blocks on its connection; stopping it closes all 6, which wakes it, its port can be bound again, and its context is unloaded.
  - **Sharing:** `4-apps/ipc/GreetClient` imports `4-apps/ipc/GreetServer`'s greeter and exchanges strings, a record, a shared list and a wrapped callback by reference; a private object passed unwrapped is refused. When the server stops, the watching client's next call throws `ServiceRevokedException` after 50–60 good calls, the client exits 0, and both contexts are unloaded.
  - **Reclamation** (`2-runtime/contexts/tests/apps/Churn`, loaded and stopped 20 times after 5 warm-up runs): each context gives back 52 KiB of code, 64 KiB of types and statics, 24 KiB of native memory and its objects (a 1 MiB static array among them), within 0.5–1.2 s of the app's end. Per cycle afterwards: code heap +0.1–1.8 KiB and native heap +2.8–5.9 KiB (shared code tiering up as the cycles call it), type heap 0, GC heap live +87–100 KiB (the type system's records of the app's 62 types and 419 methods, Tech-Debt E23).
  - **Crashes:** `fault thread` and `fault pool` end their app with 255 after the failed thread unwound; the host, the shell and the pool carry on.
  - **Costs:** boot to the host's shell 8.4–8.6 s from QEMU start (7.4–7.5 s before: the host now also compiles its app manager, resolver and `DependencyModel` at boot); `ee.run_bcl` 8.8–10.6 s and `ee.csc_compiles_and_runs` 26–28 s, as before; network and HTTP unchanged within noise (`dotnet build -t:NetBench`: TCP via the host 17.4 MiB/s, 100 KB round trip 2.1 ms, 9,770 requests/s over eight connections).
- **Calls made:**
  - One descriptor table with an owner per descriptor, not a table per app (D31). Event ports forget a closed socket's registrations.
  - Load contexts and the shared-wins rule (D32); a private assembly name is loaded by one live context at a time, because reflection maps metadata to types by name (Tech-Debt S31). Assemblies loaded by name alone are asked of the host's resolver thread (S26). Disk apps from the recovery shell stay out of reach by design: the disk is the host's (D22, D23), and the recovery shell must not depend on it.
  - Unloading is the collector's decision, with never-reused MethodTable addresses instead of cache flushing (D33). Reclaimed: code, MethodTables, statics, objects, unwind data, call cells, JIT-EE handles and the engine's tables; not reclaimed: ILC's type-system caches (E23, P8). The context switch now clears caller-saved registers, which idle CPUs otherwise kept as stale roots. Stop stays cooperative: a thread that ignores its token and holds no descriptor keeps its app loaded (C30, P7), and stale stack words can delay an unload by a collection or two (C31, P7).
  - Sharing rules and proxies by a source generator (D34); fault containment through `ExceptionHandling.SetUnhandledExceptionHandler` (D35, closing C28); the app model without a per-app scheduler (D36). Host services handed to apps are facades, never revoked (the host outlives apps), so `NetworkStack` and `DnsResolver` needed no contracts: apps reach the network through the BCL.
  - Fixed on the way: `ExecutionEngine.Context` setup is synchronised and the escape report is per thread (E12); a tier-up compilation finishing after its app was unloaded no longer writes into the freed precode. Closed S1, S22, S23, S26, C28, E12; E17's per-context part is done (its relocations remain, P8); new C30, C31, E23, S31, S32.
- **Scope:**
  - the app model (§3.7) and descriptor ownership per scope;
  - stop through cancellation, then scope disposal;
  - engine support for unloading a load context (handles, cells and relocations per context; freeing compiled code);
  - app dependency resolution and runtime config from `deps.json`/`runtimeconfig.json` via `Microsoft.Extensions.DependencyModel`;
  - settle the object-sharing rules of §3.11 and build the chosen mechanisms, at least the shared-type rule and revocable service references;
  - shell commands to list and stop running apps.
- **Exit criteria:**
  - an app that leaks sockets and files releases them on stop;
  - two apps exchange services and objects by reference, and when the exporting app stops, the other app's calls fail cleanly while it keeps running;
  - a stopped app's code and statics are reclaimed;
  - a crashing app never affects the host.

### P7 — Memory and GC (done, conservative)
- **Result:** upstream's standalone GC runs the kernel and app worlds over a whole-RAM heap (284 MiB of 511 under BIOS, 244 of 462 under UEFI; mapped in 29 ms, started in 4 ms), with card-marking barriers and conservative stacks; the mark-sweep collector is deleted. `dotnet build -t:Check` passes, and `dotnet build -t:GcStress` (a collection every 2000 allocations with the GC's heap verification, 55 tests including the apps and unloading) passes on 4 CPUs. Unloading reclaims as in P6 (`ee.unload_reclaims`: 52 KiB code and 64 KiB types per cycle). Under TCG, BIOS, three runs each, mark-sweep → upstream GC (statistics from `gc`/`GcStatistics`: fragmentation is free space between objects over the heap's size after a collection):
  - **Roslyn** (`ee.csc_compiles_and_runs` alone, 4 CPUs): pauses total 3.0–3.5 → 2.8–3.0 s, max 418–447 → 310–337 ms, median 137–151 → 126–146 ms over 15 → 17 collections (11 of them full); fragmentation 42–45% → 34–40%; heap 133–155 → 130–133 MiB; run time 42–47 → 43–45 s.
  - **HTTP** (`dotnet build -t:NetBench`, 4-apps/web/Web's run): fragmentation 64% → 42–45%, heap 85 → 54–56 MiB, 9,430–9,790 → 9,040–9,800 requests/s; pauses not improved: total 0.64–0.67 → 1.06–1.08 s, max 129–135 → 226–236 ms, median 97–111 → 164–178 ms over 7 → 7–8 collections. Each collection pays a fixed cost here (every CPU stopped, every stack scanned conservatively), and three are full collections the host induces when the app stops (Tech-Debt R32).
  - **Parallel allocation** (`bench.alloc`, speed-up of `Parallel.For` over sequential): 1 CPU 1.0–1.3 → 0.9–1.3x, 2 CPUs 1.0–1.7 → 1.2–2.1x, 4 CPUs 1.5–2.1 → 1.6–2.8x, 8 CPUs 1.5–2.9 → 1.6–4.2x; collections still serial (R30). Median pause 26–32 → 3–51 ms (1 to 8 CPUs).
  - **Boot** to the host's shell 7.8–7.9 → 8.0–8.7 s; TCP through the echo server 13.6–17.0 → 15.8–17.6 MiB/s, 100 KB round trip 1.9–2.3 → 2.3–2.6 ms.
- **Calls made:**
  - The GC is built as upstream's standalone GC with thin C++ glue over the kernel's C# (D37); the heap is premapped in the lower half and handed over as large pages; cooperative mode is "interrupts off"; allocation contexts are per thread; suspension parks CPUs without the kernel lock, and entering the GC under the kernel lock or a spinlock panics.
  - Unloading uses upstream's collectible types: a pinned keeper per context, statics through dependent handles, the Collectible flag on an unloading context's MethodTables and on every delegate type (D33's conditions, reproduced).
  - Precise roots, transition frames and safe points move to Later (D38, Tech-Debt R29); the JIT's GC info is now kept with each method's frames (E7). C30 and C31 move with them. Server GC waits for thread-level suspension (R30).
  - The gen0 budget is a sixteenth of the heap (8–32 MiB): the GC's cache-based default (about 3 MiB) made 133 collections of the allocation benchmark and halved its speed on 8 CPUs; 8 MiB was no better.
  - Data RyuJIT keeps (IL, handles, names) is copied to native memory, since objects move. E23 stays with P8: nothing in the GC work made it easier.
- **Scope:**
  - the whole-RAM heap with fixed reserves;
  - upstream's standalone GC behind `GCToOSInterface`/`IGCToCLR`, with NativeAOT's card-marking write barriers, in conservative mode first (§3.9);
  - precise roots through JIT-compiled frames: keep GC info, decode it with upstream's decoder, transition frames, safe points or hijack;
  - delete our mark-sweep collector.
- **Exit criteria:**
  - GC stress (collect every N allocations) passes;
  - pause times and heap fragmentation under the Roslyn and HTTP workloads are recorded and improved.

### P8 — Boot and startup speed (done)
- **Result:** JIT-compiled code is cached and linked instead of compiled (D39–D42). The boot set (about 2,000 shared methods, optimised) ships in the ramdisk as `/system/osnet.jitcache` (0.9 MiB), made by one training boot of the finished image at build time; the host keeps the shared context's further code and each app's on the data disk. `dotnet build -t:Check` passes with `ee.cache_*` (the boot unit links, 3-system/io/storage/tests/apps/Bcl runs from its exported image exactly as compiled, damaged, foreign and truncated images are refused, a changed module's methods are compiled) and `ee.tier0_code_reclaimed`. Under TCG, 4 CPUs, three runs each; cold is the same image with `jitcache=off`, warm adds the disk cache a run of the same workload left (P7's numbers, before P8, in brackets):
  - **Boot to the host's shell, from QEMU start:** BIOS cold 8.9–9.1 s [8.5–8.6], warm 5.3 s, boot image's cache only 5.1–5.2 s; UEFI cold 8.9–10.1 s [8.5–9.2], warm 6.0–6.4 s, boot image only 5.7–6.1 s. After kernel entry (`Shell ready`): BIOS 5.6–5.8 s [5.4–5.5] → 2.1–2.2 s, UEFI 4.7–6.0 s [4.3–4.7] → 1.6–1.8 s.
  - **First HTTP request to 4-apps/web/Web** (`dotnet build -t:NetBench`): BIOS cold 4.3–4.6 s [4.0–4.1] → warm 1.4–2.0 s, UEFI 4.4–4.7 s [3.9–4.2] → 1.2–1.5 s; with only the boot image's cache 4.2–5.0 s and 4.5–5.2 s, within noise of cold: the app's own code and the framework it uses are not in the boot set. Requests one at a time, median: 0.45–0.72 → 0.22–0.35 ms, the cached code being optimised.
  - **Roslyn** (`ee.csc_compiles_and_runs` alone): cold 38.0–38.7 s [37.9–38.4], warm 20.2–20.8 s; Roslyn's own code is cached per app (`csc.jitcache`, 5.6 MiB).
  - **`ee.run_net`** (alone, starting the host): cold 9.5–9.8 s [9.3–9.8], warm 3.1–3.2 s; its first `HttpClient` exchange 1.41–1.53 s [1.44–1.71] → 0.41–0.43 s.
  - **Image:** ISO 53.6 → 55.0 MB, `/system` 37.3 → 38.2 MB (the boot image's cache), kernel 11.5 → 11.9 MB.
  - **Cold costs:** recording every compilation, relocatable code and the class-initialisation checks no longer skipped cost about 0.3 s of boot and of the first HTTP request when nothing is cached. Exporting the shared context's 12,000 methods takes about 0.1 s, writing its 3 MiB image 15–80 ms. The KVM figures were measured in [Runtime-Perf-Plan.md](../2-runtime/common/Runtime-Perf-Plan.md) S0 (§8): boot to the host's shell 1.3–1.6 s (BIOS), first HTTP request 404 ms with the boot image's cache, 171 ms warm.
- **Calls made:**
  - Own flat image format rather than ILC's object writer (D39); every compilation relocatable and recorded, run-time state never consulted by the JIT (D40, closing E17); the boot set's cache made by a training boot and kept in the ramdisk, the rest on the disk by the host, app code per app and freed with it (D41); tier-0 code freed by the conservative stack scan, shared context only (D42, closing E14 with code-heap segments).
  - The training boot compiles without tiering, so the boot set is optimised from the start; `notiering` makes optimised code bind more P/Invokes than tier 0 (inlining), which prints harmless "no export" lines for globalization entry points never called.
  - The shared disk image holds the code the last boot used beyond the boot set (Tech-Debt E27): carrying unused methods forward needs re-encoding without resolving, left for later. Images are checksummed, not signed (E26, P9).
  - E23 (type-system caches per unloaded app) moves to P9: a type-system context per app is the machinery a separate type universe builds, and the engine and the cache's codec still assume one universe.
  - Fixed on the way: FAT writes batch their FAT updates per sector (closing S5: a 5.5 MiB file took about a minute under TCG); a deadlock between two apps loading private assemblies at once; an O(n²) sort of an unloading context's code ranges (tens of seconds for Roslyn); the tier-up worker's stale code addresses keeping app contexts; the thread dump naming JIT frames under a spinlock; a racy counter in `threads.event`.
  - New: Tech-Debt E24 (methods the cache cannot name), E25 (records' memory), E26, E27, S33 (a second run of an app in one boot fails four reflection checks, cache or not), T12, T13 (one unexplained `run generichost` hang in about twelve system-test runs).
- **Scope:**
  - a persistent JIT code cache on disk, keyed by assembly identity and engine version, with ILC's object writer as the candidate container (§3.13);
  - relocations recorded symbolically so code can be reloaded;
  - reclaiming tier-0 code;
  - optionally, the host's boot set precompiled at image build time.
- **Exit criteria:** a warm boot to the shell is measurably faster than a cold one under TCG and KVM (met under TCG and, measured in Runtime-Perf-Plan.md S0, under KVM).

### P9 — Optional hard isolation (done)
- **Result:** an app can run isolated in a type universe of its own (D45), reach the same contracts through copying proxies (D44), and be torn down whole; units of the code cache are keyed to their universe and only the host writes the cache (D43). The mode is opt-in and reserved for later use with untrusted code; trusted apps sharing objects stay the default and primary model. `dotnet build -t:Check` passes with `ee.isolated_hello`, `ee.isolated_threads_end`, `ee.isolated_reclaims`, `ee.isolated_bcl`, `host.isolated_uses_service`, `host.isolated_contained`, two isolated system-test steps and host tests of the codec and the private cache directory. Under TCG, 4 CPUs, three runs each:
  - **An isolated client uses a trusted server through the same contract:** `4-apps/ipc/GreetClient`, isolated, imports `4-apps/ipc/GreetServer`'s greeter; strings, a record, a list and its wrapped callback cross by copy (it hears an equal copy of the card, not the same object), an unwrapped private object is refused, and when the server stops its next call throws `ServiceRevokedException` and it exits 0.
  - **Its crash or leaks do not affect the host:** `4-apps/ipc/tests/apps/Hostile`, isolated, holds 4 descriptors, 32 MiB of arrays, 4 MiB of native memory, 8 GC handles, 4 blocked threads, 4 blocked pool items and a timer, has its private object refused, has all 5 writes and reads under `/disk/cache` refused, cannot bind `OsNetHost_PowerOff` or load the host's types, then crashes on a thread: it ends with 255, no descriptor is left, its port binds again, its universe is reclaimed (17 threads ended at their waits), the GC heap's live bytes after it are 21.2 → 29.1 MiB (its 32 MiB went), the cache's files are as they were, and a trusted app and the greeter work after it. The same app calling the BCL's abort ends with 255 and is reclaimed; the machine carries on.
  - **Reclamation** (`ee.isolated_reclaims`, `2-runtime/contexts/tests/apps/Churn` isolated 10 times): per cycle, GC heap live −89 KB (no growth: the universe's type-system context is collected, E23), native heap +0.3 KB, code heap +0.6 KB, type heap 0, physical memory +6.5 KB; about 2 s per run, teardown and reclamation.
  - **Memory per universe**, as each is unloaded: isolated `hello` 202–210 KiB of code, 128 KiB of types and statics, 87–218 KiB of native memory and 1.8 MiB of GC heap (mostly the kernel's type-system objects for its own CoreLib); isolated `greetclient` 597–686 KiB code, 256–320 KiB types, 331–739 KiB native; the same `greetclient` trusted 4 KiB code, 64 KiB types, 12–19 KiB native.
  - **Start time** (shell `run`, from the command to the exit): `hello` trusted 62–72 ms the first time and 4–7 ms after; isolated 581–879 ms compiling its framework cold and 334–432 ms linking its own cache unit.
  - **Per call** (`greetclient bench 10000`, `greeter.Count`): forwarding proxy 1.6–1.8 µs once tiered up; copying proxy 144–156 µs, about 85 times as much (two thread hops and two copies through the kernel per call).
  - **Trusted path, before → after P9:** boot to the host's shell, BIOS cold 8.6–8.8 s (one run 11.8) → 8.9 s, warm 5.1–5.3 → 5.0 s; UEFI cold 8.9–9.9 → 8.9–9.3 s, warm 5.8–6.5 → 5.7–6.1 s; forwarding proxy (third run in a boot, tiered up) 1.57–1.66 → 1.65–1.71 µs per call, first run 4.2–11.9 → 4.0–11.5 µs; writing the shared cache image 160–360 → 110–290 ms; `ee.csc_compiles_and_runs` 29.8 → 27.9 s, `ee.run_bcl` 12.4 → 10.1–10.2 s, `ee.run_net` 1.9 → 1.8 s, `ee.unload_reclaims` 22.0 → 21.0 s. No regression: the universe checks on trusted paths are compile-time lookups or a pointer test (thread pool domain, finalizer routing, helpers per universe).
- **Calls made:**
  - The whole separate type universe was built, not a reduced one: an isolated app has its own copies of CoreLib, the framework and their statics (D45). The engine's tables were already keyed by type-system entity; what assumed one universe (the CoreLib lookups, JIT helpers, string literals, class-constructor runner, runtime exports, thread-exit callback, reflection's by-name lookups, the finalizer loop, the pool's parking and compensation, the cache's codec) became per universe. Trusted apps keep sharing objects in the trusted universe.
  - Copying proxies and dispatchers are generated beside the revocable proxies; calls travel as bytes through a kernel transport to one broker per universe, with a hop to the callee's own threads (D44). The transport is synchronous; cancellation does not cross, and nothing is transferred instead of copied (Tech-Debt E28). The isolated app's scope offers service imports and exports only (S34).
  - Teardown ends threads only at waits the universe's own code makes, through doom-aware variants of the kernel's waits bound for isolated code; whatever the universe's code allocated through the kernel (GC handles, heap blocks, mappings, monitors, its socket engine's event port, the entry point's arguments) is owned by the universe and freed with it, which teardown needed before the universe could go at all. An isolated app's abort or `FailFast` ends it, not the machine, and its own allocation that finds the heap full throws its universe's preallocated `OutOfMemoryException` instead of halting the machine. A thread that never waits keeps its universe (C32); no quota bounds an isolated app while it runs (C33); `unsafe` code is not prevented: this is type isolation, not a memory boundary (§3.11).
  - E26's trust gap is closed by keeping the cache where only the host writes, not by signing (D43); its remaining part (writing the shared image before a power loss) is retagged Any. Units are keyed to their universe; an isolated app's code is cached per app, so its second run links instead of compiling (E29 measures the rest of its cost).
  - E23 is closed for isolated apps, where it was natural: the universe's type-system context goes with it, and the engine's per-method index lists reuse their slots. A trusted app's context still leaves ILC's records (retagged Later). S33 is not fixed for trusted apps (Any); an isolated rerun is unaffected (`ee.isolated_bcl`).
  - Fixed on the way: a host self-test raced a slow-starting watcher against the server's stop (it now waits for the watcher's calls); a host started again by the scripted shell test ran its self-tests a second time, alongside other tests (now once per boot).
- **Scope:**
  - for untrusted apps only, a separate type universe;
  - the same contracts through proxies that copy or transfer data instead of forwarding;
  - domain teardown;
  - the code cache per universe: its units name entities by module MVID and token, which are the same in every universe, so a unit must be keyed to its universe too, and the cache's codec must take the universe instead of the engine's one (`ExecutionEngine.Context`). Images an untrusted app could write must not be trusted (Tech-Debt E26).

  Trusted apps keep sharing objects.
- **Exit criteria:** an isolated app talks to shared services through the same contracts; its crash or leaks cannot affect the other apps or the host.

### Later
- **Real hardware** ([Hardware-Plan.md](Hardware-Plan.md); the first machine is a Ryzen 7 255 mini PC):
  - **First:** it boots from USB to the host, logging on the framebuffer console since it has no serial port (Tech-Debt T23). It then gets an address on Ethernet by DHCP and serves an admin page for runtime diagnostics.
    - It tests the nucleus's assumptions about firmware, ACPI, APIC and SMP for far less than the GPU's hardware track, so it is worth doing before GPU-Plan G0.
  - **Then:** the rest of that machine, stage by stage: storage (NVMe), USB and HID, ACPI's runtime (AML), graphics, audio, and the remaining devices.
- **TLS:** managed ciphers and keys.
- **Isolation beyond type universes:** ring 3 domains or per-universe page tables behind the same contracts; quotas per universe (Tech-Debt C33); refusing unverifiable IL in isolated apps, so `unsafe` code cannot forge references; an asynchronous copying transport with cancellation (E28).
- **Self-hosting:** ILC running on os.net and rebuilding its own boot image.
- **Diagnostics:** EventPipe and the diagnostics server, so `dotnet-trace`/`dotnet-counters` attach from the host (§3.13).
- **JIT:** on-stack replacement and dynamic PGO (§3.12).
- **GC:** precise roots and safe points, which also make stop non-cooperative (D38, Tech-Debt R29, C30, C31; sub-plan in [GC-Roots-Plan.md](../2-runtime/code/GC-Roots-Plan.md), recommended as a phase of its own); parallel (server) collection over thread-level suspension (R30).

## 7. Test strategy

**Test tiers.** Run the tier a change touches, not everything:

| Tier | Target | Contents |
|---|---|---|
| unit | `dotnet build -t:Unit` | stock .NET (`3-system/common/tests`); seconds, no QEMU |
| kernel | `dotnet build -t:Kernel` (`-p:Tests=` filters) | in-kernel suites, BIOS |
| e2e | `dotnet build -t:E2e` | system tests and the GPU 2D test against the real image |
| matrix | `dotnet build -t:Matrix` | UEFI variants, SMP variants, GC stress, the device-like machine (`KernelDevice`, Hardware-Plan.md §4) |
| reload | `dotnet build -t:ReloadTest` | the nucleus reloaded in place three times, suites after each, a bad image refused, an unconfirmed trial and a panic on trial reset (Remote-Diagnostics-Plan.md A4); about 20 minutes; run for changes to the boot contract, the nucleus's devices or interrupts, and drivers' start |
| device | `dotnet build -t:DeviceTest [-p:Device=HOST]` | the agent's loop, unattended (Hardware-Plan.md H6, Remote-Diagnostics-Plan.md A5): `osnet-remote test` reloads this build's image with the kernel suites and reads their verdict over the network, three times, each passed and confirmed, then a run that fails on purpose must be left on trial until the machine's own image is back; then the GPU part (GPU-Device-Plan.md R13b): a reboot, the `device-gpu` image, the GPU checks that need no person, a reboot, skipped without an AMD GPU (`-p:DevicePart=suites|gpu` runs one part). Against the device (`-p:Device=` or `$OSNET_DEVICE`), or the device-like machine it boots when none is given; opt-in, in no gate, about 5 minutes in QEMU (it needs 24 GiB for the device-like machine); run for changes to the reload, the client, the admin service or the suites' ending, and on the device after a change it must be seen on |
| gpu | `dotnet build -t:VenusTest` | Venus and the GPU harness: the Vulkan samples, reference images, performance baselines; opt-in, needs KVM and a host GPU, skips without |
| mirror | `dotnet build -t:MirrorTest [-p:MirrorViews=false]` | the desktop's web mirror (Desktop-Plan.md DT7): the `desktop-mirror` image under Venus, driven from headless Chromium on the development machine through a forwarded port, the guest's VNC frame and the viewer compared after each step; a malformed viewer, the remote widget's count, frames with the mirror on and no viewer, Calculator opened from the viewer and used in its view (DT3). Opt-in, needs what VenusTest needs and Chromium; about 3 minutes; run for changes to the desktop, its mirror mode or Blazor Native's packages |
| gates | `dotnet build -t:CheckFast` = unit + kernel; `dotnet build -t:Check` = unit + kernel + e2e + UEFI | |

Each tier builds and boots its own image by name (`common/images`: `test`, `system`, `device` and its copies, `reload`; Build-Plan.md M17).

`-p:Only="run text3d"` limits the e2e and Venus system tests to the shell steps starting with it (`VenusTest` then skips its kernel suites); `-p:Tests=` filters the kernel suites. The targets are `OsNet.proj`'s (`common/build/tests.targets`); MSBuild splits `-p:` values at commas, so several prefixes are written with `%2C`. VS Code runs a tier through the task "os.net: test". Two GPU targets are not tests: `dotnet build -t:GpuReference` renders the harness's reference images, `dotnet build -t:GpuBaseline` records its performance baseline (D53, D54).

What to run before a commit:

- **App only** (`apps/X`): unit, the image build, and X's own test.
- **Host, framework or a driver:** `check-fast` plus the e2e and gpu tests of that area.
- **Nucleus, GC, JIT, scheduler, build or image layout, or closing a phase or milestone:** `dotnet build -t:Check`, plus the matrix and gpu tiers the change can affect.

- **Host unit tests on stock .NET** (`3-system/common/tests`). The hexagonal split pays off here. Service logic tests against in-memory port fakes:
  - FAT over an in-memory block device;
  - TCP over a fake interface with loss and reordering;
  - DNS parsing;
  - command-line parsing;
  - digests compared differentially against the BCL.

  Today `FrameBitmap`, `CallFrameInfo`, `AddressMap`, the host's command-line parsing and its restart policy are covered, and FAT and the VFS over in-memory disks that mkfs.fat and mtools build, checked with fsck.fat (P3). Since P5: TCP between two stacks over a cable that loses, reorders and corrupts frames on a simulated clock; UDP, ARP and DNS parsing; the nucleus's digests and HMAC against the BCL's.
- **In-kernel suites** (each slice's `tests/image`, run by `2-runtime/common/image/KernelTests.cs`). These cover the nucleus and the engine against real (emulated) hardware semantics. Every test is isolated: an exception fails the test, not the run, and a filter that matches nothing fails the run. Tests that need host services start the system host in the background; the host's self-tests of its drivers report into the same run (P3). Since P9, `ee.isolated_*` run ramdisk apps in isolated universes without the host and check teardown and reclamation, and `host.isolated_*` run disk apps isolated against trusted services (`4-apps/ipc/tests/apps/Hostile` misbehaves on purpose).
- **System tests** (`common/tests/system`). Boot to the shell and drive it over serial and, through QEMU's monitor, the PS/2 keyboard (P5), plus host-side HTTP checks through the port forward. They focus on shell and service behaviour, not on re-running in-kernel tests. `dotnet build -t:NetBench` (`--bench`) measures boot time, `net bench` and 4-apps/web/Web's HTTP latency and throughput; `--isolation-bench` measures isolated against trusted start times and proxy calls, and `--commands` runs ad hoc shell commands. `--gpu` (`dotnet build -t:GpuTest`, GPU-Plan V1) boots with virtio-vga and checks the virtio-gpu driver: pixels through QEMU's `screendump`, a mode change asked for through its VNC server, and present timings. `--venus` (`dotnet build -t:VenusTest`, opt-in, GPU-Plan V2) boots with virtio-gpu-gl and Venus and checks the 3D plumbing and its submission timings, the Vulkan samples, and since V4 a swapchain's frames as QEMU's display shows them (read through its VNC server, since egl-headless reads a GL scanout back for it). Since V5 it is the GPU harness (`4-apps/graphics/tests/harness/gpu_harness.py`): every scene against a reference image rendered by the host's own driver, off screen, from the swapchain and from the scanout, and the run's measurements against a recorded baseline that only a quiet host is held to (D53, D54).
- **Conformance.** `3-system/io/storage/tests/apps/Bcl` (about 80 checks) grows with each phase. dotnet/runtime's own tests are IL apps and the official yardstick. Selected `src/tests` (JIT, GC, exceptions, threading) start running from P1, with the pass rate tracked; library tests follow once xUnit hosting works.
- **Stress modes:**
  - GC stress;
  - SMP variants (`-smp 1/2/4/8`);
  - allocation pressure;
  - long soak runs before closing P4 and P7.
- **Performance baselines.** `dotnet build -t:Kernel -p:Tests=bench.runtime` runs the runtime microbenchmarks (2-runtime/common/tests/apps/RuntimeBench, the same assembly on stock .NET for reference); `dotnet build -t:NetBench -p:Profile=1` profiles 4-apps/web/Web's steady state. Record boot time, first-app time, Roslyn compile time, the network round trip and HTTP requests per second at the end of each phase, so moving code into the host world is measured, not assumed. The GPU's are a file the Venus tier judges every run against (`4-apps/graphics/tests/harness/gpu-baseline.json`, D54).
- **SMP runs.** `dotnet build -t:Kernel -p:Smp=n` runs the suites on n CPUs and `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 (P4); `dotnet build -t:Kernel -p:Tests=bench -p:Smp=n` runs the scheduling benchmarks (`bench.*`, `2-runtime/threading/tests/apps/SchedBench`), which the plain suites skip.
- **Verified on target.** Code for a platform, device or firmware is done only once it has run there:
  - a driver on its device;
  - a UI platform on its desktop or phone;
  - nucleus machine code on real firmware.

  Until then, its Tech-Debt item says "never run" and what was checked instead. Today that is the nucleus's machine code beyond the kernel suites' run on the first real machine (T23, S84) and the Win32, X11 and Android UI platforms (W1, W20, W22).

  A track starts no new target while two of its own targets have never run. With three today, the next UI platform (macOS, W18) waits.
- **CI.** One configuration today. Add `-smp 1`, a firmware smoke subset for UEFI instead of the full suite twice, and KVM where the runner has it.

## 8. Open decisions

Handed to implementation; each is decided when its phase starts.

1. ~~BCL ABI binding~~: settled in P3 (D18).
2. ~~Interrupt-line API~~: settled in P3 (D20).
3. ~~Driver assembly boundaries~~: settled in P3 (D21).
4. **DI container:** `Microsoft.Extensions.DependencyInjection` (default) or a source-generated container, if P1 or P2 measurements call for it.
5. **Ramdisk format and builder:** today Limine modules with a generated list. Decide whether the host closure warrants an archive format.
6. ~~Terminal split~~: settled in P3 (D22).
7. ~~GC integration details~~: settled in P7 (D37, D38).
8. ~~Code cache format and invalidation~~: settled in P8 (D39, D41).
9. ~~Object sharing between apps~~: settled in P6 (§3.11, D34).
10. ~~Hard-isolation proxies~~: settled in P9 (D44).
11. ~~Whether the framebuffer console survives in the nucleus~~: it does, for boot, panics and recovery (D22).
12. **Purpose and audience.** §1 says how os.net is built, not whom it is for.
    - The layering (§3.14) made two products visible:
      - **the OS** (layers 1–3): a demonstration, with measurements, that .NET can be the native platform;
      - **the portable stack** (layer 4): the UI engine, its components and platforms, and the SDK, which run on stock .NET without os.net.
    - Decide which is primary and what each is for.
    - The tracks (UI-Plan, GPU-Plan's hardware track, Runtime-Perf-Plan; Blazor Native's Cross-Platform-Plan is its own project's) are then ranked against that answer before they start.
13. **Public names.** "os.net" is a working name. Before the first public release, or the SDK's first outside user, choose names for:
    - the OS;
    - ~~the portable stack, if it stands alone~~: it does, as **Blazor Native** (2026-11-29), a project of its own (`BlazorNative.*`); os.net is one of its runtimes and consumes its packages.

    Constraints and costs:
    - **Trademark.** Microsoft's trademark guidelines ask that its product names stay out of others' product and domain names; compatibility may be stated instead ("runs .NET"). `.NET` is not on Microsoft's trademark list (November 2026), but the list says it is non-exhaustive.
    - **Domain.** Another party has held the domain os.net since 1997.
    - **Cost.** A rename touches 30 of 76 projects and what apps reference. It therefore goes with the Tech-Debt L1/L6 split, which changes those references anyway.

# os.net — Tech debt

Defects, cleanups and simplifications found in the code review of 2026-11-26 (commit `797a8cd`). Each item says where the problem is, what is wrong, the intended fix, its size (S/M/L) and the **phase** of [OS-Plan.md](OS-Plan.md) §6 that closes it.

- **P0** items are fixed first, on their own.
- **Pn** items are fixed when phase *n* rewrites or moves that code. They are not patched beforehand unless they bite.
- **Any** items are independent and can be taken whenever convenient.

Remove an item when it is fixed: git history keeps the record. Line numbers are as of the review and will drift.

## 1. Correctness defects

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| C30 | `host/OsNet.Host/Apps/AppManager.cs` (`StopAsync`) | Stopping is cooperative (OS-Plan D36): the app's token is cancelled, then its descriptors close. A thread that ignores both (a compute loop, a sleep) keeps running, so its app's context stays loaded until it ends; the host logs it. | Stop threads at safe points: a pending-abort flag tested by GC polls or a return-address hijack, which P7 brings for precise roots. | M | P7 |
| C31 | `src/Kernel/Execution/ContextCollector.cs`, `Runtime/GarbageCollector.cs` | Stacks are scanned conservatively: a stale word in a live frame (a pool worker parked after running an app's work item) keeps an app's context until it is overwritten, or the worker retires (20 s). P6 clears caller-saved registers at every context switch, which removed the long-lived case (idle CPUs' interrupt frames). | Precise roots (P7): only live slots count. | S | P7 |

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E5 | `src/Kernel/Runtime/Jit/NativeSupport.cs:54`, `JitHost.cs` | The C# throw from a JIT fatal error bypasses RyuJIT's own traps: an inlinee failure fails the caller's whole compilation (the engine then retries once with MinOpts), and the compilation's JIT arena leaks. RyuJIT's trap (`runWithErrorTrap`) is a C++ `try`/`catch`, so honouring it needs C++ exceptions unwinding through RyuJIT's frames, which the kernel does not have (P4 left it). | Port a C++ unwinder and personality (libunwind, libcxxabi) for the JIT, or track the compilation's arena slabs and free them on failure. | M | Later |
| E7 | `src/Kernel/Execution/JitHost.Code.cs:118` | GC info is allocated per method and the pointer dropped. It leaks, and it is the data precise GC needs. | Record it with the method (`JitFrames`); free it on failure. | S | P7 |
| E10 | `src/Kernel/Execution/JitHost.Objects.cs:508`, `AppObjects.cs:13`, `ExecutionEngine.cs:186,215`, `StackTraceNames.cs:28` | `NewString` is duplicated, and the copy-to-buffer loop appears three times. | One `NewString`, one copy helper. | S | Any |
| E13 | `src/Kernel/Execution/JitHost.Objects.cs:172,239,537`, `JitHost.Casting.cs:101` | Optimisation callbacks are stubbed: devirtualisation, static-readonly folding, exact classes, default comparers, `getTypeLayout`. Tier-1 code is weaker than upstream's. | Port upstream `CorInfoImpl` logic callback by callback, measuring each (not reached in P4). | M | Any |
| E14 | `src/Kernel/Runtime/Jit/CodeHeap.cs` | A fixed 64 MiB heap: an unloaded app's code returns to a free list (P6), but shared tier-0 and stub code is never reclaimed, and exhaustion panics the kernel. | Grow by reserving more ranges; throw `OutOfMemoryException`; later free tier-0 code once no stack holds it. | M | P8 |
| E20 | `src/Kernel/Execution/*` (helpers and `OsNetApps_*` exports) | A kernel-world exception thrown by an engine helper or export that app code called (a bug, or an unexpected type-system failure) unwinds into app frames as a kernel object: no app `catch` matches it, and it is reported as unhandled. | Translate at the boundary, as `JitFailure` does for compilations: catch in each export and throw the app world's exception. | S | Any |
| E21 | `src/Kernel/Execution/AppReflection.cs` (`FieldAccess`) | Reflection cannot read or write `[ThreadStatic]` fields (`FieldInfo.GetValue` throws `NotSupportedException`): NativeAOT's accessor wants its own thread-static type index. | Serve thread statics through an engine callback for the current thread's block. | S | Any |
| E22 | `src/Kernel/Execution/Statics.cs` | The app CoreLib's own class constructors run by the engine's protocol, not its `ClassConstructorRunner` (which they implement): the first caller sees a failure unwrapped, and other threads wait by yielding. Reflection over a CoreLib static (`GetStaticClassConstructionContext`) goes through the runner instead. | Run CoreLib's constructors through the runner too, once the types the runner itself uses are initialized eagerly, as ILC preinitializes them. | S | Any |
| E17 | `src/Kernel/Execution/JitHost.Code.cs` (`RecordRelocation`), `JitHost.cs` | Code embeds absolute handle, cell and MethodTable addresses, and relocations are applied without being recorded. Since P6 handles, cells and code belong to a load context and go with it; what is left blocks a code cache. | Record relocations symbolically. | L | P8 |
| E23 | `src/Kernel/Execution/LoadContext.Memory.cs` (`Reclaim`), ILC's `TypeSystemContext` | An unloaded app's type-system objects stay: ILC's caches (instantiated types and methods, signatures) keep its `TypeDesc`s, `MethodDesc`s and `EcmaModule`, about 100 KiB of kernel heap per load/stop cycle of `apps/Churn` (`ee.unload_reclaims`). Its image is freed; nothing reads it again. Also small: the engine's per-method index lists (`JitFrames`, `MethodEntryPoints`, 8 B per compiled method) and the receiver caches generic virtual call sites grow at run time are not reclaimed. | Purge ILC's lock-free hashtables of the context's entries under their writer locks (readers that miss re-check there), or give each app a type-system context of its own for its private types; reuse the index lists' freed slots. | M | P8 |

## 3. Runtime, memory, threading

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| R10 | `src/Kernel/Runtime/GcHeap.cs:24,81-87,294-315` | A 1 GiB on-demand reservation, a separately committed start-bit map and low-memory heuristics. | The whole-RAM heap of OS-Plan §3.9. | L | P7 |
| R11 | `src/Kernel/Runtime/GarbageCollector.cs:125-144`, `boot/entry.S:701,1203-1229` | Roots are fully conservative (stacks, TLS, XSAVE areas). `RhpPInvoke`/`RhpReversePInvoke` are empty, `RhpTrapThreads` is never set, and the write barriers are plain stores. | The standalone GC with NativeAOT's card-marking barriers, then precise roots via upstream's GC info decoder (OS-Plan §3.9, §3.13). | L | P7 |
| R27 | `src/Kernel/Threading/KernelLock.cs` and its users | The big kernel lock still guards the native heap, kernel page tables and range allocation, the GC heap's refill and large-object path, and the collector. P4 split off the scheduler, wait objects, interrupt dispatch, the frame allocator and the allocation fast path; the rest showed no contention in the P4 benchmarks, but nothing measures it (R24). | Split further where hold times show contention: the native heap first (the JIT allocates through it). | M | Any |
| R28 | `src/Kernel/Memory/KernelAddressSpace.cs` (`AllocateStack`) | Stacks are 8192 slots of 8 MiB: a `Thread(maxStackSize)` above 8 MiB is clamped, and the 8193rd live thread panics. A freed slot keeps two pages only while fewer than 256 slots are free. | Grow the slot table on demand; return `OutOfMemoryException` to `Thread.Start` instead of panicking. | S | Any |
| R14 | `boot/entry.S:105` | The stack-guard cookie's only entropy is a boot-time `rdtsc`. | Use RDRAND when available. | S | Any |
| R15 | `Diagnostics/ThreadDump.cs:26`, `Profiler.cs:39`, `Panic.cs` | Three frame-pointer walkers and two identical code-naming hooks. ThreadDump reads stale `SavedRsp` for threads running on other CPUs. | One walker and one hook; skip running threads. | S | Any |
| R16 | `Arch/X64/Gdt.cs:19,39,78`, `Runtime/RuntimeContract.cs:18`, `Scheduler.cs:391` | Dead: `IstGeneral` (32 KiB per CPU) and the unused `ThreadExitCallback` getter. Waste: a full 4 KiB frame per 0x100-byte TCB. | Delete; allocate TCBs from a slab. | S | Any |
| R17 | `Threading/Synchronization.cs:61`, `Runtime/Finalization.cs:166` | A temporary `WaitQueue` is built to wake one thread. `WaitForPendingFinalizers` polls `Sleep(1)`. | `Scheduler.Wake(thread)`; a `KernelEvent`. | S | Any |
| R18 | `src/Kernel/Time/Tsc.cs:35` | Two 64-bit divisions per timestamp. | A precomputed multiply and shift. | S | Any |
| R24 | `src/Kernel/Threading/InterruptGuard.cs`, `KernelLock.cs`, `SpinLock.cs` | No visibility into interrupts-off time, nor into how long the kernel lock and the spinlocks are held. A CPU stuck with interrupts off hangs silently, and with it a TLB shootdown or a collection waiting for it. | Record IF=0 duration and hold times per call site; assert a bound in tests; add an `irqoff` shell command; add an NMI watchdog (LAPIC performance counter) that panics with stacks when a CPU stops making progress. | M | Any |
| R25 | `src/Kernel/Arch/X64/Interrupts.cs:18,52` | Every IDT entry is an interrupt gate (0x8E), so exceptions run with interrupts off and hold off the timer and IPIs. #PF must stay one: it runs on its own IST stack, where an interrupt could switch threads (P4). | Trap gates for the other exceptions, once their handlers do more than raise a managed exception. | S | Any |

## 4. Services: platform ABI, storage, network, drivers

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| S5 | `host/OsNet.Storage/FatVolume.Write.cs` (`SetFat`) | Each FAT entry change writes its sector to every FAT copy at once: allocating a cluster chain writes the same sector many times. | Batch FAT updates per sector within one operation. | S | Any |
| S31 | `host/OsNet.Host/Apps/AppCatalog.cs` (`RuntimeProperties`) | An app's `runtimeconfig.json` `configProperties` are read but not applied: `AppContext` data is one store for every app. Two live apps cannot load the same private assembly name (OS-Plan D32), so one app runs once at a time unless its assemblies are shared. | Redirect `AppContext.GetData`/`TryGetSwitch` to the calling app's properties, as `BaseDirectory` is; give reflection a load context per metadata lookup, so private names may repeat. | M | Later |
| S32 | `host/OsNet.Host/Apps/RunningApp.cs` | Generic Host apps are not told to stop the way they expect: `PosixSignalRegistration` is process-wide, so no SIGTERM reaches one app. `apps/Web` and `apps/GenericHost` register on `App.Current.Stopping`; other Generic Host apps stop only when their descriptors close. A host-aware app needs reflection metadata for its startup type, so one compiled on the device (no image metadata) must use `Main`. | Raise SIGTERM per app: keep registrations per calling app in the ABI (`SystemNative_EnablePosixSignalHandling`). Build reflection metadata for disk apps on the device. | S | Later |
| S27 | `host/OsNet.Platform/Terminal.cs`, `host/OsNet.Drivers/Display/FramebufferScreen.cs`, `Descriptors.cs` (`ConsoleDescriptor.Poll`) | The terminal has line mode only: no key mode for `Console.ReadKey`, no colours or cursor control (it reports no TTY). Poll reports console input only for the rest of a line already read, and nothing wakes a poll for it (OS-Plan D30). | A key mode and an ANSI subset in the terminal (OS-Plan §3.6), with input readiness it can signal. | M | Any |
| S28 | `src/Kernel/Platform/Capabilities.cs` (`PciMapBar`) | A mapping is not checked against the BAR's size, so a driver can map past its device's registers. | Size BARs at open (write-ones probe) and bound mappings. | S | Any |
| S29 | `host/OsNet.Network/NetEndpoint.cs` (`WaitForChange`), `NetworkStack.Tcp.cs` (`OweAck`) | Small round trips got slower when the stack moved (P5, TCG, `make net-bench`): TCP 46–54 → 56–61 µs, UDP 50–71 → 74–82 µs, while bulk TCP and HTTP got faster. A woken caller goes through the app world's `Monitor` rather than a kernel wait queue, and every received segment gets its own pure ACK, which a reply would carry anyway. | Measure first; then a cheaper waiter (a futex on the endpoint's version) and delayed ACKs with quick-ack for interactive flows, checked against slirp's Nagle. | S/M | Any |
| S30 | `host/OsNet.Network/NetworkStack*.cs` | What the stack leaves out: congestion control, SACK, window scaling (64 KiB windows), an out-of-order queue (go-back-N recovers), IPv6, more than one interface, DHCP lease renewal, sending IPv4 options. | Each when a workload needs it; window scaling and an out-of-order queue first, for long fat or lossy paths. | M | Later |

## 5. Build and tools

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| B6 | `Makefile:89,103`, `tools/fetch-runtime-sources.sh:6` | `11.0.0` is hard-coded three times; the ILCompiler version is implicit from the SDK. | One `RUNTIME_VERSION`; pin `RuntimeFrameworkVersion`. | S | Any |
| B7 | `Makefile:149-202` | 16 copy-paste `dotnet build` rules run one after another. Rules ignore `Directory.Build.props`, and `wildcard *.cs` misses subdirectories. | One traversal project, or a `foreach` generator. | M | Any |
| B8 | `Makefile:233,244,276` | Three 50 MB ISOs; the system-test ISO equals the run ISO. `make` builds both run and test ISOs. | Reuse `$(ISO)` for system tests; build only what the target needs. | M | Any |
| B9 | `Makefile:126,146,233` | The Makefile itself is a prerequisite of the disk, metadata and ISOs, so a comment edit regenerates 15 MB of metadata. | A stamp of the variables that matter. | S | Any |
| B13 | `tools/system-test.py:96-109` | Duplicates `qemu.sh`'s command line (machine, memory, SMP, network, KVM detection, OVMF). | A headless mode in `qemu.sh` that the test spawns. | M | Any |
| B14 | `tools/symbolize.sh:16` | One `llvm-symbolizer` process per frame. | Batch, as `profile-report.py` does. | S | Any |
| B15 | `tools/jit-layout/`, `spikes/s1-clrjit/build.sh` | Dead: superseded by upstream `CorInfoTypes.cs` and `tools/build-native-jit.sh`, and already drifted. | Delete. Archive `spikes/s1-clrjit/README.md` under `docs/` with an "archived" note and fix its five links. | S | Any |
| B16 | `tools/fetch-runtime-sources.sh:23` | The sparse checkout includes an unused path. | Drop it. | S | Any |
| B17 | `tools/gen-jit-callbacks.py`, `gen-typesystem-sources.py` | Manual regeneration steps. | A `make regen` target. | S | Any |
| B18 | `tools/qemu.sh:4` | The usage line omits `--symbols` and `--keep-disk-writes`. | Update it. | S | Any |
| B19 | `native/jit/osnet_pal.cpp`, `osnet_crt.c` | We maintain our own versions of helpers that upstream's `src/native/minipal` provides (UTF-8 conversion, CPU features, random). | Compile the matching minipal sources and drop ours (OS-Plan §3.13). | S | Any |

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T3 | `build/serial-*.log` | Suite time is about 99 s, of which `ee.csc_compiles_and_runs` takes 60 s and `ee.run_bcl` 21 s. UEFI once took 145 s for `run_bcl`. `make check` runs everything twice. | A firmware smoke subset for UEFI; investigate the UEFI slowdown. | M | Any |
| T4 | `ExecutionTests.cs:39-50`, `tools/system-test.py:61-70` | `ee.run_objects/threads/tasks` re-run methods already tested one by one. The system test re-runs apps the in-kernel suite covers. | Drop the duplicates; focus system tests on the shell and services. | S | Any |
| T5 | `ThreadingTests.cs:105`, `KernelTests.cs:232`, `ExecutionTests.cs:266` | Tight timing bounds under TCG (sleep accuracy, tick counts, a 3 s tier-up wait). | Widen bounds or drop upper bounds under TCG. | S | Any |
| T7 | `tools/system-test.py:73` | Expects the exact size of `disk/readme.txt`. | Compute it from the file. | S | Any |
| T11 | `src/Kernel/Testing/KernelTests.cs` (`RunAll`), `Runtime/ClasslibFunctions.cs` | Once in about twenty boots during P4 (`make test TESTS=bench SMP=4`), the boot thread failed fast at the start of `RunAll`: an unhandled kernel exception out of a class constructor, while the DHCP thread ran on another CPU. Not seen in about 25 boots during P5, after which the DHCP thread runs in the host, no longer in the kernel world; the kernel logs an unhandled kernel exception's type and message before failing fast. | On the next occurrence, read the logged exception; suspect contention on the kernel world's class-constructor locks. | S | Any |

## 7. Documentation and licensing

No open items.

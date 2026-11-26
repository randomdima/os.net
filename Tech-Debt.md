# os.net — Tech debt

Defects, cleanups and simplifications found in the code review of 2026-11-26 (commit `797a8cd`). Each item says where the problem is, what is wrong, the intended fix, its size (S/M/L) and the **phase** of [OS-Plan.md](OS-Plan.md) §6 that closes it.

- **P0** items are fixed first, on their own.
- **Pn** items are fixed when phase *n* rewrites or moves that code. They are not patched beforehand unless they bite.
- **Any** items are independent and can be taken whenever convenient.

Remove an item when it is fixed: git history keeps the record. Line numbers are as of the review and will drift.

## 1. Correctness defects

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| C1 | `src/Kernel/Threading/Scheduler.cs:360` | **Idle wake-up race.** `guard.Exit()` re-enables interrupts before `s_idleCpus` is incremented. A `MakeReady` in that window sends no IPI, so a ready thread waits up to one tick. The comment at `boot/entry.S:363` about the `sti` shadow does not hold. | Disable interrupts, increment, re-check the ready queue, then `sti; hlt`. | S | P0 |
| C2 | `src/Kernel/Runtime/Unwinding/FrameIterator.cs:186-216` | **Unsynchronised JIT frame table.** `Find` reads `s_dynamic` without the lock while `RegisterDynamic` (e.g. the tier-up thread on another CPU) shifts entries and frees the old array. Exception dispatch and stack traces can read freed memory. | Publish a new array, then free the old one later, or search under the lock. Merging with E16 removes one of the two tables. | S | P0 |
| C3 | `src/Kernel/Threading/Scheduler.cs:392` | `++s_nextId` runs outside the guard, so two CPUs can create threads with the same id. Thread statics are keyed by id. | `Interlocked.Increment`. | S | P0 |
| C4 | `src/Kernel/Arch/X64/Smp.cs:74`, `PerCpu.cs:52` | AP index is the Limine CPU-array slot while the BSP is hard-coded 0. If the BSP is not slot 0, two CPUs share index 0, and both advance `Timer.Ticks` and wake sleepers. | Number APs with a counter starting at 1. | S | P0 |
| C5 | `src/Kernel/Runtime/HardwareExceptions.cs:33` | A null dereference inside an `InterruptGuard` section becomes a managed throw that unwinds past `guard.Exit()`. The lock stays held with interrupts off, so the machine deadlocks. | Panic when the faulting context holds the kernel lock or has IF clear. | S | P0 |
| C6 | `src/Kernel/Threading/KernelLock.cs:24` | Depth is incremented before the CAS succeeds. An NMI or #MC during the spin sees depth ≠ 0 and runs as if it held the lock. | Increment after acquiring, or skip the lock for IST vectors. | S | P0 |
| C7 | `src/Kernel/Memory/KernelAddressSpace.cs:92` | `MapMmio` calls `Map4K` without the kernel lock. Concurrent table creation can lose an intermediate table. | Take the lock. Better: one `Commit` helper that holds it (R6). | S | P0 |
| C8 | `src/Kernel/FileSystems/Vfs.cs:217`, `FatVolume.Write.cs:207-252` | **FAT corruption.** Each open has its own `FatNode` with a copy of the directory entry. Unlink, rename or a second writer leaves other nodes writing into freed clusters and slots. Two writers on an empty file both allocate chains. | One shared node per (directory cluster, slot) with an open count; free on last close. | M | P0 |
| C9 | `src/Kernel/Net/NetworkStack.cs:219` | `DhcpMessageType` reads `message[o+2]` after checking only `o+1`. A malformed DHCP reply panics the kernel. | Bound-check; merge with the `DhcpOption` walker (`:229`). | S | P0 |
| C10 | `src/Kernel/Execution/Statics.cs:64-92` | A throwing `.cctor` leaves the type `Running`: other threads spin forever, and the owner later treats it as initialised. Cross-thread cycles also spin forever. | Add a `Failed` state that throws `TypeInitializationException`; wait on an event; detect cycles. | S/M | P0 |
| C11 | `src/Kernel/Execution/MethodEntryPoints.cs:130-148` | `EnsureCompiled` checks for code outside the compile lock, so N threads first-calling a method compile it N times. The losers' code stays registered. | Re-check after taking the lock, or keep a per-entry compiling state. | S | P0 |
| C12 | `src/Kernel/Execution/JitHost.cs:80-90` | Method IL and locals are resolved outside the `try`. `TypeSystemException`/`NotSupportedException` escape unconverted, and a kernel exception unwinds into app frames. | Widen the `try` to cover them. | S | P0 |
| C13 | `src/Kernel/Execution/JitHost.cs:78` | The compile lock is re-entrant, so a nested compile would overwrite the static per-compilation state. | Panic on re-entry until E15 removes the static state. | S | P0 |
| C14 | `src/Kernel/Execution/JitHost.Delegates.cs:123` | Throws a kernel-world `EntryPointNotFoundException` into app code. The same method throws app-world exceptions elsewhere. | Throw the app exception. | S | P0 |
| C15 | `src/Kernel/Execution/AppTypeSystemContext.cs:21,77-103` | `_modules` is mutated from JIT callbacks, reflection and `RunFromApp` without a lock. | Lock it. | S | P0 |
| C16 | `framework/System.Private.StackTraceMetadata/StackTraceMetadata.cs:11,32` | A frame description over 1024 chars is truncated, `IndexOf('\n')` returns -1, and `Slice` throws inside `Exception.ToString()`. Long generic names (DI, Kestrel) hit it. `AppLauncher.cs:38` truncates the app list the same way. | Return the needed length and retry with a larger buffer. | S | P1 |
| C17 | `src/Kernel/Diagnostics/Panic.cs:78-85` | Panic depth is not atomic, and only the panicking CPU halts; the others keep printing. | The first panicker wins via `Interlocked`; stop the others by IPI or NMI. | S | P0 |
| C18 | `src/Kernel/Net/Tcp.cs:288,399` | No persist timer: zero-window probes count as retransmits, so a live connection dies with `ETIMEDOUT` after about 2 minutes when the peer stops reading. | Separate persist state; do not count probes. | M | P5 |
| C19 | `src/Kernel/Net/Tcp.cs:285,383-415` | No FIN-WAIT-2 timeout, so connections leak when the peer never sends FIN. TIME-WAIT is skipped. | Add the timers. | S | P5 |
| C20 | `src/Kernel/Platform/SystemNativeFiles.Sockets.cs:26,239-262` | `ReceiveMessage` ignores flags, so `MSG_PEEK` consumes data. | Implement peek, or return `EOPNOTSUPP` for unknown flags. | S | P5 |
| C21 | `src/Kernel/Net/NetworkStack.cs:464-479`, `Tcp.cs:237` | No IPv4, UDP or TCP checksum verification. Fragments are parsed as whole datagrams. The TCP destination address is not checked. | Verify checksums, drop fragments, filter the destination. | S | P5 |
| C22 | `src/Kernel/Platform/SystemNative.cs:40` | `MMap` with an fd returns failure without setting errno, so the BCL reports a stale error. | Set `ENOTSUP`. | S | P3 |
| C23 | `src/Kernel/Platform/SystemNative.cs:143` | `SchedGetCpu` returns 0 on SMP. The thread pool and striped collections use it. | Return the CPU index. | S | P0 |
| C24 | `src/Kernel/Drivers/Ps2Keyboard.cs:101-106` | Caps Lock is applied before Ctrl, so Ctrl+C with Caps Lock yields `'C'`. | Fold case before the control mapping. | S | Any |
| C25 | `src/Kernel/Drivers/Network/VirtioNet.cs:113-116` | `written - HeaderBytes` underflows when `written < 12`. | Guard the length. | S | P0 |
| C26 | `src/Kernel/Net/Dns.cs` | The resolver records a CNAME but never re-queries, although the README says CNAMEs are followed. | Follow the chain (bounded). | S | P5 |
| C28 | `src/Kernel/Platform/SystemNative.cs:84` | `SystemNative_GetCpuUtilization` returns `int 0`, while CoreLib declares `double` (`Interop.GetCpuUtilization.cs`). The thread pool reads garbage from `xmm0`, and that value gates starvation injection (below 80%) and hill climbing (above 95%). | Return `double`, computed from per-CPU idle time (Scheduling-Plan S1). | S | P0 |
| C29 | `src/Kernel/Execution/AppThreads.cs:23-33` | `Thread(maxStackSize)` is ignored, and threads are created non-joinable. The thread exit callback is one static field, not per domain. | Honour the stack size; keep the callback with the domain (E12). | S | P0 |
| C27 | `src/Kernel/Platform/SystemNativeFiles*.cs` | `PRead`/`LSeek`/`FStat` on a socket return `EBADF`; Linux gives `ESPIPE`, or `S_IFSOCK` for fstat. | Fall out of S1's descriptor objects. | S | P3 |

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E1 | `src/Kernel/Execution/JitHost.Delegates.cs:101`, `JitHost.Calls.cs:193` | Every generic-virtual-method call and `ldvirtftn` takes the global compile lock (held across whole compilations) and does an uncached type-system lookup. DI and logging call generic virtuals heavily. | Cache MethodTable→target in the per-call-site cell; take no compile lock on the hit path. | M | P1 |
| E2 | `src/Kernel/Execution/Statics.cs:129-186`, `RuntimeTypes.cs:43` | Each static-base helper call takes the runtime-types lock plus 2–3 statics-lock lookups. Thread statics hash a tuple per access. `GetIsClassInitedFlagAddress` returns 0, so compiled code never skips the helper. | A lock-free MT→type map; a fast path once initialised; a per-thread thread-static array; an inline initialised flag. | M | P1 |
| E3 | `src/Kernel/Execution/AppReflection.cs:321-419` | The type map is rebuilt whenever the runtime-type count has changed, and the invoke map on new entries. Old blobs are never freed: O(n²) during reflection-heavy startup. | Serve type-loader lookups through engine callbacks (as `TypeServices` does), or build incrementally. | M/L | P1 |
| E4 | `src/Kernel/Execution/JitHost.cs:227-239`, `JitHost.Methods.cs:74,110,299`, `JitHost.Types.cs:149` | `Pin`/`PinUtf8` add to `s_pinned` forever on every method-info, signature and name query, so it grows with JIT activity. It also assumes a non-moving GC. | Per-compilation pins released at the end of `Compile`; one cached IL pointer per `MethodIL`. | S/M | P1 |
| E5 | `src/Kernel/Runtime/Jit/NativeSupport.cs:54`, `JitHost.cs:101` | The C# throw from a JIT fatal error bypasses RyuJIT's own traps. An inlinee failure kills the caller rather than the inline, there is no MinOpts retry, and the JIT arena leaks. | Retry once with no-inlining and MinOpts before failing; investigate returning through the JIT's error path. | S/M | P1 |
| E6 | `src/Kernel/Execution/Statics.cs:160`, `AppThreads.cs:35` | Thread-static storage and its rooted holders are never released, so thread-pool churn leaks and keeps objects alive. | Release on thread exit after the exit callback. | S | P1 |
| E7 | `src/Kernel/Execution/JitHost.Code.cs:118` | GC info is allocated per method and the pointer dropped. It leaks, and it is the data precise GC needs. | Record it with the method (`JitFrames`); free it on failure. | S | P7 |
| E8 | `src/Kernel/Execution/JitHost.cs:95`, `JitHost.Code.cs:91,101` | A failed compile leaks its code-heap chunks and CFI copies. | Free on the failure path. | S | P1 |
| E9 | `src/Kernel/Execution/MethodEntryPoints.cs:166,226` | When tier-up fails, the cell keeps pointing at the counting stub, so a shared `lock dec` runs forever. The counter is a separate, never-freed allocation. | Point the cell at the tier-0 code on failure; keep the counter in the stub's data. | S | P4 |
| E10 | `src/Kernel/Execution/JitHost.Objects.cs:508`, `AppObjects.cs:13`, `ExecutionEngine.cs:186,215`, `StackTraceNames.cs:28` | `NewString` is duplicated, and the copy-to-buffer loop appears three times. | One `NewString`, one copy helper. | S | Any |
| E11 | `src/Kernel/Execution/CoreLib.cs:10`, `JitHost.Objects.cs:491` | Helper lookups allocate three UTF-8 arrays and search types, per helper per compilation. | `u8` spans; cache helper targets in an array indexed by helper id. | S | P1 |
| E12 | `src/Kernel/Execution/ExecutionEngine.cs:11-26`, `AppClassLibrary.cs:33-43`, `AppThreads.cs:23` | Lazy global singletons without synchronisation (`Context` is published before init completes). `s_lastReported` is a shared raw pointer that can match a reused address. | Group per-domain state into a load-context object; make `s_lastReported` per-thread. | M | P6 |
| E13 | `src/Kernel/Execution/JitHost.Objects.cs:172,239,537`, `JitHost.Casting.cs:101` | Optimisation callbacks are stubbed: devirtualisation, static-readonly folding, exact classes, default comparers, `getTypeLayout`. Tier-1 code is weaker than upstream's. | Port upstream `CorInfoImpl` logic callback by callback, measuring each. | M | P4 |
| E14 | `src/Kernel/Runtime/Jit/CodeHeap.cs:14,38` | A fixed 64 MiB bump heap: no reclamation of tier-0, stub or failed-compile code, and exhaustion panics the kernel. | Grow by reserving more ranges; throw `OutOfMemoryException`; later free tier-0 code once no stack holds it. | M | P8 |
| E15 | `src/Kernel/Execution/JitHost.cs:44-68,103`, `native/jit/osnet_cxxrt.cpp:21`, `osnet_pal.cpp:22` | Per-compilation state is static and one global lock serialises all compiles. The native glue relies on it: non-atomic static-local guards and no-op critical sections. | A per-compilation context passed as the JIT's `this` handle; real guards and critical sections; concurrent compiles. | L | P4 |
| E16 | `src/Kernel/Execution/JitFrames.cs:46,83`, `Runtime/Unwinding/FrameIterator.cs:186` | Two parallel sorted address tables for JIT code. | One table whose entries carry the method record. | M | P0 (with C2) |
| E19 | `tools/gen-export-table.sh`, `src/Kernel/Execution/NativeBinding.cs` | The export table includes the asm entry points (`osnet_disable_interrupts`, `osnet_wrmsr`, `osnet_load_idt`, …), and an app P/Invoke binds to any export by name, so apps can execute privileged operations. | Split exports into the app ABI (`SystemNative_*`, `CryptoNative_*`, `OsNet*`) and nucleus-internal symbols; bind app P/Invokes only to the former. | S | P3 |
| E18 | `src/Kernel/Execution/ExecutionEngine.cs:32-45` | Domain setup sets only boolean AppContext switches, so numeric runtime settings (thread pool `MinThreads`, `Blocking.*`, `HillClimbing.*`) can't be set. | Support `AppContext.SetData` values from configuration. | S | P0 |
| E17 | `src/Kernel/Execution/JitHost.cs:184`, `JitHost.Calls.cs:193`, `JitHost.Objects.cs:323`, `JitHost.Code.cs:131` | Code embeds absolute handle, cell and MethodTable addresses, and relocations are applied without being recorded. The handle table roots every type and IL body forever. This blocks unloading and a code cache. | Record relocations symbolically; scope handles and cells per load context. | L | P6, P8 |

## 3. Runtime, memory, threading

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| R1 | `src/Kernel/Runtime/RuntimeServices.cs:225-246`, `PhysicalMemory.cs:121`, `NativeHeap.cs:73`, `ThreadLocalStorage.cs:52`, `Drivers/Virtio/Virtqueue.cs:50` | `MemoryOps.Zero`/`Move` and four other loops work byte by byte. They zero every allocation under the global lock and back `Array.Copy`. | Route all of them to the `memset`/`memmove` already in `entry.S` (`rep stosb`/`movsb`). | S | P0 |
| R2 | `src/Kernel/Runtime/RuntimeServices.cs:163-207` | Dependent handles never reuse freed slots, and the table is fixed at 16384. `ConditionalWeakTable` churn will panic. | A free list of slot pairs; a table that grows in segments. | S/M | P1 |
| R3 | `src/Kernel/Memory/NativeHeap.cs:110-124` | `Free` merges only with the next block; a free predecessor is never revisited. Allocate and free are O(n) under the global lock. | Merge on both sides; size classes if the native heap shows up in profiles. | S | P0 |
| R4 | `src/Kernel/Runtime/Finalization.cs:121-131` | Each dequeue shifts the whole ready array: O(n²) with interrupts off. | Ring buffer or head index. | S | P0 |
| R5 | `src/Kernel/Runtime/GcHeap.cs:139`, `Memory/FrameBitmap.cs:140` | Bit scans loop bit by bit; `HighestSetBit` runs for every conservative candidate. | `BitOperations.LeadingZeroCount`/`TrailingZeroCount`. | S | P0 |
| R6 | `GcHeap.Commit`, `NativeHeap.cs:54`, `KernelAddressSpace.AllocateStack/AllocateZeroed`, `Jit/CodeHeap.cs:44` | The same "map a fresh zeroed frame per page" loop five times, some taking the lock per page. | One `KernelAddressSpace.Commit(range, flags)` holding the lock once. | S | P0 |
| R7 | `src/Kernel/Memory/PageTables.cs:83`, `KernelAddressSpace.cs:133` | No TLB shootdown, yet stacks and TLS blocks that ran on other CPUs are freed and their frames reused. A stale TLB entry turns use-after-free into silent corruption. | A shootdown IPI per batch, or defer frame reuse until every CPU has flushed. | M | P4 |
| R8 | `src/Kernel/Runtime/GcHeap.cs:222-254` | Every allocation disables interrupts, takes the global lock and searches the free list. `s_collecting`/`NeedsCollection` are read unsynchronised, so collections can run back to back. | Per-CPU allocation contexts (bump within a claimed block); lock only on refill. The standalone GC brings its own allocation contexts in P7, so keep the P4 version minimal. | L | P4 |
| R9 | `src/Kernel/Threading/ThreadControlBlock.cs:77`, `Scheduler.cs:316-352` | `WaitQueue.Enqueue` walks to the tail. Sleeper insert and remove are O(n). `MakeReady` broadcasts the wake IPI to all CPUs. | A tail pointer; a sleeper heap or timer wheel; an IPI to one idle CPU from a bitmask. | M | P4 |
| R10 | `src/Kernel/Runtime/GcHeap.cs:24,81-87,294-315` | A 1 GiB on-demand reservation, a separately committed start-bit map and low-memory heuristics. | The whole-RAM heap of OS-Plan §3.9. | L | P7 |
| R11 | `src/Kernel/Runtime/GarbageCollector.cs:125-144`, `boot/entry.S:701,1203-1229` | Roots are fully conservative (stacks, TLS, XSAVE areas). `RhpPInvoke`/`RhpReversePInvoke` are empty, `RhpTrapThreads` is never set, and the write barriers are plain stores. | The standalone GC with NativeAOT's card-marking barriers, then precise roots via upstream's GC info decoder (OS-Plan §3.9, §3.13). | L | P7 |
| R12 | `src/Kernel/Console/FramebufferConsole.cs:129`, `Diagnostics/Log.cs:135` | When the screen is full, every newline copies the whole shadow buffer to write-combined memory. Serial output spins per byte. All of it runs under Log's lock with interrupts off. | A serial-only nucleus log; the console becomes a host service flushing dirty rows. | M | P2 |
| R13 | `src/Kernel/Arch/X64/DeviceInterrupts.cs:22-37`, `Interrupts.cs:102-109` | `Interrupts.Dispatch` takes the global `KernelLock` for every vector, exceptions included, so a handler waits whenever another CPU holds it (for example while allocating). Device handlers are `Action`s, and vectors are never freed. | The interrupt-line capability with blocking and awaitable waits (OS-Plan §3.5); dispatch takes only the IRQ-safe locks a handler needs (OS-Plan §3.8). | M | P3, P4 |
| R14 | `boot/entry.S:105` | The stack-guard cookie's only entropy is a boot-time `rdtsc`. | Use RDRAND when available. | S | Any |
| R15 | `Diagnostics/ThreadDump.cs:26`, `Profiler.cs:39`, `Panic.cs` | Three frame-pointer walkers and two identical code-naming hooks. ThreadDump reads stale `SavedRsp` for threads running on other CPUs. | One walker and one hook; skip running threads. | S | Any |
| R16 | `Arch/X64/Gdt.cs:19,39,78`, `Runtime/RuntimeContract.cs:18`, `Scheduler.cs:391` | Dead: `IstGeneral` (32 KiB per CPU) and the unused `ThreadExitCallback` getter. Waste: a full 4 KiB frame per 0x100-byte TCB. | Delete; allocate TCBs from a slab. | S | Any |
| R17 | `Threading/Synchronization.cs:61`, `Runtime/Finalization.cs:166` | A temporary `WaitQueue` is built to wake one thread. `WaitForPendingFinalizers` polls `Sleep(1)`. | `Scheduler.Wake(thread)`; a `KernelEvent`. | S | Any |
| R18 | `src/Kernel/Time/Tsc.cs:35` | Two 64-bit divisions per timestamp. | A precomputed multiply and shift. | S | Any |
| R19 | `src/Kernel/KernelMain.cs:76-104` | Boot calls ACPI, PCI, drivers, VFS, the network stack and the shell directly. | Split into nucleus init plus host start (OS-Plan §3.2). | L | P2 |
| R20 | `src/Kernel/Platform/SystemNative.cs:98` | The non-crypto PRNG takes the global kernel lock. | Per-thread state or CAS. | S | P4 |
| R22 | `src/Kernel/Memory/KernelAddressSpace.cs:57-67,97-111`, `Arch/X64/Interrupts.cs:78-86` | Stacks are 256 KiB, committed eagerly, and their address ranges are never reused. Demand commit is impossible today: #PF has no IST stack, so a fault on an unmapped stack page escalates to #DF. | #PF on an IST stack with an in-reservation fast path (or committed headroom); pooled stacks and ranges (Scheduling-Plan S6). | M | P4 |
| R23 | `src/Kernel/Threading/ThreadControlBlock.cs`, `Scheduler.cs:204` | Threads carry no role, and blocks record no wait kind, so the kernel cannot tell pool workers, idle parks and user blocks apart. | Role and wait-kind fields, filled as Scheduling-Plan S2 describes. | S | P4 |
| R24 | `src/Kernel/Threading/InterruptGuard.cs`, `KernelLock.cs` | No visibility into interrupts-off time. A CPU stuck with interrupts off hangs silently. | Record IF=0 duration per call site; assert a bound in tests; add an `irqoff` shell command; add an NMI watchdog (LAPIC performance counter) that panics with stacks when a CPU stops making progress. | M | P4 |
| R25 | `src/Kernel/Arch/X64/Interrupts.cs:18,52` | Every IDT entry is an interrupt gate (0x8E), so exceptions such as #PF also run with interrupts off and block the timer and IPIs. | Trap gates for exceptions. Needed once page faults do real work (Scheduling-Plan S6). | S | P4 |
| R26 | `src/Kernel/Drivers/Pci/MsiX.cs:27,46` | Every MSI-X entry targets the boot CPU (`_destinationApicId = LocalApic.Id`), so all device interrupts land on one core. | Route each queue's vector to a chosen CPU, matching the per-CPU queues. | S | P4 |
| R21 | `src/Kernel/Time/Timer.cs:21` | The timer is periodic at 100 Hz on every CPU, including idle ones. | TSC-deadline one-shot, programmed to the earlier of quantum end and next sleeper. | M | P4 |

## 4. Services: platform ABI, storage, network, drivers

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| S1 | `src/Kernel/Platform/SystemNativeFiles.cs:86-96`, `.Sockets.cs:77`, `.SocketEvents.cs:46` | Files and sockets sit in separate dictionaries sharing a counter, with 2–3 locked lookups per `Read`/`Write`. Descriptors have no owner, so an app's exit leaves sockets and listeners open. | One table of descriptor objects (file, socket, console, event port) with virtual read, write, poll and close, owned by the app scope. | M | P3 (P6 for ownership) |
| S2 | `Platform/CryptoNative.cs:22-46`, `SystemNativeFiles.cs:93`, `.SocketEvents.cs:46` | The "dictionary + lock + counter" handle-table pattern appears five times. | One `HandleTable<T>`, which later becomes the per-scope unit. | S | P3 |
| S3 | `Net/Tcp.cs:36`, `.Sockets.cs:28-38`, `Platform/SystemNative.cs:19`, `FileSystems/Vfs.cs:331` | PAL error codes are defined in four places. `ErrorNotSupported=0x10045` is unused and is actually `EPROTONOSUPPORT`. | One `Errno` in Platform; delete the dead constant. | S | P3 |
| S4 | `FileSystems/FatVolume.cs:232`, `FatVolume.Write.cs:225,352` | Every read, write and locate walks the cluster chain from the start (O(n²) sequential I/O). `Read` allocates a cluster buffer per call. | Cache position→cluster per node; read aligned clusters directly into the destination. | M | P3 |
| S5 | `FatVolume.Write.cs:231,274-311` | Clusters are zeroed and then overwritten. `SetFat` reads and writes per FAT copy, twice per allocation. | Zero only partial clusters; batch FAT updates per sector. | S | P3 |
| S6 | `FatVolume.Write.cs:87,102` | Extending a file allocates `new byte[gap]`, possibly hundreds of MB. | Zero-fill per cluster. | S | P3 |
| S7 | `FileSystems/Vfs.cs:127,172-185,245` | `Resolve` enumerates every directory on the path, reading whole FAT directories and allocating a node per entry. The ramdisk allocates per module per lookup. | A `Lookup(name)` virtual; build the ramdisk index once. | M | P3 |
| S8 | `Drivers/Storage/VirtioBlock.cs:21,75-97` | One 4 KiB bounce page, queue depth 1, and the lock held across the device wait. | DMA chains, several requests in flight, awaitable completion. | L | P3 |
| S9 | `VirtioBlock.cs:36` vs `VirtioNet.cs:36,54` | Two different ways of wiring queue completion. | `CreateQueue` owns the completion: the interrupt-line seam. | S | P3 |
| S10 | `Net/Tcp.cs:55,185,202,364,402,436` | Send and receive buffers are `List<byte>`/`Queue<byte>` handled byte by byte. `RemoveRange(0,n)` shifts up to 256 KB per ACK. | Byte ring buffers with span copies. | M | P5 |
| S11 | `Net/NetworkStack.cs:35,100-114`, `Poll()` in `.Sockets.cs:114,292`, `.SocketEvents.cs:175` | One global activity event wakes every waiter on any frame. Each waiter runs `Poll()`, so app threads run the protocol and `Tcp.Tick`. | One NAPI-style receive thread per interface, completing per-socket waiters. | L | P5 |
| S12 | `Drivers/Network/VirtioNet.cs:28,92-104`, `Virtqueue.cs:101` | One transmit frame in flight, spinning while holding a lock that receive shares. | A TX ring with lazy reclaim; separate RX and TX locks. | M | P5 |
| S13 | `VirtioNet.cs:113`, `NetworkStack.cs:436,509` | A device notify per received frame; three copies per frame. | Batch re-posting; parse spans in place. | S | P5 |
| S14 | `NetworkStack.cs:279-287,616-626` | `SendUdp`/`SendUdpTo` duplicate the datagram build; 3–6 copies per send. | One frame builder with header room; a single copy. | M | P5 |
| S15 | `NetworkStack.cs:338-361`, `Tcp.cs:14` | ARP resolution busy-waits up to 900 ms inside the transmit path, re-entering receive through a recursive lock. | A per-neighbour pending queue; sends never block. | S/M | P5 |
| S16 | `Tcp.cs:542-550,586-596` | Connection and port lookups scan a list per segment. | Dictionaries by 4-tuple and port. | S | P5 |
| S17 | `Tcp.cs:109,178,196,250,278` | A new `List<Segment>` per call, including every `Tick`. | Lazy creation or a reused buffer. | S | P5 |
| S18 | `Tcp.cs:114,458` | The ISN is the TSC xor the port, which is predictable. | RFC 6528 hash with RDRAND. | S | P5 |
| S19 | `Net/Dns.cs:40` | `ServerOverride`/`ServerPortOverride` are public mutable statics used as a test seam. | Resolver options via DI. | S | P5 |
| S20 | `Drivers/Pci/PciDevice.cs:27-38` | ECAM configuration space is accessed with plain dereferences, while `MsiX` and virtio use `Volatile`. | Volatile accessors. | S | P3 |
| S21 | `.Sockets.cs:103,142,195,308,395`, `SystemNativeFiles.cs:150`, `FatVolume.cs:258`, `CryptoNative.cs:129`, `Security/Digests.cs:363` | Small items: a closure per `WaitUntil`; a double socket lookup; a magic `access != 1`; `List<byte>` then `ToArray`; `EvpMdSize` builds a digest to get its size; the HMAC field is misnamed and key pads are not cleared. | Local cleanups. | S | With the owning phase |

## 5. Build and tools

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| B1 | `Makefile:115-119` | `FRAMEWORK_SMALL`/`FRAMEWORK_EXTENSIONS` are expanded when the Makefile is parsed, before the runtime pack is restored. A clean NuGet cache (CI) produces an image without facades or `Microsoft.Extensions.*`. | A restore stamp, then generate the list into a file the image depends on. | M | P0 |
| B2 | `tools/build-native-jit.sh:71` | Objects rebuild only when their `.cpp` changes; header changes recompile nothing. | Compiler depfiles (`-MMD`). | M | P0 |
| B3 | `Makefile:143` | MetadataGen does not depend on the runtime-sources stamp, so `make -j` races on a fresh clone. | Add the prerequisite. | S | P0 |
| B4 | `Makefile:84` | `ROSLYN_DIR` uses the `global.json` version, while `rollForward: latestPatch` allows newer SDKs. | Use `dotnet --version`. | S | P0 |
| B5 | `tools/fetch-{limine,musl,runtime-sources}.sh` | The stamp files ignore the version, so a version bump never refetches. | Write the version into the stamp and compare. | S | P0 |
| B6 | `Makefile:89,103`, `tools/fetch-runtime-sources.sh:6` | `11.0.0` is hard-coded three times; the ILCompiler version is implicit from the SDK. | One `RUNTIME_VERSION`; pin `RuntimeFrameworkVersion`. | S | Any |
| B7 | `Makefile:149-202` | 16 copy-paste `dotnet build` rules run one after another. Rules ignore `Directory.Build.props`, and `wildcard *.cs` misses subdirectories. | One traversal project, or a `foreach` generator. | M | Any |
| B8 | `Makefile:233,244,276` | Three 50 MB ISOs; the system-test ISO equals the run ISO. `make` builds both run and test ISOs. | Reuse `$(ISO)` for system tests; build only what the target needs. | M | Any |
| B9 | `Makefile:126,146,233` | The Makefile itself is a prerequisite of the disk, metadata and ISOs, so a comment edit regenerates 15 MB of metadata. | A stamp of the variables that matter. | S | Any |
| B10 | `Makefile:146` | Metadata is generated for the whole ASP.NET shared framework (134 files) on every build. | Keep while P1 is active; after P2, generate only for what the image and disk carry. | S | P2 |
| B11 | `Makefile:77,238,253,259,285`, `DeviceTests.cs:53` | Small fixes: a misplaced comment (Httpd and Missing are in the ramdisk); a wrong profile-report ELF path; `debug` attaches no data disk; the echo port is hard-coded while looking configurable, so `test` and `test-uefi` collide under `make -j`. | Fix each; pass the port on the kernel command line. | S | P0 |
| B12 | `.github/workflows/ci.yml:20` | `mtools`/`dosfstools` are not installed, and the 20-minute timeout is tight for two full suites. | Install them; raise or split the timeout. | S | P0 |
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
| T1 | `src/Kernel/Testing/KernelTest.cs:30` | An exception escaping a test panics the whole run without a summary. | Catch and count as a failure. | S | P0 |
| T2 | `KernelTest.cs:23` | A `TESTS=` prefix matching nothing passes with "0 passed". | Fail when zero tests ran. | S | P0 |
| T3 | `build/serial-*.log` | Suite time is about 99 s, of which `ee.csc_compiles_and_runs` takes 60 s and `ee.run_bcl` 21 s. UEFI once took 145 s for `run_bcl`. `make check` runs everything twice. | A firmware smoke subset for UEFI; investigate the UEFI slowdown. | M | Any |
| T4 | `ExecutionTests.cs:39-50`, `tools/system-test.py:61-70` | `ee.run_objects/threads/tasks` re-run methods already tested one by one. The system test re-runs apps the in-kernel suite covers. | Drop the duplicates; focus system tests on the shell and services. | S | Any |
| T5 | `ThreadingTests.cs:105`, `KernelTests.cs:232`, `ExecutionTests.cs:266` | Tight timing bounds under TCG (sleep accuracy, tick counts, a 3 s tier-up wait). | Widen bounds or drop upper bounds under TCG. | S | Any |
| T6 | `DeviceTests.cs:27,60,245`, `ExecutionTests.cs:305` | The "wait for DHCP" and "wait for disk" loops are duplicated. | One helper that fails loudly. | S | Any |
| T7 | `tools/system-test.py:73` | Expects the exact size of `disk/readme.txt`. | Compute it from the file. | S | Any |
| T8 | `tests/HostTests` | Only `FrameBitmap` and `CallFrameInfo` are covered. FAT, TCP, DNS parsing, command-line parsing and digests are host-testable today. | Add them as each moves behind ports (OS-Plan §7). | L | P3, P5 |
| T9 | `tools/qemu.sh:34` | Always `-smp 4`. | Add `-smp 1` (and 2/8 in P4) runs. | S | P4 |
| T10 | — | No tests for PS/2 input, TCP loss and retransmission, or `apps/Web`. | Add a `sendkey` path, a lossy echo server, and `run web` (P1). | M | P1, P5 |

## 7. Documentation and licensing

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| D1 | `boot/entry.S:520`, `Arch/X64/Interrupts.cs:9` | "Every vector runs on an IST stack": only #DF, NMI and #MC do. | Correct the comments. | S | P0 |
| D2 | `Runtime/GarbageCollector.cs:18`, `RuntimeContract.cs:67`, `entry.S:1210`, `FrameBitmap.cs:7`, `LocalApic.cs:7`, `linker.ld:35,64` | Comments predating SMP and finalization ("one CPU", "finalizers are not run", "until M6", "M2"). | Correct them. | S | P0 |
| D3 | `native/jit/osnet_pal.cpp:12`, `osnet_cxxrt.cpp:1`, `Execution/JitHost.cs:24,107` | Say JIT fatal errors panic and mention a pooled arena. Fatal errors fail the method being compiled (`NativeSupport.Fatal`), and there is no pool in v11. | Correct them. | S | P0 |
| D4 | `Net/NetworkStack.cs:13`, `Platform/SystemNative.cs:36`, `.Sockets.cs:12`, `Drivers/Serial16550.cs:5` | Stale: "every 10 ms", "no file system", "client sockets", "polled". | Correct them. | S | P0 |
| D5 | repository root | No `LICENSE` or `THIRD_PARTY_NOTICES`, although Limine, Terminus, musl and dotnet/runtime code are vendored or compiled in. | Add both. | S | P0 |

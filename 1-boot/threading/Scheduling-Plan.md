# os.net — Scheduling plan

How threads, the .NET thread pool and async fit together on os.net: the options considered, the evidence, and what we build. This expands [OS-Plan.md](../../common/OS-Plan.md) §3.8 and phase P4. Upstream paths are dotnet/runtime at tag `v11.0.0`.

## 1. Problem

Today there are two independent schedulers:
- **The kernel scheduler** (`1-boot/threading/scheduler/Scheduler.cs`) multiplexes kernel threads over CPUs:
  - one global FIFO `s_ready` under the kernel lock;
  - round-robin on a 100 Hz tick;
  - sleepers handled on CPU 0 only.
- **The BCL thread pool** (`PortableThreadPool` and `ThreadPoolWorkQueue`, the NativeAOT/Unix implementation) multiplexes work items over its worker threads. It knows nothing about the kernel.

They don't share information, and the gaps are measurable:
- **Blocking goes unnoticed.** Only `Task.Wait`/`.Result` tell the pool a worker blocked (`PortableThreadPool.NotifyThreadBlocked`, called from `Task.SpinThenBlockingWait`). Blocking in `lock`, `Monitor.Wait`, `WaitHandle`, `Sleep`, `Join` and synchronous I/O is invisible to the pool. The pool notices only through starvation detection on its gate thread, which runs every 500 ms (`PortableThreadPool.GateThread.cs`). Meanwhile a core can sit idle with work queued.
- **The kernel can't tell threads apart.** It cannot distinguish a pool worker from any other thread, or an idle-parked worker from one blocked in user code. Both are futex or monitor waits (`Threading/Synchronization.cs`), and the thread control block has no role or wait-reason field.
- **Threads are expensive in memory.** Every thread gets 256 KiB of eagerly committed stack (`Scheduler.DefaultStackBytes`, `KernelAddressSpace.AllocateStack`), plus a 4 KiB control block and a page-sized TLS block. Stack address ranges are never reused. `Thread(maxStackSize)` is ignored (`Execution/AppThreads.cs`).
- **Defects found on the way:**
  - `SystemNative_GetCpuUtilization` returns `int 0`, while CoreLib declares `double` (`Interop.GetCpuUtilization.cs`). The pool reads whatever is in `xmm0`, and that value gates both starvation injection (`GateThread.cs`, below 80%) and hill climbing (`HillClimbing.cs`, above 95%).
  - The pool's numeric settings can't be set, because the engine only sets boolean AppContext switches (`Execution/ExecutionEngine.cs`).

The question asked: should the two schedulers become one, possibly with green threads, and could async itself run on green threads?

## 2. Goal

- **No idle core while work is runnable,** with blocking of any kind noticed in microseconds, not after 500 ms.
- **Blocking stays legitimate.** BCL code, Roslyn and apps block synchronously, and that must cost little: a parked stack of a few KiB, not 256 KiB.
- **Async stays as upstream built it,** both classic and runtime-async.
- **CoreLib stays unmodified on disk.** Any interception uses the engine's existing JIT-time IL redirection, which already serves the type loader (`Execution/AppTypeLoader.cs`, `JitHost.GetMethodIL`).
- **Measured, not assumed:** idle-core time with queued work, injection latency, context switches per request, memory per blocked thread, HTTP requests per second.

## 3. Facts that decide it

**Async never reaches the kernel.**
- Every async resumption ends in the pool's queues or a captured context:
  - classic awaits: `AwaitTaskContinuation`, then `UnsafeQueueUserWorkItemInternal`;
  - runtime-async: `AsyncHelpers.DispatchContinuations`, then `ContinueOnThreadPool` or `SynchronizationContext.Post`;
  - timers: `TimerQueue`, then `UnsafeQueueHighPriorityWorkItemInternal`;
  - sockets: the `SocketAsyncEngine` event thread, then `UnsafeQueueUserWorkItem`.
- All of them funnel through `ThreadPoolWorkQueue.Enqueue`/`EnqueueAtHighPriority`.
- No official extension point covers them all. `TaskScheduler` and `SynchronizationContext` see only code that runs under them, and `ConfigureAwait(false)`, `Task.Run`, timers and sockets bypass both. Nothing can plug in a different pool on NativeAOT/Unix: `UseWindowsThreadPool` is Windows-only, and the dispatch loop's yield point is hard-wired to `false`.

**Every blocking wait ends in our code.**
- Futex waits: `SystemNative_LowLevelFutex_*`, used by `LowLevelLock` and the pool's `LowLevelLifoSemaphore`.
- Monitor waits: `SystemNative_LowLevelMonitor_*`, used by `WaitSubsystem` for `Lock`/`Monitor`, `WaitHandle`, `Sleep` and `Join`.
- So the kernel sees every block, but today it can't tell *who* is blocking or *why*.

**Our kernel threads already cost what green threads cost.**
- A switch is "save registers, swap the stack pointer" (`osnet_switch_context`), with no mode or address-space change. Singularity made the same observation ("closer to user threads, because no protection mode transitions are necessary").
- The .NET green-threads prototype (dotnet/runtimelab, 2023) measured:

  | Operation | Cost |
  |---|---|
  | Green yield + resume | about 500 ns |
  | Await + resume | about 110 ns |
  | Two OS context switches | about 8 µs |

  Its gain came from avoiding the OS boundary, which os.net does not have.

**Memory per pending operation.**
- A suspended async operation costs about 0.2–0.6 KiB (continuation objects, depending on chain depth).
- A blocked thread costs:
  - today: about 264 KiB;
  - with demand-committed stacks: about 8.5–13 KiB.
- At 10 000 concurrent operations:
  - continuations: 2–6 MB;
  - small-stack threads: 85–130 MB;
  - today's threads: about 2.6 GB.

## 4. Options considered

### 4.1 Merge the schedulers: one per-CPU queue of work items and ready threads
- **What:** redirect `ThreadPoolWorkQueue.Enqueue`/`EnqueueAtHighPriority`, the dispatch loop and the pool's control surface (`EnsureWorkerRequested`, the blocking notifications, `NotifyWorkItemComplete`, `Set/GetMin/MaxThreads`, …) to a nucleus queue.
- **Feasible:** every enqueue funnels through two methods, so coverage would be complete.
- **Costs:**
  - about 20 redirected internal methods, which break silently on upstream refactors;
  - we would have to reproduce, or knowingly drop, hill climbing, starvation handling, the timer and I/O integration, and the pool's public counters;
  - the nucleus queue would hold app-world objects;
  - work items still run on managed thread stacks, so the merge removes no context switch the cooperation design keeps.
- **Gain** over §4.5 is small when a switch is just a stack swap.
- **Not now.** It is the end state only if measurements after §4.5 show the two-queue split costing throughput.

### 4.2 Green threads / M:N under the pool
- The pool's workers would become green threads on per-CPU carrier threads.
- Our kernel threads already *are* green threads in cost.
- M:N adds a second set of stacks for GC suspension, stack walking and debugging to handle, which is part of what stopped the runtimelab prototype (P/Invoke transitions about 6× slower, a 12 KiB stack-segment floor, tooling).
- **Rejected:** no benefit over 1:1 here.

### 4.3 Async on green threads (suspend by switching stacks instead of continuation objects)
We own runtime-async's JIT-EE side (`Execution/JitHost.Async.cs`), so this was examined in its own right:
- **(a) Compile async methods as synchronous, with `Await` parking the thread.** Mechanically possible: drop `CORJIT_FLAG_ASYNC` and substitute `AsyncHelpers.Await`'s IL. Semantically broken:
  - a Task-returning call no longer returns until the work completes, so `var a = F(); var b = G(); await Task.WhenAll(a, b)` runs one after the other, and fire-and-forget never returns;
  - producer/consumer patterns deadlock;
  - `AsyncLocal` writes leak into callers;
  - captured `SynchronizationContext`s deadlock.

  **Rejected.**
- **(b) Every Task-returning call starts on its own pooled stack.** Correct semantics, but:
  - two stack switches on every call, including the majority that complete synchronously (a non-suspending runtime-async call costs about 2 ns);
  - about 40× more memory per pending operation;
  - captured contexts can't be honoured;
  - thread identity and thread statics change at call boundaries.

  **Rejected as a default.**
- **(c) Run on the caller's stack, move the frames to a new stack on first suspension.** Needs precise stack maps and no byrefs into the stack. .NET's byrefs and our conservative GC rule it out. runtimelab's version of this needed JIT changes, was "significantly slower, and does not support EH". **Rejected.**
- **(d) Resume continuations on cheap threads** and **(e) `Task.Wait` parks instead of blocking:** already true on os.net, since pool workers are our kernel threads and a kernel block *is* a park.

**Conclusion:** async stays stackless, exactly as upstream. The cheap-thread effort goes into making *blocking* cheap (§4.5, S6).

### 4.4 Async everywhere, no blocking (Midori)
Midori forbade synchronous blocking outright. That required owning the whole library stack, which is incompatible with an unmodified BCL and Roslyn. Even Midori found the costs significant: frames piling up, reentrancy, resource management. **Rejected.**

### 4.5 Recommended: 1:1 preemptive threads, unified by information (in-kernel scheduler activations)
Keep two layers with two jobs: the pool distributes work, the kernel multiplexes threads. Connect them through exact signals, at the primitives where blocking happens:
- **Scheduler activations** (Anderson et al., 1991), Windows UMS and Linux UMCG all tell a user-level scheduler when a worker blocks or unblocks. They failed on the cost and complexity of crossing the kernel boundary (NetBSD removed scheduler activations in 5.0; UMS is unsupported since Windows 11; UMCG was never merged). In os.net the "upcall" is a function call in the same address space.
- **Java Loom's lesson** (JEP 491): fix blocking at the primitive (make monitors aware of virtual threads) rather than compensating around pinning. We own every primitive.
- **Go's lesson:** separate "may run managed work on this CPU" from "thread", and hand the slot over immediately when a thread blocks. Thread-pool compensation driven from the kernel's wait path does the same.
- **The closest precedents keep it simple:**
  - Singularity: kernel threads with a wake-biased two-list policy;
  - OSv (an unmodified JVM in one address space): preemptive 1:1 threads with lock-free per-CPU queues.

## 5. Design

These are stages, each independently useful and measured. S1 was done in P0, S2–S6 in P4; what was built is noted under each, and the numbers are in [OS-Plan.md](../../common/OS-Plan.md) §6 (P4).

### S1 — Correct the contract (P0, done)
- **`GetCpuUtilization` returns `double`,** the busy share of all CPUs, from the time each CPU's idle thread spends halted.
- **`Thread(maxStackSize)` is honoured** above the default stack size. Smaller requests get the default, because RyuJIT compiles on the calling thread's stack.
- **AppContext data from the kernel command line:** `app.<name>=<value>` becomes `AppContext.SetData(name, value)`, so pool knobs can be set (`app.System.Threading.ThreadPool.MinThreads=8`, `Blocking.*`, `HillClimbing.*`).
- **Scheduler defects fixed:** the idle wake-up race, duplicate thread ids, AP numbering, and the kernel lock's depth during its spin.

### S2 — Thread roles and wait kinds (P4, done)
- **Mark each thread's role in the control block:** pool worker, pool gate, timer, socket engine, driver, app, nucleus.
- **Record each wait's kind:** idle park, user block, sleep, I/O.
- **Sources of the information:**
  - the `IsThreadPoolThread` state bit, visible at thread creation;
  - a redirect of the pool's worker-creation method;
  - redirects of the pool's semaphore `Wait`/`WaitNoSpin`/`Signal`. That semaphore has exactly one instance, the worker pool's, so its waits are by definition idle parks.
- **Visible in diagnostics:** the thread dump and the profiler show roles and wait kinds.
- **Built:** roles and wait kinds in the control block. The engine prepends a role call (`OsNet.Runtime.ThreadRoles`) to the thread procedures of the pool's workers and gate, the timer queue and the socket engine (`Execution/SchedulingRedirects.cs`, an IL prologue that leaves the method's own IL untouched), and the host's driver and service threads set theirs. Idle parks are known exactly because the pool semaphore's `Block`/`WakeOne` are redirected to the kernel (S4). `Thread.Sleep` and virtio-blk callers announce their next wait. The thread dump and the recovery shell's `threads` show them.

### S3 — Kernel-aware blocking compensation (P4, done)
- **Rule:** when a pool worker blocks in user code (any wait kind except idle park), the pool learns it at once. When the worker wakes, the pool learns that too, through the same `NotifyThreadBlocked`/`NotifyThreadUnblocked` path `Task.Wait` already uses. Blocking in `lock`, `Monitor`, `WaitHandle`, `Sleep`, `Join` and synchronous I/O then injects or releases a worker in microseconds instead of 500 ms.
- **Constraint:** the scheduler runs under the kernel lock and cannot call managed code. The notification must happen in managed code above the waits. Two candidate placements, decided at implementation:
  - **Recommended:** redirect the `WaitSubsystem` wait and sleep entry points (managed, above its internal locks) to notify around the wait.
  - **Alternative:** a kernel counter consumed by a helper thread.
- **Hazards:**
  - Do not hook `LowLevelMonitor.Wait`. It runs holding the wait monitor, and the notification takes the gate thread's lock: a lock-order inversion.
  - Guard against double notification. `Task.Wait` notifies, then waits through `Monitor`, so a thread-local flag is needed.
- **Built: the alternative.** The kernel counts pool workers in any wait other than an idle park, and a compensation thread (`ThreadRoles`, marked a pool thread) waits in the kernel for that count to change and calls the pool's `NotifyThreadBlocked`/`NotifyThreadUnblocked` once per change. The managed redirects were not enough: socket and device waits block inside the nucleus without passing through `WaitSubsystem`, and the reporting thread holds nothing, so neither hazard arises. `ThreadPool.NotifyThreadBlocked` reports nothing, so `Task.Wait` is counted once. Waits inside the JIT are not counted (more workers would wait for the same compilations), and the pool adds up to eight workers per CPU for blocked ones before it spaces new ones out (`Blocking.ThreadsToAddWithoutDelay_ProcCountFactor`), since blocked threads are cheap (S6). Queued work now starts within 0–30 ms of every worker blocking, against 450–960 ms.

### S4 — Kernel-owned parking (P4, done)
- **Mechanism:** the pool's semaphore (S2's redirect) parks and unparks on per-CPU kernel park queues.
- **Policy:**
  - the kernel chooses *which* idle worker to release: one on the CPU where the work was queued, or on an idle CPU, preferring warm caches;
  - it stops releasing workers while every CPU already has a runnable pool worker.
- **Unchanged:** the pool's queues, dispatch loop and hill climbing stay upstream's. This is "kernel-driven pool" at the cost of three redirected methods.
- **Built:** `Block` and `WakeOne` of the pool semaphore park and release in the kernel (`Threading/PoolScheduling.cs`), last in first out; a release prefers a worker whose last CPU is idle, so it starts there at once. A release that finds nobody parked is kept for the next worker to park, and a worker that times out takes one if any is left, so each release reaches exactly one worker, as upstream's semaphore requires. **Not taken:** holding back releases while every CPU already runs a pool worker. The semaphore's own counts expect every release to reach a worker; the pool's goal and hill climbing bound the runnable workers instead.

### S5 — Scheduler core (as in OS-Plan §3.8) (P4, done)
- **Run queues:** per CPU, with stealing, and a targeted wake IPI to one idle CPU.
- **Wake bias** (Singularity): a thread woken by an event runs before preempted threads and inherits the waker's remaining quantum. Request/response chains (interrupt → driver thread → socket waiter → pool worker) then flow without waiting for a tick.
- **Timer:** one-shot TSC-deadline, tickless when idle. Timed waits get sub-millisecond resolution instead of today's 10 ms.
- **Preemption:** kept, so runaway loops don't own a core. Stop-the-world uses IPIs. Precise roots later add safe points or return-address hijack (OS-Plan §3.9).
- **Deferred preemption:** a per-CPU "don't preempt" counter. When the timer fires inside such a section, it only sets "reschedule pending", and the thread switches as the section ends. Most kernel code then needs no `cli`; the three lock kinds are in OS-Plan §3.8.
- **Interrupt dispatch without the global lock:** a handler takes only the IRQ-safe locks it needs (Tech-Debt R13). Exceptions use trap gates (R25). Device vectors are spread across CPUs (R26).
- **Built** (`Threading/Scheduler.cs`): a run queue per CPU (woken, then preempted threads) under a spinlock held across the switch and released by the thread switched to; placement on the last CPU if it idles, else on an idle CPU with one targeted wake IPI, else on the last CPU; stealing before an idle CPU halts. A woken thread runs before preempted ones with what was left of its waker's slice (at least 1 ms), and a thread an interrupt wakes on its own CPU runs when the handler returns. The timer is one-shot in count mode (the slice end, 10 ms, or the CPU's earliest timed wait), so idle CPUs are tickless; timed waits are kept per CPU and a wake and its timeout race once for the waiter. Interrupt dispatch takes no kernel lock, the stop IPI parks in its handler, and MSI-X vectors go to the CPUs in turn. **Calls:** no deferred preemption and no preemption-off spinlock: every spinlock disables interrupts, so the timer never fires inside one. Exceptions keep interrupt gates: #PF must, on its IST stack (S6).

### S6 — Cheap blocked threads (P4, done)
- **Demand-committed stacks.** A page fault from stack growth currently lands on the faulting stack itself and escalates to a double fault, because only #DF, NMI and #MC have IST stacks (`Gdt.cs`, `Interrupts.cs`). So:
  - #PF gets an IST stack;
  - a fault inside the current thread's stack reservation maps a zeroed page and returns, with no context switch;
  - other faults keep today's path.

  Alternative: keep one or two committed pages of headroom below the stack pointer.
- **Reuse:** stacks and their address ranges are pooled. The TLS block and control block are sized to what they hold.
- **Target:** a blocked thread costs about 10 KiB. That makes "a dedicated thread per blocking job" and the pool's compensation threads nearly free.
- **Built:** the IST page-fault handler. Stacks sit in 8 MiB slots of their own region with one committed page; a fault in the reservation maps a zeroed page from the frame allocator, which now has its own spinlock, or from a per-CPU reserve when the fault hit code holding a spinlock; a fault below it is a reported stack overflow. Freed slots are pooled with their top two pages, unmapping is shot down on every CPU before frames are reused (R7), control and TLS blocks come from the native heap, and interrupt entry reserves the extended state's real size (576 bytes) instead of 4 KiB. A blocked kernel thread costs 8.1–8.7 KiB, an app thread blocked in `ManualResetEventSlim.Wait` 3.9–6.7 KiB, against 259–265 KiB.

### Later, only on evidence
- **A per-CPU "slot" in the Go P sense:** lower a pool worker's priority while the pool's active count exceeds the core count.
- **§4.1, the merged queue:** if S1–S6 measurements still show idle cores with queued work, or switch overhead that matters.
- **An opt-in small-stack thread API** for synchronous-style servers (the `Task.RunAsGreenThread` idea). It is just a thread with a small stack.

## 6. Risks

- **Name-based redirects** (S2–S4) can break silently on .NET upgrades. Validate signatures when redirecting, and fail loudly on a mismatch; the version is pinned anyway.
- **The redirects apply only to the JIT-compiled app world.** The nucleus's AOT CoreLib keeps upstream behaviour, which is acceptable, since the nucleus runs no pool workload.
- **Over-injection:** aggressive compensation can create too many threads under heavy blocking. The pool's own goal and `MaxThreads` still bound it, and S4's "one runnable worker per CPU" policy limits the runnable ones.
- **IST page-fault handler (S6):** it must not fault again or switch threads. Nested faults on the IST stack corrupt it.
- **GC stop-the-world:** more threads mean more stacks to scan, until precise roots arrive. Small stacks reduce the cost.

## 7. Test intentions

- **Starvation:** N pool work items each block in `lock`, `Monitor.Wait`, `Thread.Sleep` and synchronous file reads, and other queued work must still start within a bound (milliseconds, not 500 ms).
- **No oversubscription:** CPU-bound work items on an `-smp 4` guest keep about 4 runnable workers.
- **Wake-up latency:** interrupt → driver thread → socket waiter → app continuation. Measured before and after S5.
- **Memory:** 10 000 blocked threads fit in a bounded footprint (S6).
- **Regression:** runtime-async and classic async ordering semantics (`WhenAll`, fire-and-forget, `AsyncLocal` flow, `ConfigureAwait`) stay as upstream. `2-runtime/threading/tests/apps/Tasks` and `3-system/io/storage/tests/apps/Bcl` cover them.
- **Throughput:** `3-system/io/network/tests/apps/Net`, HTTP requests per second and Roslyn compile time, recorded per stage.

## 8. Decisions taken in P4

1. S3's notification: a kernel counter with a helper thread (S3), since socket and device waits never pass through managed code.
2. Roles: IL prologues on the pool's, timer's and socket engine's thread procedures, and calls from system code; idle parks from the semaphore redirect.
3. Wake bias: woken threads first, inheriting the waker's remaining slice (at least 1 ms); no priority classes.
4. S6: an IST page-fault handler; one stack size class, 8 MiB slots committed from one page.
5. S4 landed first on the global queue (with S2) and gained its placement policy with S5.

## 9. Sources

- .NET green threads: https://github.com/dotnet/runtimelab/blob/feature/green-threads/docs/design/features/greenthreads.md, https://github.com/dotnet/runtimelab/issues/2398
- Runtime async: https://github.com/dotnet/runtime/blob/main/docs/design/specs/runtime-async.md, `docs/design/coreclr/botr/runtime-async-codegen.md`, `AsyncHelpers.CoreCLR.cs`
- Thread pool: `src/libraries/System.Private.CoreLib/src/System/Threading/PortableThreadPool*.cs`, `ThreadPoolWorkQueue.cs`, `LowLevelLifoSemaphore.cs`, `Tasks/Task.cs` (`SpinThenBlockingWait`); settings: https://learn.microsoft.com/en-us/dotnet/core/runtime-config/threading
- Go scheduler: https://github.com/golang/go/blob/master/src/runtime/proc.go, https://golang.org/s/go11sched, https://go.dev/doc/go1.14
- Java Loom: https://openjdk.org/jeps/444, https://openjdk.org/jeps/491
- Scheduler activations: https://dl.acm.org/doi/10.1145/121132.121151; NetBSD: https://www.netbsd.org/~rmind/pub/netbsd_5_scheduling_apis.pdf
- Windows UMS: https://learn.microsoft.com/en-us/windows/win32/procthread/user-mode-scheduling
- Linux UMCG: https://lwn.net/Articles/879398/; sched_ext: https://docs.kernel.org/scheduler/sched-ext.html
- Midori: http://joeduffyblog.com/2015/11/19/asynchronous-everything/
- Singularity: https://pdos.csail.mit.edu/6.828/2008/readings/hunt07singularity.pdf (§3.3.2)
- OSv: https://www.usenix.org/system/files/conference/atc14/atc14-paper-kivity.pdf
- Seastar: https://seastar.io/shared-nothing/; Glommio: https://www.datadoghq.com/blog/engineering/introducing-glommio/; BEAM: https://www.erlang.org/doc/apps/erts/erl_nif.html

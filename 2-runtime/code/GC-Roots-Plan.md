# Precise GC roots and safe points (Tech-Debt R29)

Sub-plan of [Runtime-Perf-Plan.md](../common/Runtime-Perf-Plan.md) S4, written from S4's measurements (§14 there). It replaces conservative stack roots with precise ones and lets the collector stop threads at safe points. It guides the work; the mechanisms named here are directions, and the specifics are left to implementation.

## 1. Problem

- **Roots are conservative** (OS-Plan D38). `GcEnvironment.ScanRoots` reads every word of every thread's live stack (from its saved or suspended RSP up), its saved registers and its TLS. A word that points into the heap is reported as a pinned, interior root (the GC's `find_object` resolves it); a word into an unloading context's code keeps that context.
- **Threads stop anywhere.** The stop IPI parks a CPU at whatever instruction it was on (`Smp.Park`). That is sound only because every root is conservative: nothing tells the collector which registers and slots hold references at an arbitrary instruction.
- **What is already there:**
  - The JIT's GC info is kept with each method's frames (`CallFrameInfo.GcInfo`, recorded by `JitHost` and the code cache), but nothing decodes it.
  - Upstream's decoder is in the dotnet/runtime release the tree pins (`src/coreclr/inc/gcinfodecoder.h`; its `.cpp` is not yet in the sparse checkout).
  - `RhpPInvoke`/`RhpPInvokeReturn` and `RhpTrapThreads`/`RhpGcPoll` exist in `1-boot/machine/boot/entry.S` as no-ops: no transition frame is linked, and the trap flag is never set.
  - The kernel's own ILC-compiled frames carry ILC's GC info in the image.

## 2. What S4 measured (KVM, 4 CPUs, 512 MiB)

What precise roots would and would not change, by phase of the pause (Runtime-Perf-Plan.md §14):

- **The scan loop itself is small.** Timing the GC's promotion of each conservative root (`gc-roots-timed`) separates the loop from the marking it starts. An ephemeral collection of 4-apps/web/Web scans 60–70 threads and about 40 KiB of stack, of which about 1,000 words point into the heap: the loop costs about 30 µs of a 0.6–0.9 ms pause. In a full collection the stack phase is 8–19 ms, but 99% of it is marking the objects the stack roots reach, which precise roots reach too.
- **Pinning is large in full collections.**
  - Of what survived a full collection, a third to a half survived pinned in place: 4-apps/web/Web 9.2 of 26.6 MiB, the churn stops 4.9 of 9.9 MiB, Roslyn 16 of 47 MiB, the allocation benchmark's one full collection 2.3 of 3.9 MiB.
  - (The GC counts a pinned plug, the run of live objects around a pinned one, so this overstates the objects pinned, not the space compaction cannot move.)
  - Ephemeral collections pin little: 1–10% of survivors.
- **Stale words keep unloaded apps.**
  - In 2 of 4 BIOS suites on the unchanged tree, csc's context was still loaded after the host's eight collections: a live object of its types, kept by something the trace cannot name, most likely a stale stack word (Tech-Debt C31).
  - The suites' reserve then bottomed at 24 MiB free instead of 46–50 MiB, because csc's and csi's native memory overlapped.
  - In S4's gate runs the same overlap ended a UEFI suite with "out of physical memory" and once crashed csi in `mark_through_cards_for_uoh_objects` on a dead csc object, whose MethodTable was already unmapped (Tech-Debt C34's second candidate).
- **Stopping is 20–40 µs** (an IPI to every other CPU). Its p99 reached 1.2–5.5 ms in the allocation benchmark, from the log writing to the serial port with interrupts off, which the stop had to wait out; buffered since 2026-11-30 (Tech-Debt R39), the p99 is 0.16–0.3 ms.

**Expected gain.**
- **Pauses:** up to 30 µs per collection from the scan loop (5% of an HTTP ephemeral pause, 8% of an allocation one). Decoding GC info costs some of that back. Full-collection pauses do not get shorter from precise roots alone: they are marking (40–60%) and compaction (30–50%), both single-threaded.
- **Memory and unloading** is where precise roots pay:
  - no pinned plugs from stale or non-pointer words, so compaction can move the third of the heap it now leaves in place;
  - no stale-word retention, so an unloaded app's memory comes back within the host's collections (C31), which is what kept the UEFI suites near their limit (T15, R31, R36).
- **What they enable:**
  - stopping a thread that ignores its stop (C30, C32);
  - thread-level suspension, the precondition of server and parallel collection (R30). Parallel marking is the lever on full-collection pauses: 9–20 ms of marking per full collection, measured single-threaded.

## 3. Goal and success criteria

- `dotnet build -t:GcStress` (with heap verification) passes with precise roots on. A conservative fallback switch exists, and the suites pass both ways.
- Unloading reclaims as in P6, measured by `ee.unload_reclaims` and `ee.isolated_reclaims`. csc's context goes within the host's collections in every suite run (10 of 10 runs, against 2 of 4 failures now).
- Full collections' pinned survival falls by at least half on the workloads above.
- No pause or throughput regression beyond noise on S4's workloads, with S4's pause split recorded before and after.
- An app thread in a compute loop is stopped when its app stops (C30).

## 4. Options

**Placement (Runtime-Perf-Plan.md §7, "R29 placement"):**
- **A, recommended: its own OS-Plan phase (P10, "Precise roots and safe points"), with R30 (parallel collection over thread-level suspension) as its second half.**
  - The gains are unloading, memory and stop semantics, not steady-state speed, so this plan's success criteria (§2 there: workloads faster) do not measure them.
  - The work is size L and crosses the JIT host, the unwinder, the scheduler's suspension and the GC glue, like a phase.
  - Its first measurable speed gain arrives with R30, which needs it.
- B: keep it as S4's second part. That makes S4 a phase in all but name, and leaves the perf plan holding work whose acceptance is about correctness.

**How threads reach a safe point:**
- **Return-address hijack, recommended first.** The stop IPI finds a thread in managed code that is not at a safe point, and replaces the return address of its innermost frame with a stub. The thread runs on to that return, and the stub parks it. This is upstream's NativeAOT and CoreCLR approach.
  - It needs no change to code generation.
  - A thread in a long loop with no call is not reached; for such loops RyuJIT's fully interruptible GC info lets the thread stop where it is.
- **GC polls** (`RhpTrapThreads` and `RhpGcPoll`, already wired as no-ops). The JIT inserts them in loops when asked. They are simpler to reason about, but cost a load and a branch per loop iteration in all JIT-compiled code, and that cost must be measured before adoption.
- **Recommendation: hijack plus fully interruptible code where the JIT already produces it; polls only if hijack leaves a measured gap.**

**Frames the walk cannot describe precisely:**
- ILC-compiled kernel frames have ILC's GC info. Decoding it too makes the walk uniform; scanning those frames conservatively keeps the kernel out of scope at first.
- **Recommendation: conservative for kernel frames in the first step,** precise for JIT-compiled app and host frames, where the stale words that keep apps loaded live.
- Native frames (RyuJIT, the GC, C glue) hold no managed references by the nucleus coding rules (OS-Plan §5.1). A transition frame at each managed-to-native boundary lets the walk skip them.

## 5. Key design decisions and constraints

- **Decode with upstream's decoder,** driven by the C# unwinder's register sets. The decoder stays C++, built like the GC from the pinned release. The unwinder supplies registers per frame, as it does for exception dispatch.
- **Transition frames** for P/Invokes and helper calls that can reach a collection, linked from the thread (`ThreadControlBlock`), so a thread parked in native code is described by its last managed frame.
- **Cooperative mode stays "interrupts off"** inside the GC's allocator (D37). Only managed code needs safe points: the nucleus's own C# keeps running with interrupts as it does now.
- **Engine invariants to keep:**
  - Unload keepers (D33): a code address on a stack keeps its context, now found from return addresses rather than any word.
  - Tier-0 code reclaim (D42): only return addresses count.
  - Runtime-async continuations (D61).
  - The allocation restart ranges and the barrier completion in `isr_common` (D57, D62): they become unnecessary for threads stopped at safe points, but stay correct for preemption.
- **Per-universe and per-context code** (P9, D33): the GC info belongs to the code's context and goes with it.

## 6. Risks

- **GC holes:** a slot reported wrong or missed at one safe point corrupts silently, long after. Mitigations:
  - the conservative fallback switch;
  - gcstress on every step;
  - a validation mode that runs both scans and checks that every precise root is among the conservative ones.
- **Hijack edge cases:** frames with exception dispatch in progress, funclets, tail calls, and a return into code being unloaded or freed (D42).
- **Stop latency:** a thread must reach its safe point, so the stop's tail can grow. Measure it with S4's split, against today's 20–40 µs.
- **Code cache:** cached code's GC info must stay valid across boots. It is relocation-free data, but it must be versioned with the decoder.

## 7. Test intentions

- `dotnet build -t:GcStress` with precise roots, and the same with the validation mode that compares precise against conservative roots.
- Unloading: `ee.unload_reclaims` and `ee.isolated_reclaims` at their P6 and P9 numbers. csc's context goes within the host's collections in every suite run.
- A thread in a compute loop, and one blocked in a P/Invoke, are stopped and their roots reported right (a test per frame kind: JIT-compiled, funclet, transition, kernel).
- S4's pause split before and after, on HTTP, allocation, Roslyn and churn.

## 8. Open decisions

- Whether kernel frames move to precise roots too (ILC's GC info), once JIT-compiled frames are done.
- Hijack only, or polls in loops as well, by measurement.
- Whether R30's thread-level suspension lands in the same phase or follows it.
- Fetching `gcinfodecoder.cpp` and its dependencies into the sparse checkout, or vendoring the decoder under `native/`.

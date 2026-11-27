# Runtime performance plan

Steady-state speed of JIT-compiled code: the code RyuJIT produces, the runtime helpers it calls, and the collector it runs under. Boot and first-request latency are P8's subject (OS-Plan §6) and are out of scope here, except that nothing in this plan may regress them.

## 1. Problem

The system is functionally complete through P8/P9, but optimised (tier-1) code is generated with much less information than upstream gives RyuJIT, and several runtime costs were accepted along the way without being measured. Verified in the tree:

- **Optimisation callbacks are stubbed** (Tech-Debt E13), in `src/Kernel/Execution/JitHost.Objects.cs` and `JitHost.Casting.cs`:
  - `ResolveVirtualMethod` always answers "unknown", so there is no devirtualisation at all, not even for sealed classes or exactly known types. Every virtual call stays a vtable call, and none of them can be inlined.
  - `GetExactClasses` returns -1.
  - `GetStaticFieldContent` returns nothing, so static readonly values are never folded. Feature switches, cached singletons and readonly lookup tables are read at run time, and their dead branches stay in the code.
  - `GetStaticFieldCurrentClass` doesn't know the class either, so a call on a readonly singleton can't be devirtualised.
  - `GetDefaultComparerClass` and `GetDefaultEqualityComparerClass` return null. `EqualityComparer<T>.Default` and `Comparer<T>.Default` calls are never devirtualised, and they sit on the hot path of `Dictionary`, `HashSet`, `List.Contains`, sorting and LINQ.
  - `GetTypeLayout` fails, which limits how the JIT can promote struct fields to registers.
- **The P8 code cache taxes all compiled code** (OS-Plan D40). Every compilation sets `CORJIT_FLAG_RELOC` (`JitHost.Code.cs`, `GetJitFlags`), so calls, statics and type handles go through indirection cells.
  - Every class with a static constructor is reported as still needing initialisation, so even tier-1 code compiled after the constructor ran keeps an inline init check on each static access.
  - OS-Plan's P8 result measured the cold cost of this (~0.3 s of boot), but not the steady-state cost.
- **The ISA ceiling is x86-64-v2** (D10, `Arch/X64/ExtendedState.cs`). Only x87 and SSE state is saved, so the JIT may not use AVX/AVX2, and the BCL's 256-bit vector paths never run. Those paths cover span and string search, UTF-8/UTF-16 transcoding, hashing and `IndexOfAny`.
- **Every collection has a high fixed cost** (R32). Every CPU is stopped and every stack is scanned word by word, conservatively (R29). P7 measured the HTTP median pause rising from 97–111 ms to 164–178 ms.
  - Conservative roots pin whatever they appear to point at, which limits compaction.
  - Collections are serial (R30), so parallel allocation scales only 1.6–2.8× on 4 CPUs.
  - P7 tuned the gen0 budget (a sixteenth of the heap) under TCG only.
- **No profile-guided or loop-aware tiering** (OS-Plan §3.12): no dynamic PGO, so no guarded devirtualisation, and no on-stack replacement.
- **Runtime helpers have never been compared with upstream.** These are casting, interface dispatch cells (`JitHost.Calls.cs`), generic dictionary lookup, allocation and the card-marking write barrier. They run millions of times per second under real workloads.
- **The big kernel lock still guards the native heap** (R27), which JIT arenas and tier-up use while compilations run in parallel.
- **Every measurement so far is under TCG** (T12). TCG inflates memory-bound and helper costs and emulates AVX slowly, so rankings may change under KVM.

## 2. Goal and success criteria

- **A repeatable runtime benchmark suite exists**, and every stage records results before and after. It has two parts:
  - microbenchmarks, reported in ns per operation: virtual, interface and delegate calls; static access; `Dictionary`/`HashSet` operations; `List.Contains`; sorting; casts; generic-dictionary lookups; allocation; span and string search;
  - the existing workloads: Roslyn (`ee.csc_compiles_and_runs`), HTTP against apps/Web (`make net-bench`), `apps/Primes`, and parallel allocation (`make test TESTS=bench SMP=n`).
- **Every stage that ships improves at least one workload measurably, with ranges over at least 3 runs, and regresses none beyond noise.** The regression checks cover cold and warm boot, the first HTTP request, `make check`, `make test-smp` and `make test-gcstress`.
- **Profile evidence decides the order and the cut.** A stage whose profile shows no measurable share of time is recorded as not worth doing, not built.
- **KVM numbers are recorded wherever a KVM host is available**, and TCG-only conclusions are labelled as such.

## 3. Options considered

**Order of work.**
- **A, recommended: profile first, then stages ordered by breadth of benefit.** Code generation information first, because it touches every method; then the D40 tax, the ISA, the GC, and finally conditional items.
- **B: precise GC roots (R29) first.** It is a real gain for pause times, compaction and unload timing. But it is the largest and riskiest item, and it helps only allocation-heavy work, so A's broader wins would wait months behind it.
- **C: wholesale port of upstream `CorInfoImpl`.** It drags in VM data structures this engine doesn't have, and it gives no per-callback measurement. **Recommended: port callback by callback**, measuring each, with ILC's NativeAOT implementation as the primary reference because its runtime model (MethodTables, dispatch cells) matches ours.

**Resolving the D40 tax.** Measure first, by comparing tier-1 code compiled with and without `CORJIT_FLAG_RELOC` and the always-on init checks.
- **(a) Run-time tier-1:** recompile hot methods at tier 1 without relocation and with run-time state (constructors that have run, folded statics, exact current classes), and don't persist them. Cached code stays the starting point and tiering replaces the hot part. This gives full steady-state quality, but the hot set is compiled again every boot, after a warm start.
- **(b) Recorded assumptions:** keep everything relocatable, but let tier-1 code record the run-time facts it relied on as cache dependencies, so a later boot links it only when those facts still hold. This keeps warm starts warm, but it is complex, and the facts are hard to validate early in a boot.
- **(c) Accept the tax** if the measurement shows it is small.
- **Recommendation: (a) if the gap is material, otherwise (c).** (b) only on evidence that warm-start tier-1 matters. Many of S1's callbacks rely on run-time state, so this decision has to come before or together with them.

**AVX.**
- **Recommended: raise the JIT's ISA (not the kernel's) to what the CPU offers, once the extended state saved on context switch and interrupt entry is sized from CPUID.** That condition is what D10 already requires.
- **Alternative: keep v2 and hand-vectorise hot kernel paths.** It doesn't reach app or BCL code.

## 4. Stages and key design decisions

- **S0: measure.** Build the microbenchmark app and its `bench` registration.
  - Capture profiles of the four workloads with the existing sampling profiler (`src/Kernel/Diagnostics/Profiler.cs`, the `profile` flag, `tools/profile-report.py`).
  - Add a switch that measures the D40 tax, and record KVM numbers if a host allows it.
  - Output: a ranked list of where steady-state time goes. It may reorder S1–S6.
- **S1: code-generation information (E13).**
  - Devirtualisation for sealed and exactly known types first.
  - Then default comparers and static readonly folding.
  - Then exact classes and type layout.
  - Every answer must be sound in an open world: apps load later, so a type that is the only implementation today may not be tomorrow. Answers that depend on run-time state (a constructor has run, a field's current value or class) follow the D40 resolution.
- **S2: resolve the D40 tax** as decided in §3.
- **S3: AVX/AVX2 for JIT-compiled code.**
  - The saved state is sized from CPUID on every path that saves it (context switch, interrupt entry, any nested save).
  - Cached code stays keyed to the ISA fingerprint, which P8 already does.
  - The kernel image keeps its v2 floor.
- **S4: the fixed cost of each collection (R32), then precise roots (R29).**
  - **R32:** avoid the full collections the host triggers when an app stops where a younger generation suffices, and shrink stack scanning to what is live.
  - **R29:** keep the GC info P8 already stores, decode it with upstream's decoder, add transition frames for P/Invoke and helper calls, and add safe points or return-address hijacking. This also lets stop become preemptive (C30) and tightens unload timing (C31).
  - **Gen0 budget:** retune it on KVM.
  - **Server collection (R30):** stays out of scope unless S0 shows allocation scaling is the main limit on a target workload.
- **S5: dynamic PGO and on-stack replacement.** Only if, after S1, profiles still show interface or delegate calls, or methods that spend their time in loops at tier 0. RyuJIT already has both sides; the engine needs instrumentation storage, patchpoints and frame transitions. Guarded devirtualisation depends on S1's devirtualisation callbacks.
- **S6: helpers and locks.** Whatever the profile shows above noise:
  - cast caching;
  - generic dictionary lookup paths;
  - dispatch-cell polymorphism;
  - allocation and write-barrier fast paths;
  - splitting the native heap out from under the kernel lock (R27).

**Constraints that apply to every stage:**
- **Unload safety (D33).** An optimisation must never make shared code embed or directly target something owned by an unloadable app context. Devirtualising or folding across a context boundary is allowed only towards the shared context or within one context.
- **Isolation (P9).** Facts answered for one type universe never leak into code compiled for another. Folded statics are per universe.
- **The code cache stays correct.** A persisted unit never contains a fact that is false in a later boot. Anything that would put one there is either not persisted or is validated when it is linked.
- **The nucleus coding rules (OS-Plan §5.1) and the lock order are unchanged.** The kernel's own ISA floor stays at v2.

## 5. Risks and failure modes

- **Wrong-target devirtualisation** gives silent wrong behaviour, not a crash. The cases to get right are generic virtual methods, shared canonical generics, default interface methods, variance, and explicit and re-abstracted interface implementations.
- **Folding a static before its constructor finishes** bakes a stale value into the code. Fold only after initialisation is complete, as upstream does, and never across a context or universe.
- **A missed AVX save path** corrupts another thread's vector registers intermittently. It is the hardest class of bug here to diagnose, so it needs a dedicated stress test before the ISA is raised by default.
- **AVX under TCG** is emulated and may look slower than SSE there. Decide the default from KVM numbers, not TCG.
- **Precise roots** bring GC holes: a missing root, or a frame reported wrong at a safe point. Keep a conservative fallback switch and run gcstress on every step.
- **Tier-1 code recompiled every boot (D40 option (a))** costs CPU after a warm start. Measure that the warm first-request and boot numbers stay within P8's ranges.
- **TCG noise (10–20%)** can hide or invent single-digit gains. Use at least 3 runs and report ranges, and prefer microbenchmarks with many iterations.

## 6. Test intentions

- **Microbenchmarks:** deterministic iteration counts, results that show they did the work (so nothing is optimised away), and runs as part of the `bench` tests.
- **Devirtualisation:** a test per shape listed in §5 that proves the right method runs, plus a test that an app loaded later with a new subclass still dispatches correctly through code compiled before it existed.
- **Static readonly folding:** constructors with side effects, constructors that throw, and per-universe values.
- **Comparers:** enums, nullables, strings, custom `IEquatable<T>` types and reference types with overridden equality.
- **AVX:** many threads keep distinct values in vector registers across preemption, interrupts and migration between CPUs, and detect any corruption. Vectorised BCL operations give the same results with and without AVX.
- **Precise roots:** `make test-gcstress` passes with precise roots on; unloading (`apps/Churn`) still reclaims as it did in P6; pause statistics are recorded against P7's numbers.
- **No regressions:**
  - `make check`, `make test-smp` and `make test-gcstress` all pass;
  - `make net-bench` stays within its ranges;
  - P8's cold and warm boot ranges hold.

## 7. Open decisions

- **Reference baseline:** whether to compare microbenchmarks against upstream .NET on the same CPU under KVM, which would give an absolute target, or only against this system's own earlier numbers.
- **D40 resolution:** (a), (b) or (c), decided from S0's measurement.
- **AVX default:** whether it is on when running under TCG, and whether there is a command-line switch to force v2.
- **R29 placement:** whether precise roots stay in this plan as S4 or become their own OS-Plan phase, given their size.
- **Where PGO data lives:** whether it persists in the code cache, if S5 goes ahead.
- **OS-Plan numbering:** whether this becomes P10, and how its stages map onto commits.

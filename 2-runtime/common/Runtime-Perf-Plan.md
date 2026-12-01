# Runtime performance plan

Steady-state speed of JIT-compiled code: the code RyuJIT produces, the runtime helpers it calls, and the collector it runs under. Boot and first-request latency are P8's subject (OS-Plan §6) and are out of scope here, except that nothing in this plan may regress them.

## 1. Problem

The system is functionally complete through P8/P9, but optimised (tier-1) code is generated with much less information than upstream gives RyuJIT, and several runtime costs were accepted along the way without being measured. Verified in the tree:

- **Optimisation callbacks are stubbed** (Tech-Debt E13), in `2-runtime/code/jit/JitHost.Objects.cs` and `JitHost.Casting.cs`:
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
  - P7 tuned the gen0 budget (a sixteenth of the heap) under TCG only (retuned under KVM in S4, §14).
- **No profile-guided or loop-aware tiering** (OS-Plan §3.12): no dynamic PGO, so no guarded devirtualisation, and no on-stack replacement.
- **Runtime helpers have never been compared with upstream.** These are casting, interface dispatch cells (`JitHost.Calls.cs`), generic dictionary lookup, allocation and the card-marking write barrier. They run millions of times per second under real workloads.
- **The big kernel lock still guards the native heap** (R27), which JIT arenas and tier-up use while compilations run in parallel.
- **Every measurement before S0 was under TCG.** TCG inflates memory-bound and helper costs and emulates AVX slowly, so rankings may change under KVM. S0 measured under KVM (§8).

## 2. Goal and success criteria

- **A repeatable runtime benchmark suite exists**, and every stage records results before and after. It has two parts:
  - microbenchmarks, reported in ns per operation: virtual, interface and delegate calls; static access; `Dictionary`/`HashSet` operations; `List.Contains`; sorting; casts; generic-dictionary lookups; allocation; span and string search;
  - the existing workloads: Roslyn (`ee.csc_compiles_and_runs`), HTTP against 4-apps/web/Web (`dotnet build -t:NetBench`), `2-runtime/common/tests/apps/Primes`, and parallel allocation (`dotnet build -t:Kernel -p:Tests=bench -p:Smp=n`).
- **Every stage that ships improves at least one workload measurably, with ranges over at least 3 runs, and regresses none beyond noise.** The regression checks cover cold and warm boot, the first HTTP request, `dotnet build -t:Check`, `dotnet build -t:KernelSmp` and `dotnet build -t:GcStress`.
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

- **S0: measure** (done: results and the new order in §8). Build the microbenchmark app and its `bench` registration.
  - Capture profiles of the four workloads with the existing sampling profiler (`1-boot/common/diagnostics/Profiler.cs`, the `profile` flag, `common/tools/profile-report/profile-report.cs`).
  - Add a switch that measures the D40 tax, and record KVM numbers if a host allows it.
  - Output: a ranked list of where steady-state time goes. It may reorder S1–S6.
- **S1: code-generation information (E13)** (done for the type-based answers: results in §9).
  - Devirtualisation for sealed and exactly known types first.
  - Then default comparers and static readonly folding.
  - Then exact classes and type layout.
  - Every answer must be sound in an open world: apps load later, so a type that is the only implementation today may not be tomorrow. Answers that depend on run-time state (a constructor has run, a field's current value or class) follow the D40 resolution.
- **S2: resolve the D40 tax** as decided in §3.
- **S3: AVX/AVX2 for JIT-compiled code** (done, with AVX-512: results in §12).
  - The saved state is sized from CPUID on every path that saves it (context switch, interrupt entry, any nested save).
  - Cached code stays keyed to the ISA fingerprint, which P8 already does.
  - The kernel image keeps its v2 floor.
- **S4: the fixed cost of each collection (R32), then precise roots (R29).** R32's part is done (results in §14); precise roots have a sub-plan of their own ([GC-Roots-Plan.md](../code/GC-Roots-Plan.md)).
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
- **Precise roots:** `dotnet build -t:GcStress` passes with precise roots on; unloading (`2-runtime/contexts/tests/apps/Churn`) still reclaims as it did in P6; pause statistics are recorded against P7's numbers.
- **No regressions:**
  - `dotnet build -t:Check`, `dotnet build -t:KernelSmp` and `dotnet build -t:GcStress` all pass;
  - `dotnet build -t:NetBench` stays within its ranges;
  - P8's cold and warm boot ranges hold.

## 7. Open decisions

- ~~**Reference baseline**~~: settled in S0. Both are recorded: upstream .NET on the same CPU (in host user mode) is the absolute target, and this system's earlier numbers show progress (§8).
- ~~**D40 resolution**~~: settled in S0 as (c), accept the tax: it is not measurable (§8). (a) returns only if S1's run-time-dependent answers measure a gain they cannot get otherwise; call binding (E30, §10) did not need it.
- ~~**The pool's spin before parking**~~: settled in §13 (OS-Plan D60). An idle worker parks without spinning, and an idle CPU under a hypervisor polls its queue for 50 µs before it halts, which makes a wake cheap.
- ~~**AVX default**~~: settled in S3 (§12, OS-Plan D59). On by default, AVX-512 included, under TCG as under KVM (TCG offers AVX2 and no AVX-512, and its AVX2 code measured faster than its SSE code); `isa=v2` forces x86-64-v2, `isa=v3` caps at AVX2.
- **R29 placement:** whether precise roots stay in this plan as S4 or become their own OS-Plan phase, given their size. Recommended after S4's measurements (§14, [GC-Roots-Plan.md](../code/GC-Roots-Plan.md) §4): a phase of its own, with R30's parallel collection as its second half. Their gains are unloading, memory and stopping, not steady-state speed (up to 30 µs of a collection's pause), and their first speed gain needs R30.
- **Where PGO data lives:** whether it persists in the code cache, if S5 goes ahead.
- **OS-Plan numbering:** whether this becomes P10, and how its stages map onto commits.

## 8. S0 result

S0 is done. Where steady-state time goes, measured under KVM: calls, then the engine's own costs (for workloads that compile), then allocation and the thread pool's waits. The D40 tax is too small to measure.

### Environment and method

- **Host:** AMD Ryzen 7 9700X (Zen 5, 8 cores, 16 threads, AVX2 and AVX-512), Fedora with Linux 7.3.4, QEMU with KVM (`-cpu max`). It is a shared desktop. Every run recorded the host's load: 0.2–1.9% busy over the 3 s before each run (load average 1.0–5.1, most of it the run before), so all numbers come from quiet windows.
- **Guest:** 4 CPUs (others where noted), 512 MiB, BIOS, the image of this commit. The JIT's ISA is x86-64-v2 (D10).
- **Reference:** stock .NET 11.0.0 on the same host, in Linux user mode, with every core and AVX-512. This answers §7's reference-baseline decision: both are recorded, and upstream is the absolute target.
- **Ranges:** at least 3 runs (boots) per configuration. Each cell is the median of the runs, with (min–max) across runs. A microbenchmark's run is itself the median of 5 timed repetitions of a fixed iteration count, taken after warm-up.
- **Configurations of os.net:**
  - default (the boot image's code cache);
  - `jitcache=off` (everything compiled in this boot);
  - `jitcache=off jit.runtimestate`, the D40 switch (below). The tax is the difference between the last two.

### Tooling added

- **`2-runtime/common/tests/apps/RuntimeBench`** (`runtimebench`): 49 microbenchmarks.
  - On os.net: `dotnet build -t:Kernel -p:Tests=bench.runtime`, 5 timed runs each; `-p:Cmdline=runtimebench=PREFIX%2C...` selects some.
  - On stock .NET: `dotnet run --project 2-runtime/common/tests/apps/RuntimeBench -c Release -- --runs=5`.
  - Each benchmark returns a checksum of its work. The checksums were equal in all 18 runs on both runtimes, and a run whose checksum changes between repetitions exits 1.
- **`bench.branches`:** what a direct, a register-indirect and a memory-indirect call cost in the nucleus at CPL 0.
- **`jit.runtimestate`** (kernel command line, measurement only): compiles without `CORJIT_FLAG_RELOC` and reports a class whose constructor has completed as initialised. Such code is never cached (its record is marked uncacheable), so it cannot reach a cache image. It is ignored in the training boot.
- **Profiler:**
  - The host shell's `profile start|report` opens and reports a sampling window. `dotnet build -t:NetBench -p:Profile=1` uses it to profile 4-apps/web/Web's warmed-up load alone.
  - The tests' window now starts at the first test.
  - Ticks fall on a fixed 2 ms grid. Before, a CPU the scheduler re-armed more often than every 10 ms was never sampled: the first HTTP profile had 51 samples in 15 s.
  - `common/tools/profile-report/profile-report.cs` sums samples into categories by innermost frame.
- **Other knobs:**
  - `jit-code=TEXT` logs the code of matching methods in hex, for disassembly on the development machine.
  - `bench.alloc=MIB` sets the allocation benchmark's size: P4's 48 MiB takes milliseconds under KVM.
  - `Cmdline` now reaches the system-test image (`dotnet build -t:NetBench -p:Cmdline=...`).

### Microbenchmarks (ns per operation)

| benchmark | os.net | os.net, jitcache=off | os.net, jitcache=off jit.runtimestate | stock | stock, TieredPGO=0 | stock, EnableAVX=0 |
|---|---:|---:|---:|---:|---:|---:|
| `call.static` | 7.31 (7.31–7.32) | 7.31 (7.31–7.32) | 7.32 (7.31–7.32) | 1.33 (1.28–1.33) | 1.33 (1.32–1.33) | 1.09 (1.09–1.09) |
| `call.virtual.sealed` | 10.8 (10.8–10.8) | 10.8 (10.8–10.8) | 10.6 (10.6–10.6) | 0.29 (0.29–0.29) | 0.29 (0.29–0.29) | 0.29 (0.29–0.29) |
| `call.virtual.monomorphic` | 10.8 (10.8–10.8) | 10.8 (10.8–10.8) | 10.8 (10.8–10.8) | 0.29 (0.29–0.29) | 1.09 (1.09–1.10) | 0.29 (0.29–0.29) |
| `call.virtual.polymorphic` | 12.2 (12.2–12.2) | 12.2 (12.2–12.2) | 12.2 (12.2–12.2) | 0.92 (0.92–0.92) | 1.28 (1.28–1.28) | 1.01 (0.96–1.01) |
| `call.interface.monomorphic` | 7.23 (7.19–7.24) | 7.23 (7.17–7.23) | 7.31 (7.23–7.31) | 0.18 (0.18–0.18) | 0.91 (0.91–0.92) | 0.18 (0.18–0.18) |
| `call.interface.polymorphic` | 10.7 (10.7–10.8) | 10.7 (10.5–11.0) | 10.7 (10.5–10.8) | 1.15 (1.07–1.24) | 1.29 (1.29–1.47) | 1.06 (1.06–1.24) |
| `call.delegate.static` | 10.2 (10.2–10.2) | 10.2 (10.2–10.3) | 10.2 (10.2–10.2) | 0.24 (0.24–0.25) | 0.91 (0.91–0.91) | 0.24 (0.24–0.24) |
| `call.delegate.instance` | 10.4 (10.4–10.4) | 10.4 (10.4–10.4) | 10.4 (10.4–10.4) | 0.22 (0.21–0.22) | 0.91 (0.91–0.91) | 0.21 (0.21–0.21) |
| `static.plain` | 0.18 (0.18–0.18) | 0.18 (0.18–0.19) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) |
| `static.cctor.beforefieldinit` | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.19) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) |
| `static.cctor.precise` | 0.19 (0.19–0.20) | 0.19 (0.19–0.19) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) |
| `static.readonly.int` | 0.25 (0.25–0.25) | 0.25 (0.25–0.25) | 0.25 (0.25–0.25) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) |
| `static.readonly.object_call` | 11.9 (11.9–11.9) | 11.9 (11.9–11.9) | 11.5 (11.5–11.5) | 0.29 (0.29–0.29) | 0.29 (0.29–0.30) | 0.31 (0.29–0.31) |
| `static.threadstatic` | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) | 0.18 (0.18–0.18) |
| `dict.int.lookup` | 29.4 (29.4–29.4) | 29.4 (29.3–29.4) | 29.2 (29.2–29.2) | 1.37 (1.36–1.37) | 2.27 (2.27–2.28) | 1.36 (1.36–1.36) |
| `dict.string.lookup` | 43.8 (43.8–43.9) | 43.8 (43.8–44.0) | 43.8 (43.8–43.9) | 5.09 (5.08–5.11) | 10.6 (10.4–10.6) | 4.88 (4.85–4.88) |
| `dict.int.insert` | 12.6 (12.6–12.6) | 12.6 (12.6–12.7) | 12.6 (12.6–12.6) | 2.12 (2.11–2.15) | 4.23 (4.20–4.24) | 2.12 (2.09–2.17) |
| `hashset.int.contains` | 17.5 (17.5–17.7) | 17.5 (17.5–17.6) | 17.6 (17.6–17.6) | 1.38 (1.38–1.38) | 2.24 (2.23–2.24) | 1.37 (1.37–1.38) |
| `list.int64.contains` | 19.5 (19.5–19.5) | 19.1 (19.1–19.5) | 19.5 (19.5–19.9) | 1.98 (1.98–2.01) | 3.62 (3.61–3.71) | 3.65 (3.64–3.71) |
| `list.string16.contains` | 255 (255–255) | 255 (255–255) | 253 (253–253) | 9.93 (9.89–10.0) | 34.1 (34.1–34.2) | 25.4 (25.2–25.8) |
| `list.struct32.contains` | 22.3 (20.6–22.4) | 20.9 (20.9–22.2) | 20.3 (20.2–22.1) | 5.02 (5.02–5.22) | 8.43 (8.33–8.54) | 5.21 (4.98–5.22) |
| `sort.int1000` | 131362 (131329–131499) | 131388 (131358–131417) | 131326 (131313–131341) | 3166 (3147–3243) | 3226 (3181–3251) | 3107 (3006–3163) |
| `sort.string256.ordinal` | 48019 (47994–48039) | 48023 (47980–48093) | 48084 (48071–48085) | 4175 (4156–4275) | 7854 (7850–7959) | 4587 (4572–4593) |
| `sort.class256.comparison` | 26117 (26065–26155) | 26048 (26029–26053) | 26092 (26085–26152) | 5158 (5024–5246) | 4517 (4387–4546) | 5093 (4981–5340) |
| `sort.class256.icomparable` | 43225 (43171–43243) | 43240 (43234–43284) | 43256 (43241–43317) | 2452 (2445–2566) | 4761 (4727–4763) | 2411 (2373–2420) |
| `cast.isinst.sealed` | 0.37 (0.33–0.37) | 0.37 (0.37–0.37) | 0.33 (0.33–0.34) | 0.37 (0.37–0.37) | 0.35 (0.35–0.35) | 0.37 (0.36–0.41) |
| `cast.isinst.class` | 5.58 (5.58–5.58) | 5.59 (5.59–5.59) | 5.59 (5.59–5.60) | 1.12 (1.05–1.17) | 1.12 (1.12–1.15) | 1.10 (1.10–1.10) |
| `cast.isinst.interface` | 5.90 (5.90–5.91) | 5.90 (5.90–5.91) | 5.91 (5.91–5.91) | 1.65 (1.52–1.71) | 1.66 (1.65–1.85) | 1.62 (1.51–1.64) |
| `cast.castclass.class` | 10.1 (10.1–10.1) | 10.1 (10.1–10.1) | 10.1 (10.1–10.1) | 0.93 (0.87–1.28) | 1.10 (1.10–1.10) | 1.10 (0.87–1.28) |
| `cast.array_store` | 12.6 (12.6–12.6) | 12.6 (12.6–12.6) | 12.4 (12.4–12.5) | 2.62 (2.12–3.39) | 2.03 (2.03–2.12) | 2.15 (2.15–2.20) |
| `cast.unbox` | 0.35 (0.34–0.37) | 0.37 (0.37–0.37) | 0.37 (0.37–0.37) | 0.37 (0.37–0.37) | 0.37 (0.37–0.37) | 0.37 (0.31–0.37) |
| `generic.static.shared` | 7.40 (7.39–7.41) | 7.40 (7.40–7.40) | 7.40 (7.40–7.40) | 1.65 (1.56–1.65) | 1.74 (1.74–1.74) | 1.65 (1.65–1.66) |
| `generic.comparer.shared` | 22.5 (22.5–22.5) | 22.5 (22.5–22.5) | 22.3 (22.2–22.3) | 2.30 (2.13–2.30) | 2.94 (2.90–2.95) | 2.25 (2.16–2.28) |
| `generic.virtual` | 8.60 (8.60–19.0) | 8.60 (8.60–8.60) | 9.26 (9.25–9.52) | 2.34 (2.33–2.36) | 2.58 (2.57–2.94) | 2.39 (2.34–2.39) |
| `alloc.object24` | 19.7 (19.7–19.8) | 12.6 (12.6–12.6) | 12.4 (12.4–12.6) | 3.40 (3.39–3.42) | 3.39 (3.38–3.39) | 3.40 (3.39–3.43) |
| `alloc.bytes64` | 14.9 (14.9–15.0) | 14.9 (14.9–14.9) | 14.8 (14.8–14.8) | 4.18 (4.17–4.23) | 4.19 (4.16–4.23) | 4.19 (4.17–4.34) |
| `alloc.list16` | 30.7 (30.6–30.8) | 31.4 (31.2–32.1) | 30.8 (30.8–31.1) | 14.1 (13.7–24.1) | 13.7 (13.5–25.6) | 14.7 (13.4–25.9) |
| `span.indexof.byte4k` | 76.0 (75.8–82.9) | 74.1 (74.1–74.2) | 76.9 (76.1–80.3) | 16.0 (16.0–16.0) | 17.2 (14.3–17.3) | 70.9 (68.4–71.5) |
| `span.indexofany.char4k` | 109 (109–195) | 111 (110–194) | 194 (194–195) | 66.7 (66.6–66.9) | 66.6 (59.0–66.6) | 116 (106–147) |
| `span.sequenceequal4k` | 74.4 (74.0–75.8) | 77.4 (77.3–79.5) | 75.5 (74.4–79.0) | 23.8 (23.8–24.6) | 20.3 (20.1–24.8) | 112 (73.5–112) |
| `string.indexof.ordinal4k` | 280 (280–280) | 284 (282–285) | 281 (280–283) | 99.2 (87.5–99.8) | 109 (94.7–110) | 207 (193–207) |
| `string.gethashcode64` | 47.2 (47.1–47.2) | 47.2 (47.2–47.3) | 45.7 (45.7–45.7) | 27.2 (27.2–27.2) | 27.1 (27.1–27.1) | 27.1 (27.1–27.3) |
| `utf8.encode.ascii4k` | 146 (146–146) | 143 (143–143) | 144 (144–145) | 37.6 (36.2–37.9) | 36.3 (36.2–41.3) | 101 (101–101) |
| `utf8.encode.mixed4k` | 1815 (1814–1834) | 1820 (1820–1822) | 1622 (1617–1695) | 1603 (1563–1616) | 1311 (1310–1313) | 1548 (1433–1588) |
| `utf8.decode.ascii4k` | 145 (145–145) | 142 (142–144) | 142 (142–143) | 30.9 (30.7–31.5) | 32.1 (30.9–32.7) | 99.2 (99.2–99.5) |
| `linq.where_sum256` | 4877 (4866–4882) | 4879 (4870–4880) | 4878 (4877–4880) | 234 (234–235) | 528 (528–530) | 234 (224–263) |
| `lock.uncontended` | 38.1 (38.1–38.1) | 38.3 (38.3–38.3) | 38.0 (37.9–38.0) | 11.1 (11.1–11.1) | 10.6 (10.6–10.6) | 10.6 (10.6–10.6) |
| `interlocked.add` | 3.65 (3.65–3.65) | 3.65 (3.65–3.65) | 3.65 (3.65–3.65) | 3.63 (3.63–3.63) | 3.63 (3.63–3.63) | 3.63 (3.63–3.63) |
| `eh.throw_catch` | 563 (560–564) | 560 (554–570) | 564 (562–588) | 608 (604–626) | 589 (585–597) | 618 (613–619) |

What the table says, os.net (default) against stock .NET:

1. **Calls: 5–47 times as slow (7–12 ns per call).** Two causes compound.
   - **Every call from JIT-compiled code is indirect** (Tech-Debt E30). A direct call goes `call [cell]`. A virtual call, a delegate and a function pointer reach the callee's precode, whose `jmp [cell]` is a second indirect branch. That gives 7.3 ns for a call that is not inlined, 7.2 ns for an interface call (dispatch cell, target cached) and 10–12 ns for virtual and delegate calls.
   - **Nothing is devirtualised** (E13). So nothing upstream inlines after devirtualising is inlined: stock runs a sealed-type virtual call in 0.29 ns, and monomorphic interface, virtual and delegate calls in 0.18–0.29 ns through PGO's guarded devirtualisation (0.9–1.1 ns without PGO).
   - **The environment makes indirect branches dear** (`bench.branches`, Tech-Debt T19).
     - In the guest at CPL 0, a direct call costs 0.73 ns, an indirect call through a register 3.47 ns (the same with interrupts off) and one through memory 6.75 ns. Where the cell, the caller or the callee lies (code heap or kernel image) makes no difference.
     - In host user mode the same loops cost 0.73, 1.10 and 1.10 ns.
     - The guest's SPEC_CTRL and EFER.AIBRSE are 0. The host runs Automatic IBRS, STIBP always on and IBPB on VM exit. The cause is not known, and the cost may be smaller on bare metal or on another host.
2. **Default-comparer paths: 4–41 times as slow** (E13: `GetDefaultEqualityComparerClass`, `GetDefaultComparerClass`).
   - `Dictionary<int,int>` lookup 29.4 against 1.37 ns, `HashSet<int>.Contains` 17.5 against 1.38 ns, `List<string>.Contains` 255 against 9.9 ns.
   - `Array.Sort` of 1000 ints takes 131 µs against 3.2 µs. NativeAOT's CoreLib relies on the JIT devirtualising `Comparer<T>.Default`. Without that, the sort runs `ArraySortHelper<int>` with a `Comparison<int>` over the default comparer: 53% of its samples are in `GenericComparer<int>.Compare` and 27% in precode stubs.
   - LINQ (delegates and interface enumerators) is 21 times as slow.
3. **Casts: 3.6–11 times as slow.** `isinst` and `castclass` to a class or an interface, and covariant array stores, call the app CoreLib's `TypeCast` at its precode. Sealed-type checks and unboxing are inline and equal to stock.
4. **Generic code: 3.7–10 times as slow.** That is calls and comparers again: os.net compiles every instantiation exactly, so it does no generic-dictionary lookups. Its generic virtual call (lookup helper per call) takes 8.6 against 2.3 ns.
5. **Allocation: 2.2–5.8 times as slow** (R33).
   - 12.6–19.7 ns per 24-byte object against 3.4 ns. The helper saves the flags and disables interrupts around the bump allocation, and is reached through two calls.
   - The default configuration is slower than `jitcache=off` here (19.7 against 12.6 ns): not explained.
6. **Vectorised span and string paths: 1.6–4.8 times as slow.**
   - Against stock with AVX off (≈ x86-64-v2), os.net is at 0.7–1.5 times. AVX (S3) is worth 1.7–4.7 times on these paths, and almost nothing elsewhere.
   - Scalar UTF-8 transcoding of non-ASCII text is within 1.1 times.
   - `span.indexofany.char4k` is bimodal on os.net (109–111 or 194 ns from boot to boot).
7. **Equal or better:**
   - static access with and without a class constructor (the inline initialisation check is hoisted out of the loop);
   - `Interlocked.Add`;
   - exceptions, where os.net is 7% faster.
   A static readonly int is not folded (0.25 against 0.18 ns). A call on a static readonly object is neither folded nor devirtualised (11.9 against 0.29 ns, S1).
8. **Uncontended `lock`:** 38 against 11 ns (calls again).
9. **What PGO buys upstream** (stock with `TieredPGO=0`): 3–5 times on monomorphic virtual, interface and delegate calls, and 1.6–3.4 times on comparer-heavy collections, sorting and LINQ. Nothing else changes.

### The D40 tax

`jitcache=off` against `jitcache=off jit.runtimestate`:

- **Microbenchmarks:** 40 of 49 are within ±3%, and the median difference is 0.0%. The others range from −11% to +8%, except `span.indexofany.char4k`, whose bimodal 194 ns came up in all three switched boots (it also appears without the switch). Neither the initialisation checks nor `CORJIT_FLAG_RELOC` costs anything measurable:
  - the checks are a compare and a branch, hoisted out of loops;
  - RELOC only changes immediate encodings and handle folding.
- **Workloads:** the same within noise.
  - Roslyn 4.71 (4.69–4.77) against 4.70 (4.69–4.76) s.
  - Primes sequential 992 against 993 ms, `Parallel.For` 312 against 316 ms.
  - Allocation (512 MiB) 130 against 130 ms sequential and 49 against 49 ms parallel.
  - HTTP 17,178 against 17,028 requests/s, sequential median 0.19 against 0.16 ms, first request 409 against 401 ms.
- **What the switch does not measure:** what code that is not cached could do with run-time facts beyond these two: bind calls to the callee's final code (E30), fold static readonly values, devirtualise on a field's current class. Those are gains of S1 and E30, which (a) would enable. They do not come from removing D40's two costs.

### Workloads under KVM (4 CPUs, BIOS)

| Workload | os.net | Stock .NET (4 cores, `taskset`) |
|---|---|---|
| Roslyn, `ee.csc_compiles_and_runs` (fresh disk: Roslyn compiled cold) | test 4.44 s (4.42–4.47), compile 4.04 s (4.02–4.07); `jitcache=off` 4.71 s | — (not comparable: stock Roslyn is ReadyToRun) |
| Roslyn, warm (csc's cache on the disk) | test 3.09 s (3.09–3.10), compile 2.81 s (2.81–2.82) | — |
| Unloading Roslyn's context afterwards | 1.57 s cold (1.56–1.57), 0.64 s warm (E31) | — |
| 2-runtime/common/tests/apps/Primes 6,000,000, sequential | 993 ms (991–994) | 938 ms (937–938) |
| 2-runtime/common/tests/apps/Primes, `Parallel.For` | 308 ms (285–329), 3.2x | 301 ms (292–301), 3.1x |
| `schedbench primes`, one thread per CPU | 250 ms (250–251), 4.0x | — |
| `schedbench alloc 512`, sequential | 133 ms (128–146), 174 collections in 3 runs, pauses 40–158 ms in all | 58 ms, 32 collections, 1 ms pauses per run |
| `schedbench alloc 512`, parallel | 48 ms (44–65): 2.8x, 3.1x outside collections; 8 CPUs 2.6x, 5.1x outside collections; 1 CPU 1.0x | 20–22 ms, 2.6–2.9x |
| HTTP against 4-apps/web/Web, eight connections | 17,125 requests/s (16,984–17,209) | — (the client is the limit, below) |
| HTTP, one at a time | median 0.17 ms (0.16–0.23), p90 0.18 ms | — |
| 4-apps/web/Web's collections during the run | 9, pauses total 124–166 ms, max 32–37 ms, median 12–24 ms | — |
| Network, `net bench` | TCP via the host 94.9 MiB/s (90–99), 100 KB round trip 1.0 ms, TCP round trip 71 µs, UDP 72 µs | — |

Notes on the table:
- Primes is arithmetic in one method on both runtimes; os.net is 6% slower sequentially and equal in parallel.
- The HTTP client is `common/tests/system-test.py`'s Python (since replaced by C#, Build-Plan M6) with 8 threads. During the run it used about 115% of one host core (its GIL), and QEMU 445% (the guest's 4 CPUs are busy, a quarter of it spinning, below). So requests per second measure the client and the slirp port forward at least as much as the guest.

### Startup and boot under KVM (Tech-Debt T12, now closed)

Three runs each. "Cold" is `jitcache=off`; "boot image" is a fresh data disk; "warm" adds the disk cache the previous run of the same workload left.

| | BIOS | UEFI |
|---|---|---|
| Boot to the host's shell, from QEMU start | cold 1.6 s, boot image 1.4 s (1.3–1.4), warm 1.3 s | cold 5.1 s (5.1–5.2), boot image 5.0 s (4.9–5.0), warm 4.9 s |
| `Shell ready` after kernel entry | cold 701 ms (697–708), boot image 499 ms (476–505), warm 433 ms (432–438) | cold 689 ms (688–700), boot image 485 ms (482–491), warm 436 ms (429–438) |
| First HTTP request to 4-apps/web/Web | cold 410 ms (408–411), boot image 404 ms (403–428), warm 171 ms (170–171) | cold 374 ms (358–374), boot image 404 ms (383–406), warm 167 ms (167–168) |
| `ee.run_net` (alone, starts the host) | 562 ms (560–564) | — |

- UEFI's extra 3.5 s from QEMU start is OVMF.
- As under TCG, the boot image's cache does not help the first request: 4-apps/web/Web's code is not in the boot set. The warm disk cache cuts it by 58%.
- P8's exit criterion (warm faster than cold under KVM) holds.

### Where steady-state time goes (profiles)

Sampled at 2 ms on every CPU; the split is by innermost frame, as a share of busy samples.

| Category | Roslyn cold | Roslyn warm | Primes | Alloc 512 MiB | HTTP (warmed up) | Microbenchmarks |
|---|---:|---:|---:|---:|---:|---:|
| JIT-compiled code | 2.9% | 7.0% | 99.1% | 13.1% | 51.4% | 79.6% |
| Code-heap stubs (precodes) | 2.0% | 1.3% | 0.0% | 0.2% | 0.9% | 14.9% |
| Runtime helpers (dispatch, casts, barriers, statics, EH) | 5.5% | 8.1% | 0.1% | 3.8% | 3.8% | 2.7% |
| Allocation (fast and slow path) | 0.6% | 0.7% | — | 43.8% | 0.3% | 0.8% |
| GC (collection code seen) | 0.0% | 0.1% | — | — | 0.1% | 0.0% |
| Locks and spinning | 2.4% | 3.1% | 0.0% | 15.7% | 27.3% | 0.2% |
| Scheduler, interrupts, timer | 2.0% | 2.7% | 0.0% | 0.3% | 14.5% | 0.0% |
| Engine (JIT host, type system, metadata, code cache, unloading) | 50.2% | 65.0% | 0.4% | 6.2% | 0.7% | 0.8% |
| RyuJIT | 17.7% | 2.7% | 0.2% | 10.6% | 0.1% | 0.3% |
| Kernel memory (native and code heaps) | 11.4% | 3.3% | — | 0.2% | 0.1% | 0.0% |
| Other (log, kernel-world CoreLib, ...) | 5.3% | 6.0% | 0.2% | 6.1% | 0.8% | 0.7% |
| Busy share of all samples | 19% | 11% | 47% | 44% | 77% | 18% |

- **Roslyn** is a startup workload even when warm. Its time is the engine: ILC's type system (`EcmaType.GetVirtualMethods`, metadata hash tables), RyuJIT, the native heap and unloading.
  - `NativeHeap.Allocate` alone is 8.4% (first fit over a free list, R34).
  - `LoadContext.Reclaim` is 12.4% cold and 6.2% warm (E31).
  - `RhpInterfaceDispatch` is 3–5%: the kernel's own interface calls.
  - Roslyn's own code is 3–7%.
- **Primes** is all JIT-compiled code in `IsPrime`. Nothing in this plan changes it, except code quality in one loop, where os.net is within 6% of stock.
- **Allocation:**
  - `GcHeap.Allocate`'s fast path is 31%, the interrupt-flag save 15% and `GcEnvironment.Allocate`'s slow path 12%; the benchmark's own loop is 13% (R33).
  - The collector itself is barely seen. It runs with interrupts off (cooperative mode), so its ticks land where interrupts come back on. The profile charges collections to their callers: GC time is undercounted here, and the GC's own statistics are the measure for it.
- **HTTP:**
  - Pool workers spin before they park: 27% in `osnet_pause`, under `LowLevelLifoSemaphore.WaitSlow`.
  - Waking and parking them is a further 20–25%: `PoolScheduling.Unpark` 7.9%, `Park` 4.0%, `ThreadWaitInfo.TrySignalToSatisfyWait` 8.3%, `ThreadWaitInfo.Wait` 4.0%.
  - The virtio-net send path is 5.3%. Kestrel's own code is spread thin.
- **Microbenchmarks:** 15% of their time is in precodes, the second indirect branch of virtual and delegate calls.

### Ranking, and what it means for S1–S6

1. **Calls (S1, plus a new call-binding item).** This dominates every microbenchmark group except vectors, and every JIT-compiled-code-heavy path. The order of S1 stays: devirtualisation for sealed and exact types and the default comparers first. Those answers depend only on types, not on run-time state, so they need no D40 change.
   - **Add E30 as a stage**, after S1's devirtualisation: point vtable slots, delegates and function pointers at final code (removing the precode hop, 15% of the microbenchmarks' samples), then bind call sites to final code directly.
   - S1's run-time-dependent answers (static readonly folding, a field's current class) come last. They wait for evidence that they matter: here they are 0.07 ns on an int, and the readonly-object case is devirtualisation, which S1's type-based part mostly covers.
2. **Thread-pool waiting (new, ahead of S4; Tech-Debt R35).** HTTP's busy time is half spinning, parking and waking. It is a scheduling and `WaitSubsystem` question (Scheduling-Plan territory, the pool's spin count against parking cost under os.net), not a runtime-helper one. It belongs to S6's "locks", but it is measured large enough to come first there.
3. **The engine's own costs (outside S1–S6).** These are Roslyn's: the native heap (R34), unloading (E31), the type system's lookups, interface dispatch inside the kernel. They are P8-style startup costs, but they also run in steady state whenever code is compiled or a context unloaded. R34 is small and should be done with S6.
4. **Allocation (S6, before S4).** The fast path (R33) is 3–6 times stock in microbenchmarks and most of the allocation benchmark's time. Collections are measured by the GC's statistics:
   - allocation: 174 collections against stock's 32 for the same work, pauses 40–158 ms over 3 runs;
   - HTTP: pause median 12–24 ms, max 32–37 ms.
   So S4's fixed cost per collection and gen0 budget matter, but after the fast path.
   - Server GC (R30) stays out: the allocation benchmark scales 2.8x on 4 CPUs and 2.6x on 8, against stock's 2.6–2.9x on 4. On 8 CPUs, serial collections halve what scaling outside them reaches (5.1x), but no target workload is allocation-bound.
5. **AVX (S3).** It is worth 1.7–4.7 times on the vectorised span, string and UTF-8 paths and nothing elsewhere. These paths are small in the profiled workloads (`SpanHelpers.Memmove` 0.4% of HTTP), so S3 ranks lower than its place in §4, but it is isolated and not costly. It is not cut.
6. **S5 (PGO, OSR).** Upstream's PGO is worth 3–5 times on monomorphic virtual, interface and delegate calls. It needs S1's devirtualisation first and is decided after it, as planned.
7. **D40: resolution (c), accept the tax.** It is not measurable, on microbenchmarks or workloads. Revisit it as (a), tier-1 code recompiled with run-time facts and not persisted, only when E30's call binding or S1's run-time-dependent answers show a gain they cannot get otherwise.

Recommended order: S1 (type-based devirtualisation, comparers), E30 call binding, the pool's spinning and parking, R33 and R34, then S4, S3, S5, and S1's run-time-dependent answers last. D40 is closed as (c). TCG was not used for any of this. All conclusions are from KVM on one host, and the call costs carry T19's caveat.

## 9. S1 result

S1 is done for the answers that depend only on types: devirtualisation and the default comparers. Calls on sealed and exactly known types now cost what stock .NET's do, and default-comparer paths are 1.5–2.5 times as fast. The run-time-dependent answers and type layout are not shipped (below).

### What was done

- **`resolveVirtualMethod`** (`JitHost.Devirtualization.cs`): a port of upstream's open-world `DevirtualizationManager.ResolveVirtualMethod`, without ILC's whole-program refinements. RyuJIT uses an answer only when the receiver's class is exact or sealed, or the resolved method is final, so every answer follows from metadata and holds in every boot.
  - The resolved call is as cacheable as the vtable call it replaces. The modules of the receiver's hierarchy and interfaces become dependencies of the code, so a cached method links only while all of them are unchanged.
  - Stricter than upstream where the engine's dispatch could disagree with the type system or lacks a piece (Tech-Debt E32): no variant-only interface match, no generic default interface method, no override on a value type (it needs an unboxing thunk), no arrays, no async variants, nothing canonical, and no final method placed in another slot by an explicit override.
  - **D33:** a target in another app's load context is refused; the caller's own context and its universe's shared one are allowed. **P9:** every type comes from the universe being compiled for.
- **`getDefaultComparerClass`, `getDefaultEqualityComparerClass`** (`JitHost.Casting.cs`): upstream's, through ILC's `ComparerIntrinsics`. The IL provider builds `Comparer<T>.Create` and `EqualityComparer<T>.Create` from the same decision, so the class the JIT is told is the class CoreLib creates. The JIT then devirtualises and inlines the comparer's methods (through `resolveVirtualMethod`).
- **Tests** (in-kernel, `ee.devirt_*`, `ee.comparers_*`, against objects.dll compiled optimized):
  - one per devirtualisation shape of §5: sealed class, exact type, final method, covariant return (an explicit override of the base slot), generic virtual methods, generic classes over reference and value types, default interface methods, variance, explicit and re-abstracted implementations (with a diamond), boxed value types. Each checks the sum only the right targets produce and, where a call should resolve, that the JIT resolved one;
  - `ee.devirt_later_subclass`: objects.dll's `Dispatch` is compiled optimized in the shared context against its own types, then the new `2-runtime/code/tests/apps/Derived`, in its own context, calls it with its own subclasses;
  - comparers for enums, nullables, strings, IEquatable/IComparable types (a struct and an unsealed class) and a class overriding Equals: the default comparer's class, and answers from the comparer and from `Dictionary`, `HashSet`, `List.Contains`/`IndexOf`, `Array.Sort` and `BinarySearch` that a wrong comparer would get wrong.

### What was not done, and why

- **`getExactClasses`** stays -1. In an open world nothing short of sealing bounds a type's subclasses, and the JIT already knows a sealed type is exact; 0 would claim a type has no instances.
- **`getTypeLayout`** (Tech-Debt E13): without it the JIT promotes no struct to registers. Upstream's was ported and measured (three boots, the full set below): no microbenchmark or workload moved beyond noise, except `span.sequenceequal4k` at 77.4 ns against 71.1 ns, a benchmark S0 already saw vary between boots (74–79 ns). It was not shipped, by §2's rule.
- **Static readonly folding and a field's current class** (`getStaticFieldContent`, `getStaticFieldCurrentClass`, Tech-Debt E13): run-time facts, which D40 (c) keeps out of cached code. The JIT asks for the current class only as a certain fact (never speculatively, which a guard would make safe), so neither can be answered soundly in cached code. S0 put them at 0.07 ns on an int; the readonly-object call (11.9 against 0.29 ns) stays. They wait for D40 (a).
- **Class-constructor-has-run** answers: the same (D40).

### Method

Host, guest and method as in §8 (Ryzen 7 9700X, KVM, 4 CPUs, 512 MiB, BIOS). Three boots per configuration; each cell is the median with (min–max) across boots. The host was 0.2–1.5% busy over the 3 s before each run. One run whose window overlapped a build on the host (11.7% busy during it, against about 8%) was discarded and repeated. "Before" is a fresh baseline at the start of S1 (commit `2033e41`); stock .NET is §8's.

### Microbenchmarks (ns per operation)

| benchmark | before | devirtualisation | + comparers (S1) | stock .NET |
|---|---:|---:|---:|---:|
| `call.virtual.sealed` | 10.8 (10.8–10.8) | 0.29 (0.29–0.29) | 0.29 (0.29–0.29) | 0.29 |
| `call.virtual.monomorphic` | 10.8 (10.8–10.8) | 10.8 (10.8–10.8) | 10.8 (10.8–10.8) | 0.29 |
| `call.interface.monomorphic` | 7.18 (7.18–7.23) | 7.24 (7.23–7.25) | 7.20 (7.19–7.25) | 0.18 |
| `static.readonly.object_call` | 11.9 (11.9–11.9) | 11.9 (11.9–11.9) | 11.9 (11.9–11.9) | 0.29 |
| `dict.int.lookup` | 29.4 (29.4–29.4) | 29.4 (29.4–29.5) | 11.7 (11.7–11.8) | 1.37 |
| `dict.string.lookup` | 44.0 (43.9–44.1) | 44.0 (43.8–44.1) | 44.1 (43.9–44.2) | 5.09 |
| `dict.int.insert` | 12.6 (12.6–12.7) | 12.7 (12.6–12.7) | 12.6 (12.5–12.8) | 2.12 |
| `hashset.int.contains` | 17.7 (17.6–17.7) | 17.6 (17.5–17.7) | 11.9 (11.8–11.9) | 1.38 |
| `list.int64.contains` | 19.6 (19.6–19.7) | 19.2 (19.2–19.2) | 19.6 (19.2–19.6) | 1.98 |
| `list.string16.contains` | 256 (255–256) | 254 (254–255) | 254 (254–255) | 9.93 |
| `list.struct32.contains` | 20.3 (20.2–22.4) | 20.3 (20.3–22.6) | 22.2 (20.6–22.3) | 5.02 |
| `sort.int1000` | 131471 (131462–131494) | 131761 (131505–131977) | 131629 (131580–131644) | 3166 |
| `sort.string256.ordinal` | 48130 (48112–48162) | 48188 (48062–48308) | 48157 (48128–48164) | 4175 |
| `sort.class256.comparison` | 26074 (26063–26162) | 26095 (26083–26130) | 26187 (26124–26200) | 5158 |
| `sort.class256.icomparable` | 43277 (43254–43357) | 26245 (26226–26453) | 26316 (26228–26341) | 2452 |
| `generic.comparer.shared` | 22.5 (22.4–22.5) | 22.5 (22.4–22.5) | 10.3 (10.3–10.3) | 2.30 |
| `generic.virtual` | 8.61 (8.61–8.61) | 8.62 (8.61–8.63) | 8.61 (8.61–8.62) | 2.34 |
| `string.gethashcode64` | 47.2 (47.2–47.3) | 39.0 (39.0–39.1) | 39.0 (39.0–39.0) | 27.2 |
| `utf8.encode.ascii4k` | 146 (145–146) | 118 (118–119) | 118 (118–118) | 37.6 |
| `utf8.decode.ascii4k` | 145 (145–145) | 118 (118–118) | 118 (118–118) | 30.9 |
| `utf8.encode.mixed4k` | 1820 (1820–1831) | 1809 (1796–1809) | 1795 (1792–1797) | 1603 |
| `linq.where_sum256` | 4890 (4875–4892) | 4880 (4871–4882) | 4875 (4863–4875) | 234 |
| `alloc.list16` | 30.8 (30.8–30.9) | 31.7 (31.7–31.9) | 31.7 (31.6–32.0) | 14.1 |
| `span.sequenceequal4k` | 74.2 (74.1–74.4) | 71.2 (70.8–72.6) | 71.1 (70.8–71.2) | 23.8 |

The other 25 benchmarks are within ±2.2% of before, except three below 0.4 ns (`cast.isinst.sealed`, `cast.unbox`, `static.plain`), which flip between two values from boot to boot as in §8. The checksums were equal in every run.

- **Sealed and exact calls** now inline: `call.virtual.sealed` equals stock. String hashing and ASCII UTF-8 transcoding gained 17–19% from devirtualised calls inside CoreLib.
- **Comparers:** `Dictionary<int,int>` and `HashSet<int>` lookups 1.5–2.5 times as fast, the generic comparer 2.2 times, sorting `IComparable<T>` objects 1.6 times (devirtualisation alone: `GenericComparer<T>.Compare` calls `CompareTo` on a sealed type).
- **What S1 does not reach**, measured against stock:
  - **Sorting ints and strings, LINQ:** NativeAOT's `ArraySortHelper<T>` always compares through a `Comparison<T>` delegate (10 ns per call, E30), unlike CoreCLR's `GenericArraySortHelper<T>`; LINQ is delegates and interface enumerators. S5 (guarded devirtualisation of delegates and interfaces) and E30 are the levers.
  - **Monomorphic virtual and interface calls, `generic.virtual`, `static.readonly.object_call`:** the receiver's class is not known from types. Stock reaches them by PGO (S5) or the field's current class (D40 (a)).
  - **`dict.string.lookup`:** NativeAOT's `Dictionary<string,…>` uses `NonRandomizedStringEqualityComparer`, an interface call per lookup.
  - **`List.Contains`:** for `long` it is the vectorised `IndexOf` (S3); for strings and structs a loop in the comparer whose per-element calls are not inlined (E30).
- `alloc.list16` is 3% slower in both configurations (ranges do not overlap); S0 saw 30.7–32.1 ns for it across configurations of one image, so it is taken as boot-to-boot layout.

### Workloads (no regressions)

| | before | S1 |
|---|---|---|
| Roslyn, `ee.csc_compiles_and_runs` (fresh disk) | test 4.30 s (4.29–4.31), compile 3.90 s (3.90–3.92) | test 4.28 s (4.27–4.28), compile 3.89 s (3.89–3.89) |
| Unloading Roslyn's context | 1.38 s (1.38–1.40) | 1.40 s (1.40–1.42) |
| 2-runtime/common/tests/apps/Primes, sequential / `Parallel.For` | 994 ms (993–996) / 307 ms (282–330) | 995 ms (993–996) / 309 ms (284–320) |
| `schedbench alloc 512`, sequential / parallel (9 runs) | 135 ms (128–142) / 50 ms (42–63) | 132 ms (128–143) / 48 ms (44–55) |
| HTTP, eight connections | 16,914 requests/s (16,873–17,183) | 17,176 requests/s (17,079–17,341) |
| HTTP, one at a time, median | 0.19 ms (0.17–0.24) | 0.18 ms (0.17–0.21) |
| `Shell ready` after kernel entry: cold / boot image / warm | 700 (697–714) / 483 (478–494) / 442 (436–446) ms | 711 (707–714) / 480 (479–492) / 434 (433–439) ms |
| First HTTP request: cold / boot image / warm | 413 (411–414) / 405 (404–406) / 171 (171–175) ms | 409 (381–419) / 407 (385–415) / 171 (148–172) ms |

Cold boot (`jitcache=off`) is the one place more JIT work could show (devirtualised calls are then inlined): 1.6% slower by median, with ranges that touch. The steady-state workloads are dominated by other costs (§8), so S1 does not move them.

### Tests

- `dotnet build -t:Check` passes: unit (140), the in-kernel suites under BIOS and UEFI (156 each, the 17 new ones included), the system, GPU and UEFI system tests.
- `dotnet build -t:Matrix` passes on its second run. The first stopped in `test-uefi` with "managed heap exhausted" in `ee.csi_runs_lines` right after `ee.csc_compiles_and_runs`, Tech-Debt T15's known signature; `dotnet build -t:Check`'s own UEFI run had passed. The rerun passed all of it: UEFI (156), the UEFI system test, `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 CPUs (156 each) and `dotnet build -t:GcStress` (55).
- `dotnet build -t:VenusTest` passes: every harness scene against its reference image, the measurements within the baseline, the suites under virtio-gpu-gl (156).
- The type-layout port passed `dotnet build -t:Kernel` with an `ee.struct_layouts` test before it was set aside.

### Next

The order of §8 stands: E30 call binding next (it is what is left in `List.Contains`, sorting and the comparer loops), then the pool's spinning and parking, R33 and R34, S4, S3 and S5. S5 now has the devirtualisation callbacks guarded devirtualisation needs.

## 10. E30 result

E30 is done: calls bind to their callee's final code through its precode (OS-Plan D55). A direct call no longer takes an indirect branch, and a virtual, interface or delegate call takes one instead of two. Non-inlined static calls now cost what a direct call costs on this host (0.74 ns, against stock's 1.33 ns); virtual, interface and delegate calls are 27–34% cheaper; casts, comparer loops, dictionary and hash-set lookups 2.1–7.8 times as fast; sorting and LINQ 1.4–2.0 times. No workload regressed.

### What was done

- **Direct calls go to the precode** (`JitHost.Calls.cs`, `DirectCallTarget`). The JIT is given the callee's entry point as a constant (`IAT_VALUE`) instead of its cell (`IAT_PVALUE`), so it emits `call rel32` to the precode instead of `call [cell]`. The code heap and the kernel image are within rel32 reach of each other, so every such call fits; the relocation names the callee's entry point, a symbol cached code already used for `ldftn` (the cell's symbol kind is gone).
- **The precode is rebound once the code is final** (`MethodEntryPoints.BindPrecode`). When a method's code will not be replaced (compiled or linked optimised, tier-up done, or tier-up given up), its precode's first instruction, `jmp [rip+2]` through the cell, is rewritten as `jmp rel32` to the code.
  - One aligned 8-byte store replaces one whole instruction at offset 0 with another that ends before offset 8; both reach the same code (the cell already holds it). A CPU fetching the precode meanwhile sees either instruction, and one that keeps a stale fetch is equally correct. This is how CoreCLR's x64 precodes and HotSpot's call sites are patched; the Intel SDM's cross-modifying protocol would also have the executing CPU serialize, which nothing here does (Tech-Debt E33).
  - Unboxing stubs now jump to the precode with `jmp rel32` instead of through its cell.
  - `jit.nobind` (kernel command line) keeps precodes jumping through their cells, for measurement and as a fallback.
- **What stays unchanged, and why it is correct:**
  - Vtable slots, delegates, function pointers and dispatch cells still hold the precode, so entry points stay stable: delegate equality and removal, `Delegate.Method`, `MethodAtEntryPoint` and the unload keepers that find a context from a delegate's function pointer work as before.
  - Cached code holds no new fact: its calls name the callee's entry point, resolved in each boot (D40).
  - Tier-0 code is never a rebinding target, so the shared context's freed tier-0 code (D42) is still reachable only from stacks, which the collection's scan reads.
  - A precode and the code it is rebound to belong to the same context and are freed together (D33). Isolated universes (P9) have entry points of their own.
  - Stack walking, the profiler and the thread dump see the same frames: a precode never pushes one.
- **Not done, measured not worth it:** patching call sites or vtable slots to the callee's code itself. A direct call through a bound precode already costs what a direct call does (`bench.branches`: 1.10 ns per call and return through a precode-shaped stub, 0.74 ns direct; `call.static` 0.74 ns), and a slot pointing at the code would save one direct jump of a 7–9 ns indirect call. Either would also need run-time facts in cached code (D40 (a)) or a registry of slots per method (CoreCLR's `EntryPointSlots`). So D40 stays (c): call binding needed no run-time fact in cached code (§7).

### Method

Host, guest and method as in §8 and §9 (Ryzen 7 9700X, KVM, 4 CPUs, 512 MiB, BIOS); three boots per configuration, each cell the median with (min–max) across boots. The host was 0.2–1.0% busy over the 3 s before each run. "Before" is a fresh baseline at the start of E30 (commit `1dfcb1d`); "direct calls only" is E30's image booted with `jit.nobind`; stock .NET is §8's. One baseline HTTP boot hung before the host's shell (Tech-Debt T20) and its image/warm pair was rerun.

### Microbenchmarks (ns per operation)

| benchmark | before | direct calls only (`jit.nobind`) | E30 | stock .NET |
|---|---:|---:|---:|---:|
| `call.static` | 7.33 (7.32–7.35) | 3.48 (3.48–3.48) | 0.74 (0.74–0.74) | 1.33 |
| `call.virtual.monomorphic` | 10.8 (10.8–10.8) | 10.8 (10.8–10.8) | 7.69 (7.68–7.71) | 0.29 |
| `call.virtual.polymorphic` | 12.2 (12.2–12.2) | 12.2 (12.2–12.2) | 8.85 (8.85–8.86) | 0.92 |
| `call.interface.monomorphic` | 7.23 (7.23–7.23) | 7.24 (7.22–7.88) | 4.76 (4.76–4.77) | 0.18 |
| `call.interface.polymorphic` | 10.7 (10.5–10.7) | 10.6 (10.5–11.1) | 7.77 (7.31–8.03) | 1.15 |
| `call.delegate.static` | 10.2 (10.2–10.3) | 10.2 (10.2–10.2) | 6.95 (6.95–6.95) | 0.24 |
| `call.delegate.instance` | 10.4 (10.4–10.4) | 10.4 (10.4–10.4) | 6.95 (6.95–6.95) | 0.22 |
| `static.readonly.object_call` | 11.9 (11.9–11.9) | 11.9 (11.9–12.0) | 8.59 (8.59–8.60) | 0.29 |
| `dict.int.lookup` | 11.7 (11.7–11.7) | 8.43 (8.39–9.77) | 1.94 (1.94–1.95) | 1.37 |
| `dict.string.lookup` | 44.0 (43.9–44.0) | 37.1 (37.1–37.1) | 20.1 (20.0–20.3) | 5.09 |
| `dict.int.insert` | 12.5 (12.5–12.6) | 9.57 (9.57–9.58) | 4.14 (4.11–4.21) | 2.12 |
| `hashset.int.contains` | 11.8 (11.8–11.9) | 8.53 (8.53–8.53) | 1.97 (1.97–1.99) | 1.38 |
| `list.int64.contains` | 19.6 (19.2–19.9) | 12.8 (12.8–12.8) | 5.22 (5.15–5.24) | 1.98 |
| `list.string16.contains` | 254 (254–255) | 210 (208–210) | 123 (123–126) | 9.93 |
| `list.struct32.contains` | 22.2 (22.2–22.3) | 19.1 (19.1–19.1) | 8.94 (8.91–8.99) | 5.02 |
| `sort.int1000` | 131562 (131552–131623) | 130303 (130256–130362) | 93025 (92904–93151) | 3166 |
| `sort.string256.ordinal` | 48138 (48099–48148) | 48213 (48176–48237) | 23772 (23701–23805) | 4175 |
| `sort.class256.comparison` | 26184 (26181–26199) | 25800 (25772–25827) | 18727 (18712–18730) | 5158 |
| `sort.class256.icomparable` | 26293 (26279–26318) | 25956 (25922–25987) | 19208 (19174–19212) | 2452 |
| `cast.isinst.class` | 5.59 (5.59–5.59) | 5.60 (5.59–5.61) | 1.30 (1.29–1.30) | 1.12 |
| `cast.isinst.interface` | 5.91 (5.91–5.92) | 5.92 (5.92–5.92) | 1.75 (1.74–1.76) | 1.65 |
| `cast.castclass.class` | 10.1 (10.1–10.1) | 10.1 (10.1–10.1) | 1.30 (1.29–1.30) | 0.93 |
| `cast.array_store` | 12.7 (12.7–12.7) | 12.7 (12.7–12.7) | 2.80 (2.80–2.81) | 2.62 |
| `generic.static.shared` | 7.41 (7.41–7.41) | 4.12 (4.12–4.12) | 1.05 (1.04–1.06) | 1.65 |
| `generic.comparer.shared` | 10.3 (10.3–10.4) | 6.32 (6.20–6.33) | 1.49 (1.48–1.49) | 2.30 |
| `generic.virtual` | 8.61 (8.61–8.62) | 8.62 (8.62–8.62) | 5.50 (5.49–5.50) | 2.34 |
| `alloc.object24` | 12.4 (12.4–12.4) | 12.5 (12.5–12.5) | 8.03 (8.00–8.13) | 3.40 |
| `alloc.bytes64` | 15.0 (14.9–15.0) | 15.0 (14.9–15.0) | 10.2 (10.2–10.3) | 4.18 |
| `alloc.list16` | 31.5 (31.5–31.6) | 31.0 (31.0–31.2) | 25.1 (25.1–25.5) | 14.1 |
| `string.gethashcode64` | 39.0 (39.0–39.0) | 35.6 (35.6–35.6) | 27.7 (27.7–27.8) | 27.2 |
| `string.indexof.ordinal4k` | 281 (281–281) | 268 (268–268) | 253 (253–253) | 99.2 |
| `utf8.encode.ascii4k` | 118 (118–118) | 109 (109–109) | 102 (102–103) | 37.6 |
| `utf8.decode.ascii4k` | 118 (118–118) | 109 (109–109) | 101 (101–101) | 30.9 |
| `linq.where_sum256` | 4876 (4874–4878) | 4853 (4852–4854) | 3298 (3297–3299) | 234 |
| `lock.uncontended` | 38.3 (38.3–38.3) | 31.4 (31.4–31.5) | 14.4 (14.4–14.5) | 11.1 |
| `eh.throw_catch` | 549 (549–549) | 536 (535–537) | 510 (510–512) | 608 |

Of the other 13 benchmarks, static access, sealed calls, inline casts and unboxing, `Interlocked.Add` and non-ASCII UTF-8 encoding are within ±1% of before, apart from those below 0.4 ns flipping between two values from boot to boot (§9); `span.indexof.byte4k` and `span.indexofany.char4k` are 8–9% faster (not analysed); `span.sequenceequal4k` varied between 64 and 78 ns across all boots, as in §8 and §9. The checksums were equal in every run.

- **Two steps, both needed.** Calling the precode directly (`call rel32`, then its `jmp [cell]`) halves a direct call already: an indirect jump through memory costs here what one through a register does (3.5 ns), half a `call [cell]` (`bench.branches`). Rebinding the precode removes that jump as well and is what moves the indirect calls, which reached the precode's `jmp [cell]` after their own indirect branch.
- **Helpers in the app CoreLib** gain most: casts are within 1.06–1.4 times of stock (were 3.6–11), as `TypeCast` reaches its own callees directly now.
- **What is left, against stock:**
  - **Every indirect call is still one `call [memory]`** (vtable slot, delegate's function pointer, dispatch cell): 6.8 ns on this host where a `call` through a register costs 3.5 ns (T19). That is most of what remains of virtual, interface and delegate calls (7–9 ns), and through `Comparison<T>` of `sort.int1000` (29 times stock) and LINQ (14 times). Tech-Debt E34 records a JIT-side option; PGO's guarded devirtualisation (S5) removes the indirect call where a type dominates, which is what stock does to get 0.2–0.3 ns.
  - `dict.string.lookup` and `list.string16.contains` are interface calls into the string comparer per element (§9).
  - Allocation (R33) and the ISA (S3) are unchanged by E30, apart from the calls on their paths.

### Workloads (no regressions)

| | before | E30 |
|---|---|---|
| Roslyn, `ee.csc_compiles_and_runs` (fresh disk) | test 4.30 s (4.28–4.30), compile 3.91 s (3.89–3.91) | test 4.23 s (4.22–4.25), compile 3.85 s (3.84–3.87) |
| Unloading Roslyn's context | 1.41 s (1.40–1.42) | 1.43 s (1.42–1.43) |
| 2-runtime/common/tests/apps/Primes, sequential / `Parallel.For` | 994 ms (992–997) / 308 ms (306–328) | 949 ms (948–953) / 298 ms (273–340) |
| `schedbench primes`, one thread per CPU | 251 ms (251–252) | 240 ms (239–241) |
| `schedbench alloc 512`, sequential / parallel (9 runs) | 132 ms (127–143) / 48 ms (46–55) | 129 ms (125–142) / 50 ms (44–57) |
| HTTP, eight connections (boot image / warm / cold) | 17,033 (16,967–17,088) / 17,036 (16,959–17,221) / 17,099 (17,028–17,219) requests/s | 17,143 (17,105–17,223) / 17,244 (16,970–17,301) / 17,138 (16,748–17,405) requests/s |
| HTTP, one at a time, median (boot image / warm) | 0.17 ms (0.16–0.17) / 0.14 ms (0.11–0.21) | 0.17 ms (0.16–0.18) / 0.11 ms (0.11–0.14) |
| `Shell ready` after kernel entry: cold / boot image / warm | 702 (694–703) / 489 (487–495) / 445 (439–446) ms | 686 (685–690) / 484 (484–497) / 433 (431–434) ms |
| First HTTP request: cold / boot image / warm | 415 (412–416) / 381 (376–407) / 171 (170–172) ms | 413 (409–413) / 380 (369–402) / 169 (168–170) ms |
| `net bench` (boot image): TCP via the host, TCP / UDP round trip | 96.9 MiB/s (95.9–100.0), 71 / 75 µs | 104.7 MiB/s (104.1–105.1), 70 / 72 µs |

Primes' inner loop calls a method that is not inlined, so it is 4.5% faster sequentially and 4.4% with a thread per CPU; Roslyn compiles 1.5% faster. The rest is within noise, the HTTP client being the limit there (§8). Unloading Roslyn's context is 1.4% slower by median, with ranges that touch.

### Tests

- New in-kernel tests (`BindingTests.cs`, against `Binding` in objects.dll and its copy in derived.dll, every callee loop-free and not inlined, so each starts at tier 0):
  - `ee.binding_tier_up`, in the shared context: direct, virtual, interface (on a class and a boxed struct, through its unboxing stub), delegate (static, instance, `ldvirtftn`) and function-pointer calls give the same sum at tier 0 and once every callee tiered up and its precode was rebound; delegates and a function pointer made at tier 0 equal ones made after, are removed from a combination by them, and name their methods; the calls give the same sum again after collections that free the replaced tier-0 code.
  - `ee.binding_unload`: the same in three app contexts in turn, each unloaded and reclaimed after its precodes were rebound, the next one reusing the freed memory.
  - Both run in `dotnet build -t:GcStress` too.
- `bench.branches` also measures a direct call to a precode-shaped stub, through its cell and rebound.
- `dotnet build -t:Check` passes on its second run: unit (140), the in-kernel suites under BIOS and UEFI (158 each, the two new ones included), the system, GPU and UEFI system tests. The first stopped in `test-uefi` with "managed heap exhausted" in `ee.csi_runs_lines` right after `ee.csc_compiles_and_runs` (Tech-Debt T15's signature; its BIOS half had passed).
- `dotnet build -t:Matrix` passes on its second run. The first stopped the same way (T15, UEFI, `ee.csi_runs_lines`). The rerun passed all of it: UEFI (158), the UEFI system test, `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 CPUs (158 each) and `dotnet build -t:GcStress` (57). Roslyn alone leaves 108 MiB live before and after E30 (the `csc` runs above), so T15 is not made worse by it.
- `dotnet build -t:VenusTest` passes: every harness scene against its reference image, every measurement within its baseline, the suites under virtio-gpu-gl (158); QEMU's known crash at exit (T14) followed.

### Next

E30 is closed: what is left of call costs is one indirect call through memory per virtual, interface or delegate call (Tech-Debt E34) and what devirtualisation cannot reach without profile data (S5). The order of §8 continues: the pool's spinning and parking (R35), R33 and R34, then S4, S3 and S5.

## 11. Memory and allocation: T15, R33, R34

Item 4 of §8's order, with Tech-Debt T15 first: it had stopped almost every `dotnet build -t:Check` and `dotnet build -t:Matrix` under UEFI.

### T15: "managed heap exhausted" after Roslyn

**Cause.** Measured with a dump of the GC's region allocator, commit accounting and generations at the failure, and a census of live objects by type (both temporary). Four things add up, the first the largest:

1. **The GC wasted its range in regions.** The range the GC places regions in is the heap itself (D37), 240 MiB under UEFI, while upstream sizes its 4 MiB regions for a range at least twice the memory it may use. Each generation keeps at least one region, and LOH and POH a 32 MiB large region each: POH held 59 KiB in its 32 MiB. A free basic region backs a large one only once the GC has returned it to the range, which a workstation GC does gradually. At the failure the range was used up to 212 of 240 MiB, 32 MiB of it in free basic regions, the 28 MiB tail too small for a large region, and an 8.5 MiB array failed with "no LOH space" (the GC's `oom_loh`).
2. **csc's context was still loaded when csi started.** csc keeps its 191 reference images (60 MiB of LOH arrays) to the end. Its context needed four full collections to go: the first while the code cache exported it, then one for each layer of finalizable objects of its types (a `WeakReference<IAssemblySymbolInternal>`, a `ConditionalWeakTable` container), which keep the context until their finalizers ran. The host spaced those collections 100, 200 and 400 ms apart, so csc's memory went 1.1–1.2 s after it ended, while csi, started 0.1 s after, read its own 60 MiB of references at once.
3. **Each Roslyn leaves type-system records behind (Tech-Debt E23).** A census after full collections: 24.6 MiB live before csc, 54.7 MiB once csc's context was reclaimed, 70.0 MiB once csi's was too. The rest is ILC's records of the contexts' types and methods (signatures, methods on instantiated types, instantiation arrays, Ecma methods, fields and types) and tables grown for them. So the suites carry 45 MiB more live data after Roslyn than before.
4. **UEFI has 49 MiB less free memory at boot** (462 against 511 MiB; OVMF keeps the rest), so its heap is 240 MiB against BIOS's 280 MiB. That is why the failures were under UEFI. The reserve's 3/8 is not the cause: at its fullest it had 10–19 MiB of 139 MiB free under UEFI (48 of 164 MiB under BIOS), when csc's and csi's contexts overlap (30 MiB native and 7 MiB code each).

**Fix (OS-Plan D56).**
- **Regions sized from the heap:** a 256th of it, 1 to 4 MiB, so 1 MiB (8 MiB large regions) at 512 MiB of RAM. The regions' floor drops from 76 to 19 MiB, and after csc the range is used up to 177–188 MiB instead of 208–212 MiB.
- **The host collects an ended app three times at once** before backing off. csc's context is now collected 0.4 s after csc ends, against 1.2 s.
- **A refused allocation waits for unloading contexts.** If the GC refuses an allocation while a context is unloading, and the thread may block (interrupts were on, no kernel lock or spinlock), the kernel runs up to three more full collections, each after the finalizers the previous one queued, before it counts the heap as exhausted. With the heap cut to 148 MiB, csi's 19.9 MiB array waited through two collections and was then allocated. The wait is bounded (1 s per round), since a finalizer may be waiting for the allocating thread.
- **Diagnostics stay.** A refused allocation logs the GC's reason, the size asked for, heap and committed bytes (`os.net: GC: out of memory (no LOH space) allocating ...`). `mem` and the suites' `[test] memory` line report the reserve's fullest point since boot (R31).
- **Not done:**
  - giving test guests more RAM: the workload fits in 512 MiB;
  - shrinking the reserve: it is nearly full at the same moment;
  - E23: purging ILC's records needs every writer of the type system stopped, or a type gets two identities; it stays a debt item, now measured and retagged Any.

**What is left (Tech-Debt R36).** The range is still the heap. With the heap cut to 188 MiB (`gc.Reserve=199`), a suite fails with "no LOH space" for 8.5 MiB while 99 MiB of objects sit in 182 MiB committed, mostly free basic regions. Upstream gives a large-page heap a range twice its limit; doing that here means frames mapped on commit and returned on decommit, which D37 avoided.

**Evidence that it no longer reproduces.** Before the fix, the first UEFI suite run with the dump failed in `ee.csi_runs_lines` (8.5 MiB, "no LOH space"), as four of the five previous first runs of `dotnet build -t:Check` and `dotnet build -t:Matrix` had. After it, every full UEFI suite at the normal heap passed: five with the final build (`dotnet build -t:Check`'s, `dotnet build -t:Matrix`'s, three more `dotnet build -t:KernelUefi`) and five with parts of the fix or the dump. With smaller heaps (`gc.Reserve`) the margin shows:
- 208 MiB: one pass (final fix) and one failure (before the refused-allocation wait existed);
- 188 MiB and 168 MiB: failures with "no LOH space" after csc's context had gone, the range full of free basic regions (R36);
- `ee.csc_*` and `ee.csi_*` alone at 148 MiB: csi's 19.9 MiB array waited through two collections and was allocated; a later 1.2 MiB one failed with nothing left to wait for.

So the margin is a few tens of MiB, until R36 and E23 are done.

**Cost (no regression).** Host, guest and method as in §8–§10: KVM, 4 CPUs, 512 MiB, BIOS, three boots per configuration unless noted, median (min–max). The host was 0.3–1.1% busy over the 3 s before each run. "Before" is commit `8d48293`.

| | before | T15 |
|---|---|---|
| Roslyn, `ee.csc_compiles_and_runs`: test / compile / unload | 4.22 s (4.22–4.28) / 3.84 s (3.83–3.89) / 1.43 s (1.43–1.45) | 4.17 s (4.17–4.17) / 3.79 s (3.79–3.79) / 1.42 s (1.40–1.44) |
| `schedbench alloc 512`, sequential / parallel (15 runs) | 131 ms (125–142) / 47 ms (44–61) | 133 ms (126–140) / 53 ms (48–66) |
| `alloc.object24` / `alloc.bytes64` / `alloc.list16` | 8.01 / 10.2 / 25.2 ns | 7.82 / 9.68 / 24.7 ns |
| HTTP, eight connections (boot image / warm / cold) | 17,338 / 17,233 / 17,065 requests/s | 17,268 / 17,435 / 17,176 requests/s |
| `Shell ready` after kernel entry: cold / boot image / warm | 693 / 481 / 435 ms | 681 / 486 / 431 ms |
| First HTTP request: cold / boot image / warm | 409 / 400 / 169 ms | 405 / 383 / 166 ms |
| Unload reclaim per cycle (`ee.unload_reclaims`, `ee.isolated_reclaims`, BIOS) | GC live +96 KB, native +3.0 KB / GC live −249 KB | +95 KB, +2.8 KB / −248 KB |

- The parallel allocation's median rose 6 ms with ranges that overlap. On the T15 image alone, with the region size set on the command line and the three interleaved, 1, 2 and 4 MiB regions gave 53 (48–56), 51 (46–62) and 50 (43–60) ms: the region size is within noise there.
- The other microbenchmarks moved as they move between images (§9, §10): `list.int64.contains` and `list.struct32.contains` swapped the values they had before and after E30, and `span.indexofany.char4k` came up in its fast mode.
- `alloc.object24` in the default configuration and with `jitcache=off` now cost the same (7.82 against 7.81 ns), so S0's gap between them (19.7 against 12.6 ns) is gone. E30's baseline (S1's last image) had already measured 12.4 ns in the default configuration, with no change to allocation or the code cache since S0, so it was most likely layout of that one image, not something the cache does.

### R33: allocation fast path

**What was done (OS-Plan D57).**
- `RhpNewFast` and `RhpNewArrayFast` (also `RhpNewPtrArrayFast` and `RhNewString`) are in `1-boot/machine/boot/entry.S`, and JIT-compiled code, the kernel and both CoreLibs call them directly. Each reads the thread's allocation context with one `gs`-relative load, bumps it with interrupts on, writes the MethodTable (and length) beyond the context's pointer, and commits with one store of the new pointer.
- **Restartable, not interrupt-free.** `isr_common` checks, before it dispatches, whether the interrupted instruction lies between a fast path's first instruction and its commit, and if so moves it back to the first. A collection stops CPUs with an IPI, and the stopped thread restarts and rereads a context the GC may have retired. A preempted thread does the same when it runs again, on whatever CPU. Before the commit nothing the GC reads has changed, and after it the object is whole. Upstream reaches the same end by stopping threads only at safe points, which os.net does not have (R29); C36's barriers need the same kind of fix-up and can sit beside this one.
- **What goes to C#:** a full context, an array of 85,000 bytes or more, a length outside 0 to 2³¹−1, and GC stress (`gcstress=N`), whose countdown moved into the fast path, so `dotnet build -t:GcStress` runs it too. The C# path tries the bump again with interrupts off before the GC refills the context, as before.
- **Test `smp.allocations_restart_cleanly`:** one thread more than CPUs allocates objects, `int[]`, `byte[]` and strings without pause and checks each batch, while collections run every millisecond. It passes once 200 fast paths were restarted (counted in `isr_common`), or after 2 s. On 4 CPUs it reached 200 in 1.2 s, on 1 CPU in 1.1 s, and under GC stress it saw 21 in 2 s.

**Measured** (method as above; "before" is T15's commit, `68779f9`):

| | before | R33 | stock .NET (§8) |
|---|---|---|---|
| `alloc.object24` | 7.82 ns (7.81–7.88) | 3.59 ns (3.59–3.62) | 3.40 ns |
| `alloc.bytes64` | 9.68 ns (9.64–9.68) | 4.65 ns (4.63–4.65) | 4.18 ns |
| `alloc.list16` | 24.7 ns (24.7–24.7) | 16.7 ns (16.7–16.8) | 14.1 ns |
| `schedbench alloc 512`, sequential (9 runs) | 139 ms (126–140) | 51 ms (48–62) | 58 ms |
| `schedbench alloc 512`, parallel (9 runs) | 54 ms (48–66), 2.5x | 30 ms (26–38), 1.8x | 20–22 ms, 2.6–2.9x |
| Roslyn: test / compile / unload | 4.17 / 3.79 / 1.42 s | 4.15 s (4.14–4.20) / 3.78 s (3.77–3.82) / 1.41 s (1.40–1.43) | — |
| HTTP, eight connections (boot image / warm / cold) | 17,268 / 17,435 / 17,176 requests/s | 17,446 / 17,271 / 17,207 requests/s | — |
| `Shell ready`: cold / boot image / warm | 681 / 486 / 431 ms | 682 / 476 / 429 ms | — |
| First HTTP request: cold / boot image / warm | 405 / 383 / 166 ms | 402 / 394 / 164 ms | — |
| `net bench`, TCP via the host (boot image) | 102 MiB/s (99–102) | 103 MiB/s (99–104) | — |

- Allocation is now within 6–18% of stock in the microbenchmarks. The sequential benchmark beats stock's 58 ms, since its collections are cheap here: small heap, young objects.
- Parallel allocation is 1.8 times as fast in absolute terms, but scales less (1.8x against 2.5x): with the bump this cheap, the serial collections (R30) and the GC's refill lock take a larger share. Outside collections it scales 2.2x (2.2–2.6) against 2.8x.
- The other microbenchmarks are within ±3%, apart from `cast.array_store` (+6%) and `list.struct32.contains` (−5%), which move between images (§10).

**Tests.**
- `dotnet build -t:Matrix` passed on its first run: UEFI (159), the UEFI system test, `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 CPUs (159 each, 200 restarts in each), `dotnet build -t:GcStress` (58, 29 restarts).
- `dotnet build -t:Check` passed on its second run: unit (140), BIOS and UEFI suites (159 each), the system, GPU and UEFI system tests. The first failed in the GPU test's `gpu bench`: "one text row present" counted 800 B allocated over 200 presents where it counts 0. It did not recur in three `dotnet build -t:GpuTest` runs or in the rerun (Tech-Debt T21).

### R34: native heap and code heap

**Where the time was.** Timing the phases of `LoadContext.Reclaim` for csc's context (55,000 methods, 74,000 native blocks), it took 1.64 s:
- 0.59 s unregistering the context's unwind records (`FrameIterator.UnregisterDynamic`);
- 0.94 s freeing its native blocks;
- 0.07 s freeing its code.

Both of the first two are `NativeHeap.Free`, once per unwind record and once per block. Each free walked the address-ordered free list to its place, as each allocation walked it for a first fit, so the walks grew with the number of free blocks. That was E31's cost: the samples the symbolizer put in `Reclaim` were `NativeHeap.Free` inlined there.

**What was done (OS-Plan D58).**
- **`NativeHeap` is a two-level segregated fit (TLSF).** The 16-byte header now holds the block's size with a free bit and a previous-free bit, and the previous block's size while that one is free (a boundary tag), so a free block merges with both neighbours at once. Free blocks sit in doubly linked lists by size: 16 classes per power of two, 16-byte steps below 256 bytes. Two bitmaps find the first non-empty list that fits. Allocation takes the first block of the size's own list if it fits, else the next list up, and splits off the rest. The block at the end of the range is never free: freeing it moves the end back.
- **`CodeHeap.Free`** finds a range's place in its address-ordered list by binary search and moves the tail with one memmove. Allocation stays first fit (0.4–0.5% of busy samples).
- **Not done:** a per-CPU cache, or moving the native heap off the kernel lock (R27). Locks and spinning stayed at 2.3–3.1% of Roslyn's busy samples.
- **Test `memory.native_heap_reuses_and_merges`:** 600 blocks across the size classes freed in a scrambled order keep the others' contents and give every byte back; three freed neighbours merge into one block that a request of their total size gets.

**Measured** (method as above; "before" is R33's commit, `90242e7`):

| | before | R34 |
|---|---|---|
| Unloading Roslyn's context (`ee.csc_compiles_and_runs`) | 1.41 s (1.40–1.43) | 61 ms (59–61) |
| Roslyn: test / compile | 4.15 s (4.14–4.20) / 3.78 s (3.77–3.82) | 4.14 s (4.14–4.15) / 3.76 s (3.76–3.77) |
| Roslyn's busy samples (one profile each, `ee.csc_compiles_and_runs`) | 5,595: `NativeHeap.Allocate` 4.9%, `CodeHeap.Allocate` 1.2%, the reclaimer 14.0% | 4,517–4,863: 1.4–2.5%, 0.4–0.5%, 4.1–6.4% |
| `Shell ready`: cold / boot image / warm | 682 / 476 / 429 ms | 683 / 477 / 432 ms |
| First HTTP request: cold / boot image / warm | 402 / 394 / 164 ms | 394 / 362 (362–391) / 165 ms |
| HTTP, eight connections (boot image / warm / cold) | 17,446 / 17,271 / 17,207 requests/s | 17,291 / 17,348 / 17,103 requests/s |
| `schedbench alloc 512`, sequential / parallel | 51 / 30 ms | 50 / 29 ms |
| `net bench`, TCP via the host (boot image) | 103 MiB/s | 102 MiB/s |
| Reserve at its fullest in the BIOS suite | 48 MiB free | 48 MiB free |

- All 49 microbenchmarks are within ±3%.
- What is left of an unload is the type system's and the engine's tables (`Forget`, 20–40 ms) and the code heap's frees (40 ms for 55,000 ranges, each filled with `int3`).
- The context's unwind records are freed one by one under the kernel lock; that no longer shows.

**Tests.**
- `dotnet build -t:Check` and `dotnet build -t:Matrix` passed on their first runs: unit (140), BIOS and UEFI suites (160 each), the system, GPU and UEFI system tests, `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 CPUs (160 each) and `dotnet build -t:GcStress` (58).
- Unload reclaim per cycle as before: `ee.unload_reclaims` GC live +95 KB, native +3.0 KB, code 0; `ee.isolated_reclaims` −248 KB GC live, 666 ms per run.
- One earlier BIOS suite measured `ee.isolated_reclaims` before the last isolated universe of the test (`hello`) was reclaimed, so its per-cycle figures looked worse (−162 against −248 KB). That is a race in what the test measures, not in what is reclaimed: two reruns gave −182 KB from a different start, with every heap back at its base.

### After the three items

- `dotnet build -t:VenusTest` passed on its second run: every harness scene against its reference image, every measurement within its baseline (13), the suites under virtio-gpu-gl (160), then QEMU's known crash at exit (T14). The first run failed in `gpu wait-mode 20` when a host Mesa warning on QEMU's stderr split the step's marker in the harness's merged stream (Tech-Debt T22).
- New debt: R36 (the GC's range is the heap), T21 (one-off allocation count in `gpu bench`), T22 (the Venus harness's merged stream). E23 is retagged Any with its Roslyn numbers; E31 and T15 are closed.
- **Next**, by §8's order: the pool's spinning and parking (R35), then S4 (the fixed cost of each collection, which now weighs more in parallel allocation), S3 and S5. On memory: R36 and E23, which together decide how much headroom the 512 MiB guests keep.

## 12. S3 result

S3 is done, with AVX-512: JIT-compiled code is given the highest x86-64 level whose state the kernel saves, v4 on the S0 host (OS-Plan D59). The vectorised span, string and UTF-8 paths are 2.2–4.7 times as fast and at stock .NET's numbers; `List<long>.Contains` is 1.3 times as fast. Nothing else moved beyond noise, and an interrupt costs what it did unless it lands in vector code, where it costs 4 ns more.

### What was done

- **Extended state** (`Arch/X64/ExtendedState.cs`, `isr_common` in `1-boot/machine/boot/entry.S`):
  - XCR0 enables the AVX state when the CPU has v3's instructions (AVX, AVX2, BMI1/2, F16C, FMA, LZCNT, MOVBE: the groups upstream's `minipal_getcpufeatures` requires) and leaf 0xD lists the state; the opmask and ZMM state likewise for v4 (AVX-512 F, BW, CD, DQ, VL). Application processors enable the same XCR0.
  - The save area is sized from CPUID leaf 0xD for exactly what XCR0 enables: 2,432 bytes compacted at v4 (2,688 standard), 832 at v3, 576 at v2.
  - Interrupt entry saves with XSAVEC when the CPU has it, XSAVE otherwise, 64-byte aligned on the interrupted thread's stack, and restores with XRSTOR. XSAVEC skips components in their initial state, so an interrupt of code whose upper halves are clean writes what v2 wrote. XSAVEOPT is not used: its modified optimization may skip a component unchanged since the last XRSTOR from the same address, and this area is stack that other frames reuse in between.
- **Every save path.** Interrupt entry is the only one. Every interrupt and exception (timer preemption, the collection's stop IPI, wake-up and TLB IPIs, device interrupts, page faults on the #PF stack, NMI and #MC on theirs, nested interrupts) saves the whole enabled state on the stack it runs on and restores it on the way out, so the state survives nesting, a switch inside the handler and resuming on another CPU. A switch at a call (`osnet_switch_context`: blocking, yielding, a new thread's first switch) saves none, because the SysV ABI makes every vector and opmask register caller-saved. The kernel's own code is v2 and touches only XMM registers, inside handlers whose entry saved the thread's state. The allocation fast paths (R33) use no vector registers; the GC runs with interrupts off and has no vectorised sort compiled in.
- **Upper-state hygiene.**
  - Interrupt entry issues VZEROUPPER after the save when AVX state is on, so the handlers' legacy-SSE code never runs after dirty upper halves; the restore brings them back.
  - The switch clears the vector registers whole (VZEROALL, then ZMM16–31 at v4) where it cleared XMM0–15, for the conservative collector's sake as before (P6).
  - Zen 5 has no AVX-SSE transition penalty, so neither is measurable on this host. JIT-compiled code still calls the kernel's legacy-SSE `memmove` and `memset` with whatever upper state it has; RyuJIT emits VZEROUPPER only in prologs and epilogs of methods with 256-bit code and before P/Invokes (Tech-Debt R37).
- **The JIT's ISA** (`JitHost.InstructionSets`): AVX and AVX2 at v3; AVX512, plus AVX512v2 and AVX512v3 where the CPU has IFMA/VBMI and BITALG/VBMI2/VNNI/VPOPCNTDQ, at v4, as upstream CoreCLR passes them.
  - The Vector128 flag passed before is dropped. RyuJIT takes such a flag as a preferred vector width of 128 bits, which would have kept Vector256 and Vector512 unaccelerated whatever else it was given; without one it derives them from AVX and AVX512.
  - Vector&lt;T&gt; stays 16 bytes (VectorT128): the app type system lays it out at 16 bytes. Stock .NET makes it 32 bytes on AVX2 hardware (Tech-Debt E35).
  - The code cache's ISA fingerprint hashes these flags, so an image trained at another level or on another CPU is refused whole ("made for another instruction set"). A boot with `isa=` below the training boot's level therefore starts cold (Tech-Debt E37).
- **Switch and default** (§7, D59): `isa=v2`, `isa=v3` or `isa=v4` on the kernel command line caps the level; without one it is the highest the CPU allows. The boot log's `cpu:` line reports the save area, the level and XCR0 (`extended-state=2432 B compacted, isa=v4 of v4, xcr0=0x...e7`).
- **Tooling:** `bench.interrupts` (a million breakpoints to a handler that returns at once, clean and then with every register of the enabled width dirty), `bench.pingpong` (2-runtime/threading/tests/apps/SchedBench's new `pingpong`: two threads wake each other through a pair of events).

### Why AVX-512 is on by default

v3 against v4 on the same image (below): v4 is faster on five of the six vector benchmarks, 1.2–1.8 times, and slower on one, `span.indexofany.char4k` (67 against 48 ns), as stock .NET's AVX-512 path is (66.7 ns). The cost is 4 ns on an interrupt that lands in code with dirty ZMM state, and nothing on any workload. The risk, state the stress test checks, is the same machinery as for AVX. Zen 5 executes 512-bit operations on full-width units. CPUs that lower their clock under 512-bit code (Skylake-SP to Cannon Lake) would want `isa=v3`, which upstream approximates by defaulting `PreferredVectorBitWidth` to 256 on them; os.net does not detect them.

### TCG

TCG (QEMU's `-cpu max`, one boot each, not KVM) implements AVX2 and not AVX-512 or XSAVEC, so the default there is v3 with XSAVE. Its AVX2 code was faster than its SSE code on all seven vector benchmarks run: `span.indexof.byte4k` 1,472 against 2,411 ns, `string.indexof.ordinal4k` 6,165 against 10,472 ns, `utf8.encode.ascii4k` 3,285 against 3,594 ns, `utf8.decode.ascii4k` 2,204 against 4,332 ns, with equal checksums. So AVX stays on under TCG too, and §7's decision needs no hypervisor check.

### Method

Host, guest and method as in §8–§11: Ryzen 7 9700X, KVM, 4 CPUs, 512 MiB, BIOS; three boots per configuration (six for Roslyn, interleaved), each cell the median with (min–max) across boots. The host was 0.3–0.9% busy over the 3 s before each run. "Before" is commit `b61bb92` (the tooling alone, on `18f6972`); v2, v3 and v4 are S3's image (`8539abe`) booted with `isa=v2`, `isa=v3` and by default. A capped boot refuses the boot image's code cache, which was trained at v4, so v2 and v3 compile their CoreLib code in the boot; the microbenchmarks are timed after warm-up and do not see that. One baseline `net bench` boot hung with every CPU idle (Tech-Debt T20) and was rerun.

### Microbenchmarks (ns per operation)

| benchmark | before | v2 | v3 | v4 (default) | stock .NET | stock, EnableAVX=0 |
|---|---:|---:|---:|---:|---:|---:|
| `span.indexof.byte4k` | 68.4 (67.4–69.2) | 69.2 (67.6–69.7) | 25.4 (25.3–26.6) | 14.5 (14.4–19.4) | 16.0 | 70.9 |
| `span.indexofany.char4k` | 195 (102–195) | 102 (102–102) | 48.0 (47.9–48.0) | 67.0 (59.0–67.0) | 66.7 | 116 |
| `span.sequenceequal4k` | 72.0 (71.7–73.1) | 71.4 (64.2–72.7) | 29.5 (29.5–29.6) | 23.9 (23.9–24.0) | 23.8 | 112 |
| `string.indexof.ordinal4k` | 253 (253–254) | 299 (254–301) | 158 (146–158) | 115 (115–116) | 99.2 | 207 |
| `utf8.encode.ascii4k` | 103 (102–104) | 103 (101–103) | 51.0 (50.8–51.2) | 37.3 (36.8–38.4) | 37.6 | 101 |
| `utf8.decode.ascii4k` | 101 (100–101) | 105 (101–106) | 49.7 (49.6–49.8) | 32.1 (31.1–32.6) | 30.9 | 99.2 |
| `utf8.encode.mixed4k` | 1790 (1783–1791) | 1793 (1785–1797) | 1768 (1766–1775) | 1767 (1766–1770) | 1603 | 1548 |
| `list.int64.contains` | 4.22 (4.22–4.23) | 5.23 (5.21–5.27) | 3.47 (3.29–3.47) | 3.30 (3.23–3.32) | 1.98 | 3.65 |
| `list.struct32.contains` | 11.6 (11.6–11.7) | 12.5 (12.4–12.5) | 9.51 (9.09–12.9) | 9.48 (9.20–12.2) | 5.02 | 5.21 |
| `string.gethashcode64` | 27.7 (27.7–27.8) | 27.7 (27.7–27.7) | 27.7 (27.7–27.7) | 27.7 (27.7–27.8) | 27.2 | 27.1 |

- **Checksums** were equal in every run of every configuration, all 49 benchmarks: v2, v3 and v4 compute the same results (§6). `ee.vectorized_bcl_matches_scalar` checks the same paths against scalar loops at every length to 200 bytes in the suites.
- `span.indexofany.char4k` was bimodal before S3 (§8); it is not at any level now. `string.indexof.ordinal4k` at v2 was 254 ns in one boot and 299–301 in two.
- String hashing (Marvin) is scalar; `list.string16.contains` compares 32-byte strings through calls (§10), 124 → 128 ns at v4 and 124 at v3.
- **The other 39 benchmarks** do not move with the level. At v4, 32 are within ±5% of before; `dict.int.lookup` (+5.8%), `dict.int.insert` (+5.4%) and `cast.isinst.class` (+5.1%) are slower, `cast.castclass.class` (−7.8%) and `cast.array_store` (−6.8%) faster, and two below 0.4 ns flip between two values as in §9. The same benchmarks move as much or more at v2 and v3 on the same image (casts −12% to +10%, `dict.int.lookup` +9%), so they are the image's layout (§9–§11), not the ISA. Calls, sorting, LINQ, locks, exceptions and allocation are unchanged.

### Interrupts and switches

| | before | v2 | v3 | v4 (default) |
|---|---|---|---|---|
| Interrupt round trip, clean state (`bench.interrupts`, ns) | 166 (166–167) | 163 (163–165) | 161 (160–161) | 166 (166–167) |
| Interrupt round trip, every register of the width dirty | — | — | 161 (160–161), YMM | 170 (170–171), ZMM and opmask |
| Ping-pong round trip, two wake-ups and switches (`bench.pingpong`, µs) | 37.9 (37.4–38.1) | 37.8 (37.3–38.1) | 36.2 (36.1–36.4) | 36.3 (36.0–36.7) |
| `schedbench blocking`: queued work's start with every worker blocked | 0 ms in all four ways | — | — | 0 ms in all four ways |

- XSAVEC makes the save area's size irrelevant while the upper state is clean: v4's clean round trip equals v2's XSAVE of 576 bytes before. Saving and restoring 2.2 KiB of dirty ZMM and opmask state adds 4 ns.
- A switch at a call saves nothing at any level. The ping-pong is 18 µs per wake-up, nearly all of it an idle CPU's HLT exit and IPI under KVM; S3 left it within 5%, faster if anything.

### Workloads (no regressions)

| | before | S3 (v4) |
|---|---|---|
| Roslyn, `ee.csc_compiles_and_runs` (6 boots each, interleaved): test / compile / unload | 4.14 s (4.13–4.15) / 3.76 s (3.75–3.77) / 61 ms (59–62) | 4.15 s (4.14–4.24) / 3.77 s (3.76–3.84) / 58 ms (50–61) |
| 2-runtime/common/tests/apps/Primes, sequential / `Parallel.For` | 951 ms (949–953) / 306 ms (296–318) | 949 ms (948–952) / 297 ms (249–312) |
| `schedbench primes`, one thread per CPU | 240 ms (240–246) | 240 ms (240–248) |
| `schedbench alloc 512`, sequential / parallel (9 runs) | 63 ms (51–76) / 31 ms (27–54) | 50 ms (49–63) / 30 ms (25–42) |
| HTTP, eight connections (boot image / warm / cold) | 17,094 / 17,219 / 17,185 requests/s | 17,265 / 17,354 / 17,301 requests/s |
| HTTP, one at a time, median (boot image / warm) | 0.16 / 0.16 ms | 0.18 / 0.11 ms |
| `Shell ready` after kernel entry: cold / boot image / warm | 675 (670–682) / 477 (468–499) / 431 (421–434) ms | 682 (680–689) / 476 (475–497) / 424 (422–433) ms |
| First HTTP request: cold / boot image / warm | 396 (393–398) / 366 (327–392) / 165 (164–376) ms | 397 (396–399) / 363 (328–370) / 165 (165–166) ms |
| `net bench`, TCP via the host (boot image), TCP / UDP round trip | 107 MiB/s (103–112), 70 / 72 µs | 105 MiB/s (103–111), 67 / 70 µs |

- Roslyn's first three boots each read 4.13–4.14 s before and 4.14–4.17 s after; the next three, interleaved, 4.14–4.15 s and 4.14–4.24 s, the one 4.24 s an outlier in a run that was otherwise the same. The medians differ by 0.2%.
- Cold boot (`jitcache=off`) reached the shell 7 ms later by median (1%), with ranges that do not overlap: more JIT work for code with 512-, 256- and 128-bit paths is plausible and small. The boot image's and warm starts are unchanged.
- The allocation benchmark's sequential run is bimodal from boot to boot in both images (§11).

### Tests

- **`smp.vector_state_survives_preemption`** (new, in the SMP and GC stress suites): 2n+1 threads on n CPUs each hold values of their own in every register of the enabled state (ZMM0–31 and k0–7 at v4) for about 40 µs at a time and check them after every hold, while the timer preempts them, the test thread collects every 5 ms (each collection stops every CPU by IPI), and the holders sleep every 16 holds so idle CPUs take preempted holders from others. A hold that ends on another CPU than it started on was interrupted, switched out and resumed there; the test runs until 20 such holds or 3 s. With the save cut back to x87 and SSE as a negative control, this test and `interrupts.extended_state_preserved` both failed (852,728 and 232 corrupted words).
  - Results in `dotnet build -t:Matrix` (all at v4, ZMM and opmask): 1 CPU, 21,944 holds on 3 threads (none can move); 2 CPUs, 40,998 holds, 680 moved; 4 CPUs, 81,286 holds, 1,504 moved; 8 CPUs, 159,671 holds on 17 threads, 1,861 moved; GC stress (4 CPUs, a collection every 2,000 allocations), 80,287 holds, 1,489 moved. About 200 collections ran in each, 3,100–22,400 context switches, and no word changed in any run, nor in `dotnet build -t:Check`'s BIOS and UEFI suites or the earlier runs at v2 and v3.
- **`interrupts.extended_state_preserved`** now loads every register of the width and its breakpoint handler sets them all to ones before its floating-point work.
- **`ee.vector_isa_matches_saved_state`**: JIT-compiled code reports exactly the widths whose state is saved (Vector128/256/512, AVX2, AVX-512F) and Vector&lt;T&gt; at 16 bytes, at v2, v3 and v4; explicit 256- and 512-bit arithmetic is right lane by lane.
- **`ee.vectorized_bcl_matches_scalar`**: span `IndexOf`, `LastIndexOf`, `IndexOfAny`, `IndexOfAnyExcept`, `Count`, `SequenceEqual`, `SequenceCompareTo`, `Array.IndexOf`, ordinal `string.IndexOf`, UTF-8 transcoding, `ToUpperInvariant` and `Ascii.IsValid` against scalar loops, at every length from 0 to 200 and every position of the sought value; passed at v2, v3 and v4.
- **Gates**, each on its first run: `dotnet build -t:Check` (unit 140, BIOS and UEFI suites 163 each, the system, GPU and UEFI system tests), `dotnet build -t:Matrix` (UEFI 163, the UEFI system test, `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 CPUs 163 each, `dotnet build -t:GcStress` 59) and `dotnet build -t:VenusTest` (all twelve harness captures match their references, all thirteen measurements within the baseline, the suites under virtio-gpu-gl 163, then QEMU's known crash at exit, Tech-Debt T14). T15 did not recur; T21 and T22 did not appear.

### Next

- New debt: E35 (Vector&lt;T&gt; stays 16 bytes), E36 (AES, GFNI, SHA and the other non-AVX sets are not passed), E37 (a boot image's cache is refused at another level), R37 (VZEROUPPER before the kernel's legacy-SSE helpers, unmeasured on Intel). T20 recurred once, on the baseline image.
- By §8's order: the pool's spinning and parking (R35), S4 and S5.

## 13. R35 result: the pool's wake path (with T13, T20)

Item 3 of §8's order. HTTP against 4-apps/web/Web now serves 25% more requests per second at 18% less host CPU per request, with p50 and p99 lower at every load measured; a thread wake-up round trip takes 21 µs instead of 37. On the way, the lost wake-up behind Tech-Debt T13 and T20 was found and fixed, and a crash in runtime-async methods that only a faster client exposed.

### Diagnostics first: the NMI hang dump

- Every CPU now has an NMI handler (`Diagnostics/ThreadDump.cs`). On QEMU's monitor `nmi` each CPU records its interrupted frame and its local APIC (in-service and requested vectors, timer count, TPR); the first to arrive prints them, the scheduler's state (idle mask, each CPU's run queues, timer and timed waits) and the pool's (parked workers, wake tokens, blocked count), then every thread's role, state, wait state and raw stack. It reads without locks while the other CPUs wait in their handlers, so it works when no thread can run. It flags timed waits missing from their CPU's list (`LOST`) and ones overdue by more than a second (`OVERDUE`), then asks for the usual dump by a self-IPI, which names JIT-compiled frames if threads still run.
- QEMU delivers its monitor NMI under KVM only through LINT1, now an unmasked NMI input on every CPU. `dotnet run --project common/tools/qemu` gives test runs a monitor socket and sends the NMI when a run times out (then waits 10 s for the dump); `common/tests/system` sends it after a failed or hung step, instead of the Ctrl+\\ that printed nothing in T20.

### The lost wake-up (Tech-Debt T13, T20)

**Cause.** The timer interrupt unlinked due timed waits from its CPU's list and chained them through `NextSleeper`, then dropped the timer lock and claimed each (the wake and the timeout race for `WaitState`) while walking the chain. A wake on another CPU could win that race for a thread still in the chain and run it at once on an idle CPU; the thread's next timed wait relinked `NextSleeper` into another CPU's list. The interrupt then followed that link: it timed out threads early, and its `NextSleeper = null` cut the other list short, so the waits behind the cut never timed out (every CPU idle, nothing progressing: T20, and T13's `Task.Delay` and one-shot `Timer` that never fired), or it closed a loop that left a CPU spinning in `AddSleeper`.

**Evidence.** `smp.timed_waits_race_wakes` (new, in the SMP and GC stress suites) makes wakes race timeouts: four waiters per CPU wait 1 ms at a time on events that setters on other CPUs set at random, spinners keep some CPUs busy; no wait may end early, and every waiter must time out and leave once the setters stop.

| | boots | failed | how |
|---|---:|---:|---|
| before the fix, 4 CPUs | 7 | 1 | hang: CPU 3 looping in a timer list that held one thread 60 times (NMI dump) |
| before the fix, 8 CPUs | 7 | 4 | 2 hangs (`LOST` timed waits, a looping list), 2 failed assertions (which one was not kept) |
| before the fix, 50 µs inserted between due waits (diagnosis only) | 2 | 2 | hangs; the dump showed the test thread's `Sleep(2000)` `LOST` |
| after the fix, 4 and 8 CPUs | 14 | 0 | |
| after the fix, 50 µs inserted, 2, 4 and 8 CPUs | 5 | 0 | |

**Fix.** The interrupt claims each due wait before it drops the lock and chains only the ones it claimed; a claimed thread cannot run until the timeout makes it ready, so its links stay the interrupt's.

**Not shown.** No system-level hang was reproduced, before or after, in the roughly 60 system-test boots of this work; T20 stays open to watch, with the NMI dump in place. Two details are not explained by the race: Ctrl+\\ printed nothing in the first T20 (the dump thread's wait was untimed), and GPU-Plan V5's dump showed no pool worker at all (all retired is consistent with a presenter waiting on a timer that never fired, but not proven).

### A crash a faster client exposed: runtime-async and tier-0 reclaim

With the new load generator, 4-apps/web/Web panicked on every run (#GP in `AsyncHelpers.DispatchContinuations` reading int3 filler), on the commit before this work too. A runtime-async method's continuation points at resume data in the code version that suspended it, and the resumption stub calls the method through its precode. When such a method tiered up with a continuation pending, the tier-0 code was freed once no stack held it (OS-Plan D42), and the continuation read the freed data; with the tier-0 code kept, tier-1 code would have resumed a tier-0 continuation, whose layout and state numbering differ. Methods of the async calling convention are now compiled optimized from the start (OS-Plan D61). The cost, three boots each of the commits before and after (`7a7b427`, `000eae6`): the first HTTP request 382 (381–406) → 417 (392–417) ms, since 4-apps/web/Web's async methods compile optimized cold; `Shell ready` 459 (456–465) → 455 (454–458) ms and Roslyn 4.47 s (4.47–4.47) → 4.47 s (4.47–4.49) unchanged.

### Load generator

`3-system/io/network/tools/HttpLoad` (`http-load`, stock .NET on the development machine, no packages): raw keep-alive sockets, a thread per connection, latency percentiles from every request after a warm-up, either a closed loop or a fixed offered rate (paced with `nanosleep`; a request's latency counts from when it was due). It used 10–17% of a host core at 44,000 requests/s in the closed loop (7–8% at 5,000/s), where the Python client used 115% at 17,000: S0's HTTP numbers measured the client. `dotnet build -t:NetBench` uses it when it is built (`dotnet build 3-system/io/network/tools/HttpLoad -c Release`), else a built-in client (`--builtin-client` forces it; Python until Build-Plan M6); `dotnet build -t:NetBench -p:Profile=1` profiles its closed loop, or a fixed rate with `OSNET_PROFILE_RATE`. The host shell's new `cpu` reads the nucleus's busy time, switches, wake IPIs and timer interrupts, so the bench reports guest CPU per request beside QEMU's host CPU per request (`/proc`), plus 5 s of idle.

The bench's HTTP part now runs 4-apps/web/Web in the background: the first request after it listens, one connection for 5 s (latency), eight connections in a closed loop for 10 s (throughput), and eight connections offering 5,000 requests/s for 10 s (latency and CPU at a fixed load).

### Where the time went

The profile at 5,000 requests/s (spinning off, before idle polling): `PoolScheduling.Unpark` 14.8% of busy samples, `WaitSubsystem.TrySignalToSatisfyWait` 10.1%, `PoolScheduling.Park` 9.6%, `KernelEvent.Wait` 5.2%, the virtio-net send 6.4%. These functions run with interrupts off for their lock, so the samples land where interrupts come back on: what they measure is the wake (`MakeReady` and its IPI, an exit to the hypervisor) and the switch. Each request took 12–13 switches and about 5 wake IPIs at that load (network receive thread, socket engine, pool worker, and back).

### Spin and idle polling, measured

Three boots per configuration, interleaved; each cell is the median. The host was 0.2–1.9% busy in the 3 s before each run. Host CPU is QEMU's whole process (every vCPU, KVM's own halt polling included; this host's `halt_poll_ns` is 200 µs).

| pool spin / idle poll | closed loop requests/s | closed p50 / p99 (ms) | host CPU per request, closed | 5,000/s p50 / p99 (ms) | guest busy / host CPU per request at 5,000/s (µs) | one connection p50 (ms) |
|---|---:|---|---:|---|---|---:|
| 1,024 (upstream) / off | 35,986 | 0.210 / 0.504 | 140 µs | 0.121 / 0.196 | 253 / 561 | 0.103 |
| 256 / off | 35,238 | 0.214 / 0.509 | 142 µs | 0.127 / 0.205 | 196 / 486 | 0.111 |
| 64 / off | 35,485 | 0.213 / 0.503 | 141 µs | 0.134 / 0.211 | 180 / 449 | 0.104 |
| 0 / off | 35,037 | 0.216 / 0.508 | 143 µs | 0.138 / 0.230 | 176 / 443 | 0.103 |
| 0 / 20 µs | 43,818 | 0.173 / 0.399 | 117 µs | 0.115 / 0.183 | 223 / 476 | 0.093 |
| **0 / 50 µs (chosen)** | 44,845 | 0.169 / 0.390 | 115 µs | 0.104 / 0.162 | 284 / 516 | 0.072 |
| 0 / 100 µs | 44,955 | 0.169 / 0.388 | 115 µs | 0.094 / 0.158 | 379 / 533 | 0.060 |
| 64 / 50 µs | 44,577 | 0.170 / 0.391 | 116 µs | 0.101 / 0.160 | 297 / 521 | 0.066 |
| 1,024 / 50 µs | 43,243 | 0.175 / 0.408 | 119 µs | 0.088 / 0.154 | 368 / 579 | 0.053 |

- Less spinning alone trades latency for CPU, as upstream's comment predicts: at 5,000 requests/s spinning off saves 30% of guest CPU and 21% of host CPU per request, and p50 rises 14%, p99 17%.
- Idle polling removes the wake's IPI and HLT exit whenever the next wake comes within the poll: wake IPIs per request fell from 1.3 to 0.1 in the closed loop and from 5.2 to 2.0 at 5,000/s. Throughput rose 23–25% and closed-loop host CPU per request fell 17–18% in every polled configuration, because the guest's 4 CPUs were the limit and each request now costs less of them.
- The poll's length moves latency against CPU at a fixed load: 100 µs is fastest and costs more host CPU than 50; 20 µs is cheapest and leaves the most latency. The pool's spin adds latency only where nothing else polls.
- Polling counts as guest busy time (it is not halted), so guest CPU per request at 5,000/s rose with it; QEMU's host CPU, which also pays KVM's halt polling while a vCPU halts, is the cost of the machine, and it fell.

**Decision (OS-Plan D60): spin 0, idle poll 50 µs under a hypervisor.** It is the only configuration measured that lowers host CPU per request at both loads and lowers p50 and p99 at every load against upstream's spin. Bare metal (no hypervisor bit) does not poll: an IPI and a HLT exit are cheap there; not measured. `sched.idlepoll=N` (µs, 0 off) and `app.System.Threading.ThreadPool.UnfairSemaphoreSpinLimit=N` override both. P4's compensation is unchanged: only an idle park and its wake changed, not how blocked workers are counted.

### Before and after

"Before" is this image with `sched.idlepoll=0 app.System.Threading.ThreadPool.UnfairSemaphoreSpinLimit=1024`, which runs the code paths of the commit before it (`000eae6`); its HTTP numbers match that image's (35,566 against 35,986 requests/s, the same latencies). Three boots each, interleaved, unless noted; the host was 0.4–0.8% busy in the 3 s before each.

| | before | after (D60) |
|---|---|---|
| HTTP closed loop, 8 connections: requests/s | 35,566 (35,545–35,626) | 44,312 (44,105–44,520) |
| … p50 / p99 | 0.213 (0.212–0.213) / 0.509 (0.505–0.509) ms | 0.171 (0.170–0.172) / 0.393 (0.391–0.394) ms |
| … guest busy / QEMU host CPU per request | 107.0 (106.8–107.1) / 141.5 (141.4–141.6) µs | 99.0 (98.6–99.5) / 116.2 (115.7–116.7) µs |
| … switches / wake IPIs per request | 6.8 / 1.29 | 8.4 / 0.13 |
| HTTP 5,000 requests/s, 8 connections: p50 / p99 | 0.123 (0.121–0.123) / 0.201 (0.200–0.201) ms | 0.106 (0.104–0.107) / 0.176 (0.170–0.177) ms |
| … guest busy / QEMU host CPU per request | 254.8 (251.3–255.2) / 561.4 (561.2–561.6) µs | 289.4 (287.5–294.7) / 520.4 (511.2–522.2) µs |
| HTTP one connection: p50 / p99 | 0.101 (0.101–0.103) / 0.136 (0.128–0.138) ms | 0.074 (0.073–0.075) / 0.123 (0.113–0.128) ms |
| 4-apps/web/Web idle 5 s: guest busy | 2.4 (2.2–2.5) ms/s | 2.6 (2.5–2.7) ms/s |
| First HTTP request (boot image; both with D61) | 416 (379–417) ms | 402 (389–413) ms |
| `Shell ready` after kernel entry (boot image) | 458 (450–459) ms | 452 (445–454) ms |
| `net bench`: TCP via the host, TCP / UDP round trip | 105 MiB/s (93–111), 58 (56–78) / 72 (72–72) µs | 117 MiB/s (110–118), 36 (32–40) / 40 (36–53) µs |
| `bench.pingpong` round trip (two wakes and switches) | 37.0 (36.6–37.0) µs | 20.6 (20.3–20.9) µs |
| 2-runtime/common/tests/apps/Primes sequential / `Parallel.For` (third repetition) | 979 (960–999) / 299 (258–303) ms | 963 (962–965) / 304 (298–329) ms |
| `schedbench pfor` / `primes` on threads | 302 (300–350) / 244 (244–244) ms | 300 (284–301) / 244 (244–244) ms |
| `schedbench alloc 512` sequential / parallel (6 boots, alone) | 51 (50–52) / 32 (27–34) ms | 54 (50–70) / 32 (28–50) ms |
| `schedbench blocking`: queued work's start, every worker blocked | 0 (0–3) ms | 0 (0–17) ms |
| Roslyn, `ee.csc_compiles_and_runs` | 4.46 s (4.41–4.51) | 4.43 s (4.40–4.45) |

- The client used 10–17% of a host core in the closed loop and 7–8% at 5,000/s.
- Switches per request rose slightly in the closed loop: workers that no longer spin park and are woken more often; each wake is now cheap.
- The allocation benchmark's sequential run is bimodal from boot to boot (§11, §12): one of the six "after" boots ran all three repetitions slow (70–73 ms), the other five matched "before". The parallel medians are equal.
- `schedbench blocking`'s 17 ms was one boot's monitor case, while the host's self-tests stopped `4-apps/ipc/tests/apps/Hostile` alongside; P4's bound is 250 ms.
- Primes, `schedbench`'s numbers and Roslyn were measured in one boot per configuration together (`bench.primes`, `bench.alloc`, `bench.pingpong`, `bench.blocking`, `ee.csc_compiles_and_runs`); the first two Primes repetitions run while Roslyn's tier-up still compiles and are slower in both configurations, so the third is reported. Alone, the image runs all three at 957–961 ms.

### Tests

- In-kernel `smp.timed_waits_race_wakes` (above): in `dotnet build -t:Matrix` 4, 8, 16 and 32 waiters on 1, 2, 4 and 8 CPUs, 9,000–97,000 waits each, a third to two fifths of them timed out, none early or lost; under GC stress 48,000 waits.
- `dotnet build -t:Check` passed on its first run: unit, BIOS and UEFI suites (164 each), the system, GPU and UEFI system tests.
- `dotnet build -t:Matrix` passed on its first run: UEFI (164), the UEFI system test, `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 CPUs (164 each), `dotnet build -t:GcStress` (60).
- `dotnet build -t:VenusTest` passed on its first run: all twelve harness captures match their references, all thirteen measurements within the baseline, the suites under virtio-gpu-gl (164), then QEMU's known crash at exit (Tech-Debt T14), after the system run and after the suites. T21 and T22 did not appear.

### Next

- New debt: R38 (what is left of the wake path), E38 (runtime-async methods have no tier-0 code). T20 stays open to watch, T13 is merged into it, R35 is closed.
- By §8's order: S4 and S5.

## 14. S4 (R32) result: the fixed cost of each collection

S4's first part is done. Every collection's pause is now split into phases. Measured under KVM, the fixed cost per collection is small: stopping the CPUs, the GC's setup and the conservative scan loop take about 60 µs of a 0.35–0.9 ms young collection. What costs is work proportional to the heap:
- marking, which in a young collection is mostly the old generation's cards;
- compaction, which the GC chooses for nearly every collection;
- in full collections, single-threaded marking of everything live.

Two changes shipped:
- **The gen0 budget is retuned for KVM** (OS-Plan D63). The allocation benchmark's share of time in collections fell from 26–29% to 17–21%, and 4-apps/web/Web's run took 17 collections instead of 29, with Roslyn and HTTP unchanged. It costs cache locality: allocation microbenchmarks are 4–11% slower, so the benchmark's sequential wall time is unchanged and only its parallel runs gain (12%).
- **Tech-Debt C36 is fixed** (D62): a barrier a collection interrupts has its card marked, and reference copies and clears can no longer be seen half-done.

A region-aware write barrier was measured and not shipped. The host's induced collections at an app's end were found to be the minimum already. Precise roots have a sub-plan of their own ([GC-Roots-Plan.md](../code/GC-Roots-Plan.md)), which recommends a phase of its own (§7).

### Instrumentation

- **The pause split** (`GcEnvironment`, `GcStatistics`). Each collection records:
  - stop: until every other CPU parked;
  - start: the GC's setup;
  - mark: from every root, handle and card;
    - roots: of mark, the kernel's roots;
    - stacks: of roots, the conservative scan;
  - plan: finalization and weak handles, planning, and the sweep when it does not compact;
  - compact: relocation and compaction;
  - finish: the GC's bookkeeping and the kernel's unload decision.
- **The boundaries** are callbacks upstream's GC makes anyway (`BeforeGcScanRoots`, `AfterGcScanRoots`, the handle ageing after compaction or the sweep), stamped with the TSC.
- **Counters per collection:**
  - threads, words and heap-pointing words the scan read;
  - why the GC ran, why it compacted, and how much survived pinned. These come from the GC's private state, read by `1-boot/memory/gc-native/osnet_gc_diag.cpp`, which specializes the GC's `cdac_data<gc_heap>` friend.
- **`gc-roots-timed`** (kernel command line) also times the GC's promotion of each conservative root: `find_object` and the marking it starts. That separates the scan loop from marking.
- **Reports:** the shell's `gc` and the suites' reports (`bench.alloc`, `ee.csc_compiles_and_runs`) print the summary line, which now also counts induced collections and the GC's share of the window, and a line per generation with p50/p99/max of each phase.
- **Cost:** a dozen TSC reads per collection, and 139 KiB for the last 2,048 collections.
- **For diagnosis only, not committed:**
  - a patch of upstream's `fire_mark_event` (restored after use) timed the parts of marking: stack roots, finalization queue, handles, cards ("older"), dependent handles;
  - a record of the interrupted RIP on a late stop.

### Method

- Host, guest and method as in §8–§13: Ryzen 7 9700X, KVM, 4 CPUs, 512 MiB, BIOS.
- Three boots per configuration, each cell the median with (min–max) across boots.
- **Workloads, one boot each:**
  - `dotnet build -t:NetBench`: 4-apps/web/Web under `3-system/io/network/tools/HttpLoad`; its GC window runs from `gc reset` before 4-apps/web/Web starts to `gc` after it stopped, so it includes the host's collections at its end;
  - `bench.alloc` with `bench.alloc=512`, three repetitions of sequential and parallel, alone with `bench.primes`;
  - Roslyn (`ee.csc_compiles_and_runs`) alone. Its window also holds the host's self-tests, whose stopped apps induce 4 full collections;
  - churn run and stopped 6 times through the host's shell (`system-test --commands` (`common/tests/system`)).
- **Host load:** 0.4–0.5% busy in the 3 s before each "before" run. Later in the day 0.6–2.2%, once 5.6% (the first 64 MiB boot).
- **Drift:** that later window moved HTTP latency on an unchanged image too. So the budget's effect is judged against a baseline measured alongside ("baseline 2"), and Roslyn and allocation also in boots interleaved by configuration.

### Where a collection's pause went (before)

Medians across boots of each phase's p50. Ranges are in the scratch data.

| | 4-apps/web/Web, young (gen1, 23 of 29) | 4-apps/web/Web, full (5: 2 induced, 2 by large/pinned allocation) | allocation, young (gen0, 169 of 173) | Roslyn, young (gen0, 2 of 9) | Roslyn, full (7: 4 induced, 2 large) | churn stops, full (22, all induced) |
|---|---:|---:|---:|---:|---:|---:|
| pause | 0.90 ms (p99 25, after a full one) | 23.7 ms (max 40.6) | 0.34 ms (p99 1.7, max 8.5) | 57 ms | 29 ms (max 70) | 6.8 ms (max 12) |
| stop | 0.019 | 0.022 | 0.038 (p99 1.50) | 0.039 | 0.019 | 0.021 |
| start | 0.009 | 0.011 | 0.002 | 0.08 | 0.014 | 0.003 |
| mark | 0.46 | 9.8 | 0.12 | 14.3 | 19.1 | 2.6 |
| of it stacks (the loop alone) | 0.13 (0.03) | 8.6 (0.04) | 0.08 | 0.8 | 17.4 | 2.4 |
| plan | 0.13 | 2.8 | 0.04 | 7.1 | 6.9 | 0.65 |
| compact | 0.28 | 10.4 | 0.07 | 35.7 | 6.0 (p99 44) | 3.5 |
| finish | 0.002 | 0.014 | 0.000 | 0.014 | 0.015 | 0.007 |
| survived / of it pinned | 1.1 MiB / 33 KiB | 26.6 / 9.2 MiB | 112 / 10 KiB | 16.2 MiB / 20 KiB | 47.5 / 16.2 MiB | 9.9 / 4.9 MiB |
| scanned | 66 threads, 42 KiB, 1,090 words into the heap | 46 threads, 39 KiB, 850 | 65 threads, 49 KiB, 1,070 | 57 threads, 48 KiB, 900 | 39 threads, 41 KiB, 850 | — |

- **GC share of time:**
  - 4-apps/web/Web 0.4% (169 ms of collections over a 39 s run);
  - allocation benchmark 29% (86 ms);
  - Roslyn 7.3% (318 ms over 4.3 s);
  - six churn stops: 128 ms of collections, 16 of them the host's.
- **Fixed cost per collection.** Stop, start, the scan loop and finish add up to about 60 µs: 7% of an 4-apps/web/Web young collection and 18% of an allocation one.
  - The scan loop is 30–40 µs per collection for about 40 KiB of stack (`gc-roots-timed`: 4-apps/web/Web's young stacks phase 68 µs, 41 µs of it inside the GC's promotion).
  - The stop's median is 20–40 µs, an IPI and every CPU's interrupt entry under KVM. In the allocation benchmark's gen0 mode its p99 is 1.2–1.5 ms. On every late stop recorded, the last CPU to park left an interrupts-off section through `osnet_restore_flags` (Tech-Debt R39).
- **Marking a young collection is mostly cards.** The diagnosis patch split an 4-apps/web/Web gen1 collection's mark (0.46 ms):
  - stack roots and what they reach: 0.1–0.17 ms;
  - handles: 7–8 µs;
  - finalization queues and dependent handles: a few µs;
  - the old generation's cards: 0.27–0.34 ms (median 0.30), and 7–9 ms in the first two young collections after a full one.
- **Full collections are marking and compaction.**
  - The stack phase is 99% marking from what the stacks reach (8.48 of 8.52 ms with `gc-roots-timed`). Precise roots would reach the same objects.
  - A third to a half of what survives a full collection survives pinned (the plugs around conservatively pinned objects).
- **The GC compacts nearly every collection,** with the reason "high fragmentation": upstream's fragmentation limits for gen0–gen2 are 40,000–200,000 bytes, against generations of megabytes here.
- **Full collections nobody asked for** come from the 3 MiB budgets of the large and pinned object heaps: 4-apps/web/Web 2 per run, `net bench` 2.
- **The allocation benchmark is bimodal from boot to boot.** In some boots every collection is gen1, 0.95 ms against 0.35 ms, and 36% of the time against 28%. gen1's dynamic budget decides, and its 256 KiB minimum is under one collection's survival.
- **The host's induced collections at an app's end are already the minimum** (`unload-trace` on churn). The first finds the app's last finalizable objects and keeps the context through them ("a delegate to its code"); the second, after their finalizers, collects it. churn's own `GC.Collect` makes the third. 4-apps/web/Web needs one or two, csc four (§11).

### What was changed, and why

- **The gen0 budget: an eighth of the heap, 8 to 32 MiB** (D63; was a sixteenth). With the fixed cost and the cards paid per collection, fewer collections pay them less often. 32 MiB at 512 MiB, 30 MiB under UEFI.
  - Interleaved boots, a sixteenth (17.5 MiB), 24 MiB and 32 MiB:

    | | 17.5 MiB | 24 MiB | 32 MiB |
    |---|---|---|---|
    | allocation benchmark: collections, total, share | 173, 89.6 ms (86.4–91.5), 28.5% (27.0–29.0) | 126, 66.1 ms (59.8–66.8), 22.3% (21.0–22.5) | 95, 55.9 ms (51.7–62.1), 18.7% (17.3–20.6) |
    | Roslyn: compile, collections' total, peak heap | 4.04 s (4.00–4.14), 329 ms (322–358), 158 MiB | 4.04 s (4.02–4.05), 339 ms (319–350), 154–161 MiB | 4.05 s (4.02–4.05), 332 ms (326–337), 155–159 MiB |
    | `bench.primes` | 8.41 s (8.40–8.47) | 8.40 s (8.36–8.42) | 8.46 s (8.38–8.48) |

  - **The cost is the mutator's cache.** Allocation now sweeps 32 MiB between collections, the size of the host's L3. That costs allocation-bound code (interleaved boots, `runtimebench=alloc.`, the budget given on the command line):
    - `alloc.list16` 17.9 ns against 16.5 ns (8%);
    - `alloc.object24` 3.84 against 3.66 ns (5%);
    - `alloc.bytes64` 5.1 against 4.8 ns.

    The benchmark's sequential runs therefore take as long as before (54 against 55 ms interleaved): the collections saved pay for the misses. Its parallel runs, where the serial collections hold every thread, are 12% faster (29 against 33 ms interleaved). This is the trade upstream avoids by sizing gen0 from the L3 cache; it is kept here for the shorter time stopped and the fewer collections, and is Tech-Debt R40.
  - 64 MiB took the benchmark to 14.5%. But 4-apps/web/Web's young collections became 28 ms gen1 collections (median 13 ms against 0.9 ms), and Roslyn's compile time rose 3% (4.11 against 4.00 s), so the bound stays at 32 MiB.
  - **Follow-up: the budget is capped at the last-level cache** (R40), which the nucleus reads from CPUID and the boot log prints (`cache:`). The 8 MiB floor wins over the cap. On this host nothing changes: QEMU synthesizes a 16 MiB L3 unless asked for the host's (`host-cache-info=on`, now in dotnet run --project common/tools/qemu --, which TCG honours too), so the guest sees the 32 MiB L3 and gen0 stays 32 MiB. Three boots matched the "after" column (95 collections, 18.4–19.3%, sequential 51–54 ms, parallel 26–30 ms), and boots interleaved with the previous image gave the same microbenchmarks (`alloc.list16` 18.07 against 17.96 ns medians). `gc.CacheSize=12582912` gives a 12 MiB budget.
- **C36: barriers interrupted, and references copied or cleared, under a stop** (D62).
  - The four write barriers keep rdi and rsi and lie in one range. `isr_common` marks the card of the saved rdi when it interrupts code in that range. The slot left in rdi is an interior pointer that pins the parent.
  - `RhBulkMoveWithWriteBarrier` copies and marks each 16 KiB chunk with interrupts off. `RhpGcSafeZeroMemory` clears in such chunks: memmove's and memset's byte loops (overlapping moves, and anything under 32 bytes) wrote a reference a byte at a time, so a collection could have seen half of one.
  - **Test `smp.barriers_complete_cleanly`:** one thread more than CPUs stores new objects into arrays already promoted, while young and full collections run every millisecond. Within its 2 s it reached 200 completed barriers in the BIOS suites and on 1 and 2 CPUs, 17–65 on 4 and 8 CPUs and under UEFI, and 0–3 under GC stress with heap verification. No stored object was lost.
  - No negative control was run (the old barrier with the test). The failure it guards against needs a compaction inside a barrier's window, and none was seen before.
  - Cost: none measurable. The barrier gained no instruction; a chunk adds a flags save and restore.

### What was measured and not done

- **A region-aware write barrier**, CoreCLR's region barrier in byte form: a card only when the GC's region-to-generation map says the reference is younger than the slot's region.
  - With regions the ephemeral range is the whole heap, so the current barrier marks a card for every reference store into the heap.
  - With the map checked (the map's pointer and shift passed through `StompWriteBarrier`, checked live), 4-apps/web/Web's cards took the same 0.30 ms median per young collection, and Roslyn's young marking the same 14 ms.
  - So the cards those collections scan are genuine old-to-young references, or set by the GC itself after compaction. Not shipped, by §2's rule.
- **Younger or fewer induced collections:**
  - A context's keeper lives in the pinned object heap and its objects can be in gen2, so only a full collection can decide an unload (D33).
  - Each of the host's collections was needed (above).
  - Sweeping instead of compacting would halve them (churn: 3.5 of 6.8 ms is compaction), but the GC has no way to be asked for it.
- **A cheaper root scan:**
  - The scan already reads only the live part of each stack (from the saved RSP), and the loop costs 30–40 µs.
  - Skipping threads that did not run since the last scan is unsound with conservative roots: a demoted pinned object can stay in a condemned generation while only that stack references it.
- **A cheaper stop:** the median is two hypervisor exits per CPU. The p99 waited for an interrupts-off section, named on 2026-11-30 as the log writing a line to the serial port; the log is now buffered and written by a thread of its own (R39, closed).

### Before and after

"Before" is the instrumentation's commit (`294361c`), measured first. "Baseline 2" is the same image measured with the candidates, later and on a busier host. "After" is the final code: C36's commit with the budget at 32 MiB given on the command line, the same configuration the last commit makes the default. That image was built again with the default and checked on the allocation benchmark: 95 collections, 13.8% (one boot).

| | before | baseline 2 | after |
|---|---|---|---|
| HTTP closed loop: requests/s | 45,244 (45,044–45,494) | 44,800 (44,617–44,982) | 44,541 (44,501–44,555) |
| … p50 / p99 / p99.9 | 0.167 / 0.385 / 0.505 ms | 0.170 / 0.386 / 0.508 ms | 0.171 / 0.387 / 0.500 ms |
| HTTP 5,000 requests/s: p50 / p99 | 0.102 / 0.162 ms | 0.105 / 0.173 ms | 0.107 / 0.174 ms |
| HTTP one connection p50; first request | 0.072 ms; 383 ms | 0.078 ms; 391 ms | 0.079 ms; 392 ms |
| 4-apps/web/Web's run: collections, total, median, p95, max | 29, 169 ms, 0.91, 25.3, 40.6 ms | 29, 175 ms, 0.94, 26.4, 41.7 ms | 17, 178 ms, 1.19, 42.6, 42.6 ms |
| 4-apps/web/Web young collections: count, p50 pause | 23, 0.90 ms | 23, 0.91 ms | 11, 0.91 ms |
| allocation benchmark: sequential / parallel (9 runs) | 52 (49–83) / 30 (28–38) ms | 54 (51–84) / 30 (30–31) ms | 54 (53–83) / 30 (28–31) ms |
| … collections, total, share | 173, 86.0 ms, 29.3% | 173, 79.5 ms, 26.3% | 95, 55.0 ms, 18.3% |
| … pause p50 / p95 / max | 0.34 / 1.63 / 8.5 ms | 0.35 / 1.40 / 8.1 ms | 0.35 / 2.84 / 8.3 ms |
| Roslyn compile; collections' total | 3.98 s; 318 ms | 4.00 s; 324 ms | 4.06 s; 336 ms |
| churn, 6 stops: collections, total, p50 | 22, 128 ms, 6.75 ms | 23, 141 ms, 6.78 ms | 19, 123 ms, 7.19 ms |
| `net bench` TCP via the host; shell prompt | 110 MiB/s; 1.3 s | 108 MiB/s; 1.3 s | 108 MiB/s; 1.3 s |
| `bench.primes` (the test) | 8.33 s | 8.45 s | 8.43 s |
| microbenchmarks (`bench.runtime`, 49, three boots each; "before" here is the session's start, `36859af`) | — | — | median change 0.0%; all within ±3.4% except `alloc.object24` +4.0% (3.73 → 3.88 ns) and `alloc.list16` +11.5% (16.1 → 17.9 ns) |

- **The allocation benchmark** spends a third less time in collections: share 29 → 18%, total 86 → 55 ms. The same per-collection pause, paid half as often. Its p95 is higher because fewer, larger collections remain (the max is unchanged). Its wall time is unchanged sequentially and 12% shorter in parallel; allocation itself is 4–11% slower in the microbenchmarks (above).
- **4-apps/web/Web** runs 17 collections instead of 29. Their total is unchanged, the young ones are the same, and the median and p95 rise because the full collections (5 in both) are a larger share of fewer.
- **HTTP latency and throughput** against baseline 2 are within noise. Both are slower than "before" by the same few percent, which is the host's later load, not the change.
- **Roslyn's compile** read 1.5% slower in the campaign and equal in the interleaved boots (4.04 against 4.05 s). The difference is drift.
- **C36 alone** ("before" against C36's commit, three boots each): every row within noise. HTTP closed loop 45,244 → 45,458 requests/s, the allocation share 29.3 → 27.3%, Roslyn 3.98 → 3.97 s, churn 128 → 132 ms.

### Tests

- **Instrumentation's commit:**
  - `dotnet build -t:Check` failed twice in pre-existing ways:
    - a BIOS suite crashed csi in `mark_through_cards_for_uoh_objects` on a dead object of csc's unloaded context (Tech-Debt C34);
    - the rerun's UEFI suite ran out of physical memory in `Isolation.MMap`.
  - In both, csc's context had not been unloaded by the host's collections (a live object of its types kept it, C31), so its native memory overlapped csi's.
  - The same retention appeared in 2 of 4 BIOS suites run on the unchanged tree (reserve at its fullest 24 MiB free, against 46–50 MiB without it), and 1 of 3 on the instrumented one.
  - `dotnet build -t:Matrix` passed on its first run.
- **C36's commit:** `dotnet build -t:Check` and `dotnet build -t:Matrix` passed on their first runs.
- **The budget's commit:**
  - `dotnet build -t:Check`'s BIOS suite hung in `ee.host_shell_scripted` (Tech-Debt T20, a new signature). The NMI dump shows:
    - a collection induced by a pool worker on CPU 2 waiting in `StopOthers`;
    - CPUs 0 and 3 parked;
    - CPU 1 running a pool worker in the GC's `wait_for_gc_done` with interrupts on, but with the stop vector 0xF1 still in service in its local APIC, so neither the stop IPI nor its timer (0x20 requested) reached it.
  - How 0xF1 stayed in service is not known: the stop handler acknowledges first.
  - In the same run `dotnet build -t:Matrix` passed, except `dotnet build -t:GcStress`: `smp.barriers_complete_cleanly` saw no interrupted barrier in its 2 s, its threads being mostly in the collections GC stress triggers. The test now requires a completed barrier only without GC stress (`6be559b`).
- **On the final tree** (the budget and the test's fix), every gate passed on its first run:
  - `dotnet build -t:Check`: unit, BIOS and UEFI suites (165 each), the system, GPU and UEFI system tests;
  - `dotnet build -t:Matrix`: UEFI (165), the UEFI system test, `dotnet build -t:KernelSmp` on 1, 2, 4 and 8 CPUs (165 each), `dotnet build -t:GcStress` (61).
  - The UEFI suites' reserve bottomed at 24.8 MiB free, against 15 MiB in §13's run.
- **`dotnet build -t:VenusTest`** at the end passed on its second run: all twelve harness captures match their references, all thirteen measurements are within the baseline, the suites under virtio-gpu-gl pass (165), then QEMU's known crash at exit (Tech-Debt T14). The first run failed twice:
  - `vkcompute bench 1000` counted 120 B allocated over its first 1,000 submissions where every other run counts 0 (Tech-Debt T21);
  - `gpu wait-mode 20` missed its marker, split by the host's Mesa warning (T22).

### Next

- **New debt:**
  - R39 (the stop's p99);
  - R40 (the gen0 budget against the L3 cache);
  - E39 (a code cache unit read while the previous run still wrote it, seen once);
  - C31 and C34 updated with these numbers;
  - R32 reduced to what is left: single-threaded full collections and compaction, the cards' share of young collections, the large and pinned objects' 3 MiB budgets, gen1's budget;
  - C36 closed;
  - T20 reopened with the stop-vector signature.
- **Precise roots:** [GC-Roots-Plan.md](../code/GC-Roots-Plan.md). From these numbers they would cut at most 30 µs of a collection's pause. Their gains are memory and unloading: a third to a half of a full collection's survivors pinned, and csc's context kept in half the suites. They also enable R30, whose parallel marking is the lever on full collections' 7–30 ms.
- By §8's order: S5.

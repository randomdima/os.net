# os.net — Research Findings

Research date: 2026-11-25. Baseline: .NET 11 (GA 2026-11-10), dotnet/runtime `main` @ `210a89c8`, Limine 12.11.1, QEMU 11.1.
Claims marked **UNVERIFIED** come from memory or secondary sources and must be re-checked before they become load-bearing.

Companion document: [OS-Plan.md](OS-Plan.md).

> **This is a dated snapshot (2026-11-25/26), kept for its sources and measurements.** Decisions live in [OS-Plan.md](OS-Plan.md) §4. Some forward-looking statements here have since been settled:
> - The freestanding RyuJIT risk (§2) was resolved by spike S1.
> - The NativeAOT C++ runtime as GC host (§2, §4.5–4.6) was rejected for a managed runtime in C# (decision D2).
> - The VFS that §11 anticipates exists.
> - The target architecture is now a nucleus plus a JIT-compiled Generic Host (decision D11).

---

## 1. Question

How do we build a minimal x86_64 OS where **.NET is the native platform**? The core is written in C# (IL is the source "assembly language"), the kernel hosts the VM runtime, and applications are IL assemblies that the kernel loads and executes. There is no Linux or Windows ABI compatibility, and console only.

## 2. Key findings (summary)

1. **No one has shipped this exact design on modern .NET.** Cosmos gen3 is the only maintained C# kernel. It builds the kernel with stock ILC, but it has **no IL app loading**; its roadmap plans a WASM VM for user code. MOOS loaded per-app native images, each with a duplicated corelib, and is now archived. Tysos (dormant) is the only project that AOT-compiled its own JIT and then JIT-ed apps in-kernel.
2. **Something must turn the kernel's IL into machine code before the first instruction runs.** Every precedent does this with a *boot image writer* run on a host: Jikes RVM, JNode, Singularity (Bartok), Midori, Cosmos (IL2CPU, then ILC), Tysos (tysila). Using stock ILC as that boot-image writer is the proven modern option. It is a build tool here, not the app model.
3. **RyuJIT is host-agnostic by design.** Its whole host contract is `ICorJitHost` (memory and config) plus `ICorJitInfo` (about 169 methods). A **managed** implementation of `ICorJitInfo` already exists: `CorInfoImpl.cs`, used by ILC and crossgen2. CoreRT once ran it *at runtime* inside a NativeAOT-style runtime ("JIT mode", `System.Private.Jit`, never shipped). That prototype is the closest precedent for an in-kernel JIT.
4. **clrjit has two freestanding blockers.** It needs a **C++ exception runtime** (`PAL_TRY` is C++ `try/catch` on Unix) and a small **PAL/CRT stub** (`sprintf_s`, `strtod`, libm, `thread_local`, mutex, ticks). It has no hard OS dependencies beyond that. Nobody is known to have built it freestanding (UNVERIFIED). This is the #1 technical risk to spike.
5. **The NativeAOT runtime (GC, exception handling, thread store, stackwalk) is a ready-made GC host.** Its OS surface is roughly 40 `GCToOSInterface` functions plus the `Pal*` layer. The GC does **not** need real reserve/commit semantics: the WASM `gcenv.cpp` backs reserve with a plain allocation and makes commit a no-op.
6. **GC thread suspension maps naturally to a kernel.** Unix NativeAOT uses an activation signal (`SIGRTMIN`), then either suspends in place at a safe point or hijacks the return address. In a kernel the signal becomes an **IPI** that captures the interrupted context. `FlushProcessWriteBuffers` becomes an IPI broadcast.
7. **The NativeAOT TypeLoader cannot load new IL.** It builds `MethodTable`s only for generic instantiations that have AOT templates, and `AssemblyLoadContext` throws on NativeAOT. Loading IL needs five things:
   - an ECMA metadata reader (`System.Reflection.Metadata` plus `ILCompiler.TypeSystem/Ecma`, about 48k lines, already AOT-compatible);
   - a type builder for non-generic types;
   - a JIT;
   - a code manager that registers unwind, GC and EH info;
   - reflection over the new types.
8. **Prior art agrees on isolation.** Singularity, JX and KaffeOS give each process its own heap or type universe, or transfer ownership of messages; they do not share objects across apps. Midori and Singularity "sealed" processes (no dynamic code), which made them fast and small.
9. **Hardware foundation is well trodden.** Limine (BSD-2) handles higher-half ELF loading, HHDM, memory map, framebuffer, SMP start, modules and RSDP. uACPI (MIT) is the ACPI choice. QEMU's `isa-debug-exit`, gdbstub, `-d int` and icount record/replay cover testing.
10. **Drivers for the console demo are small and best written in C# from spec:** serial, framebuffer, PS/2, PCI/ECAM, LAPIC, MSI-X, virtio. Linux drivers are GPLv2 and are for reading behaviour only. Permissive references are Redox, Haiku, FreeBSD, OpenBSD, SerenityOS and the rcore `virtio-drivers` crate.

---

## 3. Prior art

| Project | Status (2026-11) | License | How IL becomes code | Runs IL apps at runtime? | Lesson |
|---|---|---|---|---|---|
| **Cosmos gen3** (CosmosOS/Cosmos, branch `gen3`) | Active, v3.0.99 (2026-11-18) | BSD-3 | Roslyn → IL patcher ("plugs") → stock ILC → clang/ld.lld ELF → Limine ISO. Real `System.Private.CoreLib` patched via plugs. Rhp* runtime reimplemented in C#. | No. Roadmap: "Userland WASM VM — not started". | Stock ILC + real CoreLib works and is maintained. GC and SMP are the hard parts. |
| Cosmos gen2 (IL2CPU) | Superseded | BSD-3 | Own IL→x86-32 asm compiler | No | A custom compiler was unoptimised, x86-only, unstable. Do not write your own compiler first. |
| **MOOS** (nifanfa) | Archived 2026-08-27 | Unlicense | .NET 7 ILC + custom corlib | Per-app NativeAOT PE, each with its own corlib copy | No type sharing and no safety. "GC not safe", exceptions broken. |
| BootTo.NET / I3L (nifanfa) | Active 2026-10 | none / Unlicense | Own IL→LLVM compiler, runs as a UEFI app | UNVERIFIED | Author left NativeAOT for his own compiler, at the cost of a reduced runtime. |
| zerosharp / bflat `zerolib` | Low activity | none / AGPL (bflat) | ILC with a minimal corelib (~15 files) | No | Boot is cheap. GC, EH, generics and reflection are the real cost. |
| **Tysos / tysila** | Dormant since 2022 | MIT (per os-projects.eu) | tysila AOT-compiles kernel and itself, then JIT-compiles modules at runtime | Yes (completeness UNVERIFIED) | Closest design match: a self-hosted compiler in the boot image. |
| MOSA | Low activity | BSD | Own optimising AOT compiler | JIT claimed in 2008 (UNVERIFIED) | Shows how long an own compiler takes. |
| SharpOS | Dead (2008) | GPL+exc (UNVERIFIED) | Own AOT | No | Abandoned. Folded into MOSA. |
| **Singularity** (MSR) | Research, 2008 RDK | Shared-source NC | Bartok whole-system AOT, at install time | No dynamic code ("sealed" SIPs) | SIPs: per-process heap and runtime, typed channels, exchange heap. Software isolation is far cheaper than hardware isolation. |
| **Midori** (MSR) | Ended ~2015 | — | AOT only | No | No reflection and no mutable statics gave big size and speed wins. Generics were the main cost. |
| Jikes RVM | Low activity | EPL | Metacircular. Host JVM runs a boot-image writer that serialises compiled code and heap; a C loader maps it. | Yes (own JITs) | The boot-image-writer pattern, plus a root map so the GC can scan the boot image. |
| JNode | Dead (2009) | LGPL (UNVERIFIED) | Own boot-image builder; L1/L2 JITs in-kernel | Yes | A Java OS with an in-kernel JIT is feasible, but it stalled. |
| JX / KaffeOS | Papers | — | JVM | Yes | Per-domain heaps and no shared objects make killing and collecting an app independent. |
| Inferno / Dis | Historic | MIT | Easily JIT-ed register VM | Yes | Reference counting plus cycle collection gives prompt freeing. |
| nanoFramework | Active | MIT | C++ IL interpreter, pre-processed PE | Yes (interpreted) | An interpreter with a trimmed BCL is small and proven, but slow. |
| Haiku .NET port | Active, partly upstream | MIT | Full CoreCLR | n/a | "Thousands of lines", ~20 OS kernel patches. Porting unmodified CoreCLR means a near-POSIX OS, which is the wrong direction for us. |

Other NativeAOT kernels exist (Novellium and Zenith on Cosmos gen3, CLROS, PatienceOS archived). All are one-person and short-lived.

---

## 4. .NET runtime internals that matter

### 4.1 RyuJIT hosting (JIT-EE interface)
- **Exports.** `jitStartup(ICorJitHost*)` and `getJit()` (`src/coreclr/inc/corjit.h:94,99`). Main entry point is `ICorJitCompiler::compileMethod`.
- **EE side.** `ICorJitInfo`/`ICorStaticInfo` has about 169 virtual methods (`src/coreclr/inc/corinfo.h`).
- **Version lock.** `JITEEVersionIdentifier` GUID (`src/coreclr/inc/jiteeversionguid.h`). The host must match the JIT build exactly, so pin one runtime commit.
- **Managed EE host.** `src/coreclr/tools/Common/JitInterface/CorInfoImpl.cs` plus generated code, about 16k lines, with 184 `[UnmanagedCallersOnly]` callbacks. It is bridged by the C++ shim `src/coreclr/tools/aot/jitinterface/` (about 2.3k lines). Managed exceptions cross the shim as C++ `throw`.
- **clrjit dependencies on Unix.**
  - Links `utilcodestaticnohost`, `minipal`, `gcinfo`, `coreclrpal` and `coreclrminipal` (`src/coreclr/jit/CMakeLists.txt:609-622`).
  - Errors use `RaiseException` and `PAL_TRY`, which is C++ `try/catch` on Unix (`pal/inc/pal.h:2743-2784`).
  - CRT calls seen: `sprintf_s`, `strtod`, `pow`/`sqrt`/`fmod`, `thread_local`, `minipal_mutex_*`, `minipal_hires_ticks`.
- **Generated code is runtime-agnostic.** It calls helpers via `CORINFO_HELP_*` addresses that the host supplies, and emits GC info and unwind info for the host to register.

### 4.2 CoreRT "JIT mode" (dotnet/corert, archived)
- **Where.** `src/System.Private.Jit/.../RyuJitExecutionStrategy.cs`.
- **How it worked.** On first call it creates a TypeSystem context, a `Compilation` and a `CorInfoImpl`, compiles the method, then publishes code, unwind info and GC info (`AllocJittedCode`, `PublishRuntimeFunction`). New `MethodTable`s, frozen strings, dispatch cells and generic dictionaries are built with ILC dependency-node classes.
- **Dependencies.** `System.Private.TypeLoader.Experimental` with `ECMA_METADATA_SUPPORT`.
- **Status.** Prototype only; none of it is in dotnet/runtime. **This is the template for os.net's execution engine.**

### 4.3 NativeAOT TypeLoader limits
- **Where.** `src/coreclr/nativeaot/System.Private.TypeLoader/`.
- **What it does.** Builds `MethodTable`s only from AOT templates: "Cannot find a suitable template" (`TemplateLocator.cs:60`).
- **What blocks loading.** `AssemblyLoadContext.NativeAot.cs` throws `PlatformNotSupportedException`, and `IsDynamicCodeSupported => false`.
- **Missing pieces for IL loading:**
  - an ECMA metadata reader at runtime (NativeAOT keeps NativeFormat metadata);
  - a code generator;
  - building non-generic types (layout, vtables, interface maps);
  - a code manager registration path;
  - reflection over new types.

### 4.4 Interpreters
- **CoreCLR interpreter compiler.** `src/coreclr/interpreter/` (about 14.6k lines). `CILInterp : ICorJitCompiler` plugs into the **same JIT-EE interface** as RyuJIT.
- **CoreCLR interpreter executor.** `vm/interpexec.cpp` is tightly bound to the CoreCLR VM. In .NET 11 it is the iOS/MAUI interpreter, and CoreCLR-on-WASM is planned for .NET 12.
- **Mono interpreter.** `mono/mini/interp/interp.c`. A full separate VM.
- **Implication.** One managed EE host can drive both RyuJIT and the CoreCLR interpreter compiler. The executor would have to be rewritten in C#.

### 4.5 GC
- **GC-side interface.** `IGCHeap`, version 5.10 (`src/coreclr/gc/gcinterface.h`).
- **EE-side interface.** `IGCToCLR` has 93 methods (`gcinterface.ee.h`). The core ones are `SuspendEE`/`RestartEE`, `GcScanRoots`, alloc contexts, `StompWriteBarrier` and finalization; most of the rest are event hooks that can be stubbed.
- **OS interface.** `GCToOSInterface` has about 40 functions (`gc/env/gcenv.os.h`).
- **Template for a minimal OS layer.** `src/coreclr/gc/wasm/gcenv.cpp` (437 lines): reserve is an aligned allocation, commit is a no-op, decommit is `memset`.
- **Minimal host sample.** `src/coreclr/gc/sample/` (786 lines).
- **Size.** The GC is about 61k lines of C++.
- **Conservative stack reporting** is supported by NativeAOT (`FEATURE_CONSERVATIVE_GC`), so it is a usable bring-up mode.
- **GC written in C#.** Precedents: kevingosse/ManagedDotnetGC (educational, mark-sweep) and Cosmos "OrionGC" (non-moving, precise only for the triggering thread, single CPU).

### 4.6 NativeAOT runtime OS surface (what a kernel PAL replaces)
- **Memory.** `mmap`/`munmap`/`mprotect`, plus `madvise` in the GC.
- **Threads.** pthread create and attributes, stack bounds, and a thread-exit destructor through TLS.
- **Activation and suspension.** `pthread_kill(SIGRTMIN)` and `sigaction` for activation; hardware exceptions via `SIGSEGV`/`SIGFPE`/`SIGILL`/`SIGBUS`/`SIGTRAP`.
- **Unwinding.** Bundled LLVM libunwind walks `.eh_frame`.
- **System info.** `sysconf`, CPU affinity, `/proc` and cgroups reads (failures are tolerated), and `nanosleep`.
- **Paths.** `src/coreclr/nativeaot/Runtime/unix/PalUnix.cpp`, `gc/unix/gcenv.unix.cpp`, `src/native/minipal/*`.
- **Suspension path.** `SuspendAllThreads` → `minipal_memory_barrier_process_wide` → `Thread::Hijack` → `PalHijack` → activation handler. That handler either suspends inline at a safe point or rewrites the return address to `RhpGcProbeHijack`.
- **WASM build.** Disables `FEATURE_HIJACK` and uses portable helpers with cooperative polling only. This is a fallback mode if IPI suspension proves hard.

### 4.7 Corelib and runtime exports
- **Minimal corelib with the full runtime.** `src/coreclr/nativeaot/Test.CoreLib` (about 930 lines) plus `Runtime.Base`, which has 23 `[RuntimeExport]`s (`RhNewObject`, `RhThrowEx`, `RhTypeCast_*`, …). zerosharp's `with-runtime` sample uses it.
- **Real corelib.** The NativeAOT flavour of `System.Private.CoreLib` binds to `RuntimeImport`s served by the NativeAOT runtime. That makes it the natural corelib for IL apps running on our EE, because both use the same object model.
- **BCL native calls.** The BCL reaches the OS through `Interop.Sys.*` → `libSystem.Native` exports (`src/native/libs/System.Native`). That export list is a ready-made, curated "OS ABI" surface we can implement in C#.

### 4.8 Precedents for the porting effort
- **New-architecture guide.** `docs/design/coreclr/botr/guide-for-porting.md` exists for new *architectures*. There is no guide for a new OS.
- **Haiku.** The port touched the PAL, the libraries, the build and OS kernel patches, totalling thousands of lines. The managed-libraries PR was merged 2026-04-11; the native PR is still open.

---

## 5. Kernel foundation facts

- **Limine 12.11.1** (BSD-2, protocol base revision 6).
  - **Requests:** HHDM, memory map, framebuffer, MP (starts APs for you), modules (initrd), RSDP, executable address, paging mode, stack size, TSC frequency.
  - **Entry state:** IF=0, no IDT, PICs masked, stack ≥ 64 KiB.
  - **The SSE state is unspecified.** The asm shim must enable SSE/XSAVE (CR0.MP, ~CR0.EM, CR4.OSFXSR/OSXMMEXCPT/OSXSAVE, XCR0) before any managed code runs, because RyuJIT uses SSE everywhere.
- **x86_64 bring-up:**
  - **GDT/TSS:** IST stacks for #DF, NMI and #MC.
  - **Paging:** own 4-level tables with NX, and PAT for a write-combining framebuffer.
  - **APIC:** x2APIC (xAPIC fallback). Route IOAPIC entries via MADT, honouring Interrupt Source Overrides.
  - **Timers:** TSC-deadline when invariant TSC is present, otherwise APIC one-shot timer calibrated by HPET or the PIT.
  - **Per-CPU and TLS:** FSGSBASE, GS for per-CPU data, FS for thread TLS.
  - **XSAVE:** eager XSAVE/XRSTOR on context switch, sized from CPUID 0xD. Cosmos saves only XMM, which breaks with AVX code. Cap the JIT's ISA to the state that is actually saved.
- **ACPI.** uACPI (MIT, about 20k lines, used by Managarm, Astral and others). It has a table-only "barebones" mode. AML is needed for `\_S5` shutdown and `_PRT`. MSI-X everywhere avoids `_PRT`.
- **Console.**
  - **Serial:** 16550 at `0x3F8`, the first log and test channel.
  - **Framebuffer:** PSF2 font such as Terminus (OFL), rendered in C#. Flanterm is an optional C ANSI terminal.
  - **Keyboard:** PS/2 i8042 with scancode set 1. xHCI is later, for real UEFI-only hardware.
- **Interrupts into managed code.**
  - The asm stub saves full state (including XSAVE), keeps RSP 16-byte aligned, and calls `[UnmanagedCallersOnly]` dispatch.
  - Ring-0 interrupts push onto the current stack, so native code is compiled `-mno-red-zone`. Use IST stacks or a stub stack switch for all vectors; whether RyuJIT ever uses the red zone is UNVERIFIED.
  - Interrupt handlers must not allocate and must not run lazy class constructors.

## 6. Scheduler ↔ GC interaction

- **Runtime thread demand.** The runtime needs real threads: the finalizer thread, threadpool workers, timers and `Task` continuations. Map them 1:1 to kernel threads.
- **Suspension.**
  - The GC initiator sends an IPI.
  - Each CPU saves the interrupted context into the thread object and parks.
  - Threads that are already descheduled have saved contexts.
  - Stack roots come from GC info if the IP is in fully interruptible code. Otherwise, hijack the return address and resume the thread until it reaches a safe point.
- **Regions where GC suspension must not land.** Mark them with a per-CPU no-GC depth counter, or run them with interrupts off:
  - the scheduler itself;
  - IRQ handlers;
  - allocator and heap locks;
  - the GC itself.
- **The scheduler and IRQ paths must be allocation-free.** Enforce this with an analyzer plus a debug assert in the allocation helpers.
- **Reference schedulers:** xv6 (MIT), Astral (MIT, Limine + uACPI), SerenityOS (BSD-2), Hermit (MIT/Apache), Cosmos gen3 managed scheduler (stride, uniprocessor).

## 7. Drivers

- **Tier 0, console demo, all C# from spec:**
  - serial, GOP framebuffer, PS/2;
  - RTC, LAPIC/TSC timer;
  - PCI (CF8 then ECAM via MCFG);
  - static ACPI tables, MSI-X.
- **Tier 1, QEMU I/O.**
  - virtio-pci modern transport (`disable-legacy=on`), split virtqueues, then virtio-blk and virtio-net. About 1–2k lines total.
  - Specs: virtio 1.2 (OASIS CS) and 1.3 (CSD01).
- **Tier 2, real hardware:** NVMe → AHCI → e1000e → xHCI with HID boot protocol (hardest).
- **Porting strategies (detail in the plan):**
  - **Clean-room C# from spec**, reading permissive drivers. This is the default.
  - **Mechanical translation.** ClangSharp, CppSharp and c2cs produce bindings only. Hebron translates bodies but is GPL-3.0. LLM-assisted translation works for small units, with review.
  - **Link C behind a shim** (DDE / LinuxKPI / rump / Haiku FreeBSD-compat). Large shims; breaks the "core in IL" goal.
  - **User-space drivers** (Redox, Fuchsia, Minix3). Needs IPC, MMIO and IRQ delegation, and an IOMMU.
  - **Rust crates via the C ABI** (rcore `virtio-drivers`, MIT). Needs a second toolchain.
- **Licenses:**
  - **Linux is GPLv2.** Use it for behaviour lookup only. Exception: virtio UAPI headers are BSD-style.
  - **Permissive sources:** FreeBSD/OpenBSD/NetBSD (BSD/ISC), Haiku (MIT), Redox (MIT), SerenityOS (BSD-2), Cosmos (BSD-3), MOOS (Unlicense).
- **Reusable C libraries (if ever linked):**
  - **ACPI:** uACPI (MIT).
  - **TCP/IP:** lwIP (BSD-3); smoltcp (0BSD, Rust).
  - **Filesystems:** FatFs (1-clause BSD); lwext4 (BSD-3 minus two GPL files).
  - **Avoid:** picoTCP (GPL).
- **DMA/MMIO in C#:**
  - DMA buffers come from the physical frame allocator, never the GC heap; pinning gives no physical contiguity.
  - Every register access goes through `Volatile.Read/Write` at the native width.
  - Map BARs UC and the framebuffer WC via PAT.
  - x86 DMA is coherent, so no cache flushes are needed. Skip the IOMMU in phase 1.

## 8. Testing tools

- **QEMU** (`-machine q35 -serial stdio -display none -no-reboot`):
  - **Exit codes:** `isa-debug-exit` (`(v<<1)|1`).
  - **Debugging:** `-s -S` gdbstub; `-d int,cpu_reset,guest_errors` (TCG only).
  - **Device tracing:** `-trace virtio_*` / `pci_nvme_*` / `usb_xhci_*`.
  - **Record/replay:** icount `rr=record/replay`, with reverse debugging.
  - **Fault injection:** `blkdebug` for disk errors; `filter-dump` for pcap.
- **CI.** Run both TCG (catches more) and KVM (real timing). GitHub-hosted runners can expose `/dev/kvm`.
- **Cosmos gen3 test model.** Test kernels run suites at boot, send a framed binary protocol over UART, and a host runner writes JUnit XML. About 2–5 s per suite.
- **JIT conformance and fuzzing.**
  - dotnet/runtime `src/tests` (JIT/GC/EH tests).
  - Fuzzlyn: random C# programs, differential results versus the host.
  - Antigen (UNVERIFIED availability).
- **Debugging JIT-ed code with GDB.** Implement GDB's JIT interface (`__jit_debug_register_code`), the same mechanism LLVM ORC and CoreCLR's perf maps rely on (UNVERIFIED for clrjit specifically).

## 9. Measured: NativeAOT runtime import surface (11.0.0, 2026-11-25)

Measured from `microsoft.netcore.app.runtime.nativeaot.linux-x64/11.0.0`: the undefined symbols of `libRuntime.WorkstationGC.a`, `libRuntime.VxsortDisabled.a` and `libstandalonegc-disabled.a`, minus those defined by `libaotminipal.a`, `libeventpipe-disabled.a` and `libstdc++compat.a`.

- **No C++ runtime imports.** There is no `__cxa_throw` and no libstdc++; only `__cxa_atexit`.
- **111 libc/pthread functions:**

| Group | Count | Members / notes |
|---|---|---|
| threads/sync | 34 | `pthread_create`, mutex, cond (`timedwait`, `setclock`), rwlock, keys, `pthread_getattr_np`/`attr_getstack`, `sched_getaffinity`/`getcpu`/`yield` |
| memory | 10 | `mmap64`, `munmap`, `mprotect`, `madvise`, `malloc`/`free`, `mem*` |
| signals | 5 (+ `pthread_kill`, `pthread_sigmask`) | `sigaction`, `__libc_current_sigrtmin`. GC activation/hijack: the handler reads a Linux `ucontext_t`. |
| time | 3 | `clock_gettime`, `clock_nanosleep`, `nanosleep` |
| files/dirs | 17 | stdio for diagnostics; `/proc`, `/sys`, cgroup reads; `opendir` |
| process | 15 | `fork`/`execv`/`waitpid` (crash-dump helper; stub as failing), `sysconf`, `sysinfo`, `getrlimit64`, `getenv`, `syscall` (membarrier) |
| dynamic loading | 5 | `dl_iterate_phdr` (unwind tables), `dladdr`, `dlopen`/`dlsym` (stub), `__tls_get_addr` (runtime TLS) |
| strings/format | 20 | `str*`, `snprintf`/`vsnprintf`/`asprintf`/`sscanf`, `log` |
| errors | 2 | `__errno_location`, `__stack_chk_fail` |

- **Managed callbacks the corelib must export:** `RhThrowEx`, `RhThrowHwEx`, `RhRethrow`, `RhpCidResolve`, `RhExceptionHandling_FailedAllocation`, `RhpCalculateStackTraceWorker`, `ProcessFinalizers`.
- **Compiler-emitted data:** `g_compilerEmbeddedKnobsBlob`, `g_compilerEmbeddedSettingsBlob`, `g_requiredCpuFeatures`, `DotNetManagedContractDescriptor`.

**Implication for M2.** The prebuilt runtime can be linked into the kernel unchanged if the kernel provides these ~110 functions. Many of them can be stubs that fail cleanly: `fork`/`exec`/`dlopen`/`opendir`, and file reads of `/proc`. The genuinely hard part is narrow: GC suspension through `pthread_kill(SIGRTMIN)`, where the handler expects Linux signal-frame and `ucontext_t` semantics, plus TLS through `__tls_get_addr`. See the plan's open decision 13.

## 10. Measured: freestanding RyuJIT build (spike S1, 2026-11-26)

Spike S1's `build.sh` (since deleted) compiled the x64 JIT (`v11.0.0`, 107 sources) with kernel flags (`-mcmodel=kernel`, no red zone, no PIC, no stack protector). Every source compiles unchanged. The combined object imports 125 symbols:

| Group | Count |
|---|---|
| libm | 48 |
| GC-info encoder (upstream `gcinfo/`) | 20 |
| C++ exception runtime (libunwind/libc++abi subset) | 12 |
| PAL/utilcode shims | 10 |
| libc strings/stdio/printf | 31 |
| minipal | 4 |

Details and the provisioning plan are in [S1-Spike.md](../2-runtime/code/jit-native/S1-Spike.md). The JIT's EE side (`CorInfoImpl` + ILC type system) needs the full BCL, which places "real CoreLib in the kernel world" on M4's critical path.

## 11. Measured: the real System.Private.CoreLib contract (2026-11-26)

A NativeAOT static-library probe was built with the stock SDK (`PublishAot`, `NativeLib=Static`, invariant globalization). It exercises `List`, `Dictionary`, `StringBuilder`, string interpolation and formatting, `Span`, exceptions, `lock` and `Thread`. Its object file imports 135 symbols:

- **74 `Rh*` runtime entry points.** The kernel's managed runtime already implements about 45 of them (allocation, dispatch, exception dispatch, module sections, handles, GC queries). The rest are mostly small queries and thread hooks: `RhGetProcessCpuCount`, `RhGetDefaultStackSize`, `RhSetThreadExitCallback`, `RhpGcPoll`, `RhpTrapThreads`, `RhNewString`, `RhFindBlob`, dependent handles, `RhSuppressFinalize`.
- **57 `SystemNative_*` functions: the BCL's OS ABI** (plan §4.6 A):
  - memory (`Malloc`, `AlignedAlloc`, `MMap`);
  - low-level monitors and futexes (`LowLevelMonitor_*`, `LowLevelFutex_*`) and `CreateThread`;
  - time (`GetTimestamp`, `GetSystemTimeAsTicks`), random bytes, `GetEnv`, errno conversion;
  - file and directory calls (`Open`, `Stat`, `Read`, …), which can fail cleanly until a VFS exists.
- **`__tls_get_addr`.** Thread statics. In a static link, lld relaxes these to FS-relative local-exec accesses, so each kernel thread needs an FS base that points at its own copy of the TLS template.
- **`memmove`, `memset`, `__security_cookie`.**

**Consequence.** The kernel world can switch to the real CoreLib by building the kernel as an ordinary NativeAOT static library (stock MSBuild pipeline, full BCL) and linking its object file with the kernel's asm and runtime. The cost: the kernel must stop using CoreLib internals through `InternalsVisibleTo`, and keep its own copies of the runtime data layouts (MethodTable, ExInfo, ...), as in M2 step 1.

## 12. Sources (primary)

- dotnet/runtime: `src/coreclr/inc/{corjit.h,corinfo.h,corjithost.h,jiteeversionguid.h}`, `src/coreclr/tools/Common/JitInterface/`, `src/coreclr/tools/aot/jitinterface/`, `src/coreclr/gc/{gcinterface.h,gcinterface.ee.h,env/gcenv.os.h,wasm/gcenv.cpp,sample/}`, `src/coreclr/nativeaot/{Runtime,Runtime.Base,Test.CoreLib,System.Private.TypeLoader}`, `src/coreclr/interpreter/`, `docs/design/coreclr/botr/{guide-for-porting.md,threading.md}`
- dotnet/corert (archived): `src/System.Private.Jit`, `src/System.Private.Interpreter`
- Cosmos gen3 docs: https://cosmosos.github.io/articles/dev/garbage-collector.html, https://valentinbreiz.github.io/nativeaot-patcher/articles/dev/{scheduler,testing,garbage-collector-gcinfo}.html, https://valentinbreiz.github.io/nativeaot-patcher/articles/dev/build/kernel-compilation-steps.html
- https://github.com/nifanfa/MOOS, https://github.com/nifanfa/BootTo.NET, https://github.com/MichalStrehovsky/zerosharp, https://github.com/bflattened/bflat, https://github.com/jncronin/tysos
- Singularity: https://www.microsoft.com/en-us/research/wp-content/uploads/2016/02/osr2007_rethinkingsoftwarestack.pdf, https://www.microsoft.com/en-us/research/publication/deconstructing-process-isolation/
- Midori: https://joeduffyblog.com/2015/12/19/safe-native-code/
- JX: https://www.usenix.org/legacy/event/usenix02/full_papers/golm/golm.pdf, KaffeOS: https://www.usenix.org/legacy/events/osdi2000/full_papers/back/back_html/index.html
- Spectre and in-process isolation: https://arxiv.org/abs/1902.05178
- Limine: https://github.com/Limine-Bootloader/Limine, protocol https://github.com/limine-bootloader/limine-protocol/blob/trunk/PROTOCOL.md
- uACPI: https://github.com/uACPI/uACPI
- virtio: https://docs.oasis-open.org/virtio/virtio/v1.2/virtio-v1.2.html
- QEMU: https://www.qemu.org/docs/master/system/replay.html
- Haiku .NET port: https://haiku-os.org/blog/trungnt2910/2023-08-20_gsoc_2023_dotnet_port_final_report
- Driver references: https://github.com/redox-os/drivers, https://github.com/rcore-os/virtio-drivers, https://github.com/CosmosOS/Cosmos

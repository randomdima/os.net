# os.net — Plan

A minimal x86_64 operating system where .NET is the native platform. The core is written in C#, so IL takes the place of assembly. The kernel hosts the VM runtime, and applications are plain IL assemblies that the kernel loads, JIT-compiles and runs. The first target is a console on QEMU, and nothing else matters yet.

Research, sources and verification status: [OS-Research.md](OS-Research.md). Paths cited below are in dotnet/runtime unless stated otherwise.

---

## 1. Problem and context

- **Today .NET is always a guest.** The runtime sits on a host OS through a PAL (`pthread`, `mmap`, signals, `/proc`), and the BCL reaches the OS through `libSystem.Native`. Running it on a new OS normally means rebuilding a near-POSIX surface. The Haiku port took thousands of lines plus about 20 kernel patches. That is the opposite of a minimal OS.
- **We want the inverse.** The OS exists *for* .NET:
  - IL is the executable format. There is no ELF/PE loading of user programs and no POSIX or Linux/Windows ABI.
  - Kernel services, drivers and the scheduler are C#.
  - The execution engine (type loader, JIT, GC, exception handling) is part of the kernel.
- **Per-app NativeAOT is rejected as the app model.** It was considered and dropped, because it turns every app into a native binary with its own runtime copy. MOOS took that route and it gave no type sharing and no safety.
- **One constraint is unavoidable.** Before the first instruction runs, something must translate the kernel's own IL into machine code. Every runtime-as-OS precedent does this with a host-side *boot-image writer*: Jikes RVM, JNode, Singularity's Bartok, Cosmos, Tysos. We use stock ILC (the NativeAOT compiler) **only in that role**, as the "assembler" for the boot image. Applications never go through it.

## 2. Goal and success criteria

**The demo is done when, on QEMU (`q35`, 1–4 vCPUs, 256 MiB RAM, KVM and TCG):**

1. It boots to an os.net console prompt in under 3 s (KVM). Output goes to the framebuffer and serial, and input comes from the PS/2 keyboard and serial.
2. `run hello.dll` executes an assembly produced by an **unmodified `dotnet build`** (`net11.0`, no special SDK) and loaded from the boot ramdisk.
3. Apps can use the following, with reasonable behaviour:
   - `Console` write, `ReadLine` and `ReadKey`;
   - strings and formatting, collections, LINQ;
   - generics and interface/virtual dispatch;
   - exceptions, including `NullReferenceException` raised from hardware faults;
   - `Thread`, `Monitor`, `Task`/`async`, `Timer`;
   - `Stopwatch`, `DateTime` (UTC), `Math`, `Span`;
   - GC under sustained allocation pressure.
4. An unhandled exception or crash in an app ends that app. The shell reports it and keeps running.
5. The agreed conformance subset passes at or above an agreed threshold (proposed: 90% of the selected `src/tests` JIT/GC/EH/threading tests). The subset is defined in M5.
6. CI boots the image and runs all test layers headless on every change.

**Non-goals for the demo:**
- networking and files on disk (persistent storage is M7);
- globalization (`InvariantGlobalization` semantics);
- `Reflection.Emit`;
- security isolation between apps;
- real hardware, multiple users, GUI.

## 3. Architecture overview

```
┌──────────────────────────────────────────────────────────────────┐
│ App domains (IL): app.dll + BCL IL + System.Private.CoreLib IL   │
│   (NativeAOT flavour), loaded from ramdisk/disk, JIT-compiled    │
├──────────── os.net ABI: P/Invoke surface implemented in C# ──────┤
│ Execution Engine (C#): metadata loader · type builder ·          │
│   JIT host (CorInfoImpl-based) · code manager · domain manager   │
│ Kernel services (C#): scheduler · memory · console · VFS ·       │
│   driver framework · drivers                                     │
│ Kernel world: kernel C# + CoreLib, compiled into the boot image  │
│   by ILC; NativeAOT runtime (GC, EH, stackwalk, thread store)    │
│   running on a kernel PAL implemented in C#                      │
│ Vendored native, reused not authored: clrjit, NativeAOT runtime  │
│   C++, LLVM libunwind + libc++abi, small freestanding libc       │
│ asm shim (small): entry, ISR/IPI stubs, context switch,          │
│   privileged instructions                                        │
├──────────────────────────────────────────────────────────────────┤
│ Limine (BIOS+UEFI) · x86_64 (QEMU q35 → real hardware later)     │
└──────────────────────────────────────────────────────────────────┘
```

**Authored code is C#**, apart from the asm shim and thin glue. The native components are reused upstream code, the same way firmware is reused.

## 4. Options considered

### 4.1 How the IL core becomes machine code (bootstrap)

| Option | Verdict |
|---|---|
| **A. Stock ILC as boot-image writer** (Cosmos gen3 pattern): kernel C# → ILC → ELF object → `ld.lld` with a linker script → Limine | **Recommended.** Proven and maintained, with optimising RyuJIT codegen and the real CoreLib. It is a pure build tool: apps never see it. |
| B. Write our own IL→x64 compiler (IL2CPU, I3L, tysila, MOSA style) | Rejected. Every precedent stalled on compiler quality and completeness (Cosmos dropped IL2CPU for this reason). |
| C. Make the kernel C++ (port the CoreCLR VM) and run IL on top | Rejected. The core would not be IL, and the CoreCLR VM needs a large Win32-like PAL. |

**Long-term closure:** ILC is itself a .NET program. Once the EE can run large apps, ILC can run *on os.net* and rebuild os.net's boot image. This is the Jikes-style metacircular end state and an optional milestone (M9).

### 4.2 Runtime substrate for the kernel world (GC, EH, stackwalk)

| Option | Verdict |
|---|---|
| A. Reuse the NativeAOT C++ runtime (`src/coreclr/nativeaot/Runtime` + `src/coreclr/gc`), either prebuilt against a kernel "runtime libc" or rebuilt with an os.net PAL | **Rejected (2026-11-25).** Measured in OS-Research.md §9: the prebuilt runtime needs about 110 libc/pthread functions and Linux signal/`ucontext_t` semantics for GC suspension. A source build avoids the Linux shape but leaves the system's core in C++ beside the kernel, as a dotnet/runtime fork. Neither fits a pure .NET system. |
| **B. Managed runtime in C#.** Reuse NativeAOT's C# runtime layer (`Runtime.Base`: casting, interface dispatch, two-pass exception dispatch; MIT). Write in C#: the allocator, the GC, the stack-frame iterator (unwind info plus GC info decoding) and the thread store. | **Recommended (chosen 2026-11-25).** One language from the scheduler to the JIT host. **The kernel owns thread suspension:** the GC asks the scheduler to stop threads and reads their saved contexts, with no signals or hijack emulation. The unwinder and GC-info decoding are verifiable on the host against ILC output. Cosmos gen3 demonstrates the route. **Cost:** GC quality starts low (non-moving mark-sweep, conservative stack roots), and precision and compaction are later work. |
| C. Minimal corelib without GC (zerolib/MOOS) | Rejected. No GC, no EH, and it cannot host apps. |

### 4.3 Execution engine for IL apps

| Option | Verdict |
|---|---|
| **A. In-kernel RyuJIT driven by a managed EE built on ILC's own `CorInfoImpl` + TypeSystem.** This is CoreRT's "JIT mode" revived on current code. | **Recommended.** Reuses the exact compiler and object model the boot image already uses, so JIT-ed and AOT code interoperate under one runtime. The host contract is small (`ICorJitHost`) and the EE side already exists in C# (`tools/Common/JitInterface`). Main risk: building clrjit freestanding (C++ exceptions, PAL stub). Gated by spike S1. |
| B. IL interpreter written in C# | Fallback, or an optional tier-0. Simple and fully managed, but slow, and it is a second execution model to keep correct. The CoreCLR interpreter *compiler* (`src/coreclr/interpreter`) speaks the same JIT-EE interface, so a C# executor could reuse it. |
| C. Port the CoreCLR VM + JIT | Rejected (see 4.1 C). |
| D. Install-time AOT on device (Singularity style, ILC running in the OS) | Later optimisation, not the base model. It needs A working first, and per-app images bring back the duplicated-runtime problem unless the type universe is shared. |

### 4.4 Type-universe model (key early decision; spike S2 decides)

| Option | Trade-off |
|---|---|
| **A. Per-domain universe.** Each app domain loads its own CoreLib/BCL from IL. Its types are distinct from the kernel's and from other domains'. All universes share one runtime and one GC heap. | **Recommended target.** No mapping between AOT boot-image types and ECMA metadata. Matches the Singularity, JX and KaffeOS lesson (no shared objects, independent teardown). Cost: CoreLib startup code is JIT-ed per domain. A hello world is probably hundreds to low thousands of methods; measure it in S2. Relies on the NativeAOT runtime handling multiple class libraries (`GetRuntimeException`-style classlib callbacks). That support needs verification. |
| B. Shared universe. Apps bind to the kernel's precompiled CoreLib types. | Faster startup and less memory. Needs the boot image to keep full metadata, untrimmed framework code, and a robust AOT-type ↔ ECMA-token mapping. That mapping is the part CoreRT never finished. Kernel and app objects can mix, which weakens isolation. |

### 4.5 Protection model

| Option | Verdict |
|---|---|
| **A. Ring 0, single address space, trusted apps** | **Recommended for the demo.** No mode switches and the simplest kernel. Honest limitation: CoreLib and ordinary apps use `unsafe`/`Unsafe`, and Spectre defeats in-process confidentiality, so this is **not** a security boundary. Fault containment (crash ⇒ domain teardown) is still a goal. |
| B. Ring 3 per domain with its own page table | Later, behind the same ABI. Keep every app→kernel transition behind one boundary so this move stays local. |
| C. Verified-IL software isolation (Singularity) | Later research. Needs load-time IL verification and a sealed app model. |

### 4.6 os.net ABI (how BCL IL reaches the kernel)

| Option | Verdict |
|---|---|
| **A. Implement the subset of `libSystem.Native`-shaped exports that the BCL actually reaches, in C#**, and resolve app P/Invokes to kernel implementations | **Recommended.** BCL IL is used unmodified. The surface is curated and discovered incrementally: an unresolved P/Invoke fails loudly with its name. This borrows *function shapes*, not Linux: there are no syscall numbers, no ELF and no POSIX semantics beyond what each function's contract needs. |
| B. Substitute whole assemblies, e.g. an os.net `System.Console` with the same public surface, through the EE's binder | Complementary. Use it where the Unix implementation drags in too much, for example terminfo/termios in `ConsolePal.Unix`, or `/usr/share/zoneinfo` in `TimeZoneInfo`. |
| C. Fork dotnet/runtime with a new `TargetOS` | Not for the demo. Heavy maintenance, though it is the clean path if os.net outgrows A and B. |

App-supplied native libraries are refused: there is no native code in os.net apps.

### 4.7 Boot

**Limine** (BSD-2) is recommended. It provides higher-half ELF loading, HHDM, memory map, framebuffer, AP start, modules for the ramdisk, RSDP and TSC frequency, and it boots BIOS and UEFI from one hybrid ISO.

The alternatives are rejected:
- **Multiboot2/GRUB** needs our own long-mode trampoline and SMP start.
- **A raw UEFI app** works for a spike only. It is UEFI-only and needs our own ExitBootServices and AP start.

## 5. Key design decisions and constraints

### 5.1 Two worlds, one runtime
- **Kernel world.** C# compiled into the boot image. It can use CoreLib and the BCL subset that ILC compiles in.
- **App world.** Domains of JIT-ed IL.
- **Both run on one NativeAOT runtime instance and one GC heap** for the demo.
- **The ABI between them copies data.** Kernel code never stores references to app objects, and apps never receive kernel objects. This keeps domain teardown and the later move to ring 3 or per-domain heaps tractable.

### 5.2 Kernel-world coding rules (enforced, not advisory)
- **Interrupt handlers, the scheduler core, the allocator slow path, the PAL suspension path and the panic path:**
  - **no GC allocation**, no lazy static constructors, no exceptions, no locks that GC-suspendable code can hold;
  - enforced by a Roslyn analyzer on marked types/methods, plus debug asserts in the runtime allocation helpers keyed on per-CPU state.
- **Hardware access goes through a narrow C# facade over the asm shim** (port I/O, MSRs, CR registers, `cpuid`, `invlpg`, `hlt`, XSAVE). The same facade is the seam for host unit tests.
- **MMIO** uses `Volatile` accesses at the register's native width. Register structs are never copied.
- **DMA memory comes from the physical frame allocator.** It is never on the GC heap.
- **Interrupt entry:**
  - full register and XSAVE state is saved;
  - RSP stays 16-byte aligned;
  - stacks switch away from the interrupted stack (IST or the stub switches), because interrupts do not move the red zone in ring 0;
  - native code is built `-mno-red-zone`.

### 5.3 CPU feature and SIMD policy
- Enable SSE/XSAVE in the asm shim before any managed code runs.
- XSAVE/XRSTOR eagerly on context switch, sized from CPUID.
- **The JIT ISA level and the boot-image ILC target must never exceed the state the kernel saves.** Start at x86-64-v2 (no AVX). Raise to v3 only once AVX state save is tested.

### 5.4 Memory
- Higher-half kernel. Keep Limine's HHDM for physical access.
- Kernel page tables are our own, with NX, guard pages under every thread stack, and PAT (UC for MMIO, WC for the framebuffer).
- Three allocators with separate responsibilities:
  - **physical frame allocator** for DMA, page tables and stacks;
  - **kernel virtual-range allocator**;
  - **the GC heap**, which asks the PAL for large ranges. Its reserve/commit can be backed eagerly, as in the WASM `gcenv`. Real decommit is an optimisation.
- Out-of-memory is fatal only for the requesting domain when possible.

### 5.5 Scheduler (C#)
- **Thread model.** Kernel threads map 1:1 to runtime threads. App, finalizer, threadpool and timer threads are all ordinary kernel threads tagged with their domain.
- **Preemption.** Preemptive with a timer tick: TSC-deadline one-shot, programmed to the earlier of quantum end and the next sleeper. Preemption may land anywhere in managed code; GC correctness comes from suspension (5.6), not from cooperative-only switching.
- **Phases:**
  1. uniprocessor round-robin;
  2. priority classes (deferred interrupt work > GC/finalizer > app);
  3. per-CPU run queues with IPI wake-up and simple work stealing.
- **Idle** is `hlt` with interrupts enabled.
- **Wait primitives.** The runtime's PAL needs mutexes, condition variables/events, sleeps and thread exit. These are implemented directly on kernel wait queues; there is no futex syscall, because this is the kernel.
- **Pluggability.** Scheduling policy sits behind an interface so it can be swapped and host-tested. The context-switch mechanism is in the asm shim.
- **Stack overflow.** Detected through the guard page. It terminates the domain and never panics the kernel.
- **SMP step (M6), as built so far and next.** Done: APs start through Limine's MP request with their own GDT, TSS and IST stacks, and per-CPU state is reached through the GS base (current thread, idle thread, handler nesting). Next, in order, each kept green on `-smp 4`:
  1. *Kernel lock.* `InterruptGuard` is today's mutual exclusion: interrupts off on one CPU. It becomes interrupts off plus one global spinlock, owned by a CPU with a per-CPU recursion depth. The interrupt dispatcher takes it for the whole handler. A context switch happens with the lock held: it stays with the CPU, and each thread's own depth is saved and restored with its context. This is coarse but correct; finer locks come later where contention shows.
  2. *Scheduling on APs.* Each AP adopts its start stack as its idle thread, starts its LAPIC timer, and takes threads from the shared run queue. Only the BSP's tick advances time and wakes sleepers. An idle CPU is woken by IPI when a thread becomes ready.
  3. *Stopping CPUs for collections.* The collecting CPU holds the lock and sends a stop IPI. Every other CPU, whether in the IPI handler or spinning for the lock, records its current stack pointer in its running thread and acknowledges. The collector waits for all acknowledgements, then scans those stacks from the recorded pointers, as it already scans the stacks of threads that are not running.
  4. *TLB shootdown.* Unmapping kernel ranges (stack and code-heap frees) broadcasts an invalidation IPI.

### 5.6 GC suspension and hardware faults
- **Suspension (managed runtime, §4.2 B).** The GC asks the scheduler to stop every other thread. Threads that are not running already have saved contexts. On SMP, running threads are stopped by IPI, and the handler saves the interrupted context into the thread object. No signals and no return-address hijacking are needed while stack roots are conservative. Precise roots later require stopping at GC safe points, via GC poll or hijack driven directly by the scheduler.
- **`FlushProcessWriteBuffers`** becomes an IPI broadcast.
- **Bring-up order:**
  1. conservative stack reporting (`FEATURE_CONSERVATIVE_GC`, supported by NativeAOT);
  2. precise reporting.
  
  Cooperative-polling-only mode (as WASM uses) is the fallback if IPI hijack proves unstable.
- **Hardware faults inside managed code** go to the runtime's hardware-exception path:
  - `#PF` at a low address → `NullReferenceException`;
  - `#DE` → `DivideByZeroException`.
  
  Faults elsewhere are kernel panics, with a managed and native stack dump over serial.

### 5.7 Execution engine
- **Pipeline.**
  - Metadata: `System.Reflection.Metadata` plus ILC's `TypeSystem/Ecma`.
  - Type building: field layout, vtables, interface maps and generic dictionaries, using NativeAOT's `MethodTable` format.
  - JIT: RyuJIT through a `CorInfoImpl`-derived host.
  - Code manager: publishes code with unwind info, GC info and EH info so the runtime's stackwalker, GC and EH treat JIT-ed frames like AOT frames.
  - Lazy compilation: methods compile on first call through stubs.
- **Corelib for apps** is the NativeAOT flavour of `System.Private.CoreLib` IL, which ships in the ILCompiler package's `framework/` folder. It is the one designed for this runtime's `RuntimeImport`s and ILC intrinsics. The rest of the BCL is the standard `linux-x64` runtime-pack IL, carried on the ramdisk.
- **Version pinning.** Pin one dotnet/runtime release tag (.NET 11.0.x) for every vendored piece. The JIT-EE GUID, the `MethodTable` layout and CoreLib internals must match exactly. Upgrading .NET is an explicit project task, never incidental.
- **Debug support.** Register JIT-ed code with GDB's JIT interface, and keep a symbol map for the boot image.

### 5.8 Console
- **Output.** Serial (16550) first, used for logs and the test transport. Then a C# framebuffer text renderer with a PSF2 font and a minimal ANSI subset.
- **Input.** PS/2 keyboard (scancode set 1) and serial, decoded into key events with modifiers, which back `ReadKey`. Line editing (echo, backspace, history later) lives in the kernel console, which backs `ReadLine`.
- **Shell.** The shell is itself an IL app. Kernel-built-in commands exist only for recovery.

### 5.9 Licensing
- Use **MIT** for os.net, matching dotnet/runtime.
- Allowed vendored components: Limine (BSD-2), uACPI (MIT), LLVM libunwind/libc++abi (Apache-2.0 with LLVM exception), and a permissive libc (picolibc or mlibc; see open decisions).
- **No GPL code is copied or linked.** Linux source may be read for device behaviour only.
- Ship a `THIRD_PARTY_NOTICES` file from the first vendored component onward.

## 6. De-risking spikes (before committing to M4)

Run these in parallel with M0–M2. Each ends in a written go/no-go.

- **S1 — freestanding clrjit.** *Status (2026-11-26): go.* The JIT builds with kernel flags and needs 125 symbols from known, permissively licensed sources. It runs inside the QEMU kernel, driven by a C# `ICorJitInfo`, and compiles IL methods that the kernel tests then execute (`spikes/s1-clrjit/README.md`). C++ exceptions are not needed yet: JIT failures panic. Build clrjit (pinned tag) as a static library against a stub PAL/CRT plus LLVM libc++abi and libunwind, with no host OS. Prove it compiles a method when driven through the JIT interface, first in a host harness with no libc dependencies, then inside the QEMU kernel. **No-go triggers:** C++ runtime size or unwinding in ring 0 proves intractable. In that case the fallback is a C# interpreter executor (4.3 B) and the JIT is revisited later.
- **S2 — EE on host.** On ordinary Linux, as a NativeAOT-compiled host process, load an IL assembly, build its types, JIT its methods with in-process RyuJIT, and run them. This validates the CoreRT-JIT-mode design on current code, without any kernel complexity. It also decides 4.4 (per-domain vs shared universe) and measures per-domain CoreLib JIT cost. **This harness becomes a permanent test layer** (section 9).
- **S3 — NativeAOT runtime on a kernel PAL.** Boot image with the real runtime and GC on stub PAL functions. GC initialises, allocates and collects on one CPU in QEMU.

## 7. Milestones

Sizing is a rough range for one experienced engineer, in person-weeks, and is intentionally wide. The demo (M0–M5) is roughly 7–13 person-months.

| # | Milestone | Exit criteria | Size |
|---|---|---|---|
| M0 | **Toolchain and first light** | Reproducible build container. Kernel C# → ILC → `ld.lld` → Limine ISO. Prints over serial in QEMU and exits through `isa-debug-exit`. CI runs it. | 1–2 |
| M1 | **CPU and memory** | Own GDT/TSS/IDT. CPU exceptions reach a managed panic with register dump and symbolised stack. Frame allocator, page tables, kernel VA allocator. LAPIC + TSC-deadline timer. XSAVE enabled. | 2–4 |
| M2 | **Runtime in the kernel** (S3 grows into this) | NativeAOT runtime and the real CoreLib on the kernel PAL. GC (conservative first), `try/catch/finally`, kernel threads, uniprocessor preemptive scheduler, wait primitives, IPI/self suspension. 10-minute kernel-world stress with no failure. | 6–12 |
| M3 | **Console** | Framebuffer text plus serial mirror, PS/2 and serial input, key events, kernel line editing, kernel log levels. | 1–2 |
| M4 | **EE I: hello.dll** (needs S1 + S2 go). *Exit criterion met (2026-11-26): an unmodified hello.dll prints through os.net's System.Console; see README for what the engine covers and what is still missing.* | Ramdisk with IL assemblies. Metadata loading, type building, RyuJIT in kernel, lazy compilation, os.net ABI for console output. Unmodified `hello.dll` prints. | 8–16 |
| M5 | **EE II: the demo**. *Status (2026-11-26): met except as noted. GC through JIT-compiled frames is conservative rather than precise; apps share one domain, and an app's crash ends the app (AppHost), not a domain; the conformance subset is os.net's own `apps/Bcl` (about 50 checks: collections, LINQ, generics, reflection, GC, finalizers, files), not yet the `src/tests` selection.* | Generics, interfaces, statics/cctors, EH across JIT-ed frames, precise GC through JIT-ed frames, threads/`Monitor`/`Task`/`async`/timers, `ReadLine`/`ReadKey`, domain teardown on crash. IL shell launching apps. Conformance subset defined and at threshold. | 8–16 |
| M6 | **SMP**. *Status (2026-11-26): threads run on all CPUs under one kernel lock; collections stop every CPU by IPI; tests green at -smp 4. TLB shootdown and per-CPU run queues remain.* | APs online, per-CPU run queues, IPIs, TLB shootdown, GC suspension across CPUs, precise suspension with hijack. Tests green at `-smp 1/2/4/8`. | 4–8 |
| M7 | **Storage**. *Status (2026-11-26): met, with polling instead of MSI-X. PCI over ECAM, virtio-pci, virtio-blk, FAT16/FAT32 read and write, a VFS behind `SystemNative_*`, so `System.IO.File` works; apps load from `/disk/apps`.* | PCI/ECAM, MSI-X, virtio-pci transport, virtio-blk, FAT (C# port, or FatFs behind the ABI), VFS → `System.IO.File`. Apps load from disk. | 3–6 |
| M8 | **Real hardware** | uACPI (shutdown/reset, `_PRT`), NVMe or AHCI, xHCI + HID boot keyboard. Boots on 1–2 lab machines from USB. | 6–12+ |
| M9 | **Optional** | virtio-net + a TCP/IP stack; persistent JIT code cache; ring-3 domains; per-domain heaps; ILC self-hosting on os.net. | open |

Dependency notes:
- M3 can overlap M2.
- S1/S2 run during M0–M2.
- M6 can start after M2 if staffing allows, but it doubles the debugging surface. Prefer to finish M5 on one CPU first.

## 8. Drivers

### 8.1 Driver framework
- **Manifests.** Drivers are C# classes with a declarative manifest (Singularity idea): matching PCI vendor/class IDs, required BARs, interrupt count, DMA needs.
- **Capabilities.** The framework enumerates buses, matches manifests and hands the driver capability objects rather than raw addresses:
  - an MMIO region;
  - an interrupt line (MSI-X vector);
  - a DMA pool;
  - a port range.
- **Why.** This keeps drivers testable, and it keeps a later move to isolated or user-mode drivers a refactor rather than a rewrite.
- **Interrupt work.** Handlers only acknowledge the device and signal a deferred-work thread, which does the real work with normal allocation rules.
- **Polling.** Polling mode is a first-class option for bring-up.

### 8.2 Priority
- **Console demo:** serial, framebuffer, PS/2, RTC, LAPIC/TSC timer, static ACPI tables (MADT, MCFG, HPET). Then PCI/ECAM and MSI-X (M7).
- **QEMU I/O:** virtio-pci modern transport, then virtio-blk, then virtio-net.
- **Real hardware:** NVMe → AHCI → e1000e → xHCI + HID.

### 8.3 Process for porting an open-source driver
1. **Confirm a QEMU device model exists** and decide the reference set.
2. **License gate.** Prefer specs plus permissive sources: Redox and the rcore `virtio-drivers` crate (MIT), Haiku (MIT), FreeBSD, OpenBSD and NetBSD (BSD/ISC), SerenityOS (BSD-2), Cosmos (BSD-3), MOOS (Unlicense). Linux (GPLv2) is for reading device behaviour and quirks only; do not translate its structure or code. Record the sources used.
3. **Write a short device note:** register map, initialisation state machine, queue/descriptor formats, interrupt and error semantics, known errata.
4. **Implement in C# against the driver framework.**
   - Translating code is acceptable from permissive sources only. Keep the original copyright notices in the file and in `THIRD_PARTY_NOTICES`.
   - Mechanical tools (ClangSharp/CppSharp/c2cs) are for generating struct and constant definitions, not logic.
   - LLM-assisted translation of small units needs line-by-line review against the spec.
5. **Bring up in QEMU with that device's trace events on.**
   - Polling first, then MSI-X.
   - Compare the trace against a reference OS running the same QEMU command line.
6. **Test** with fault injection (`blkdebug`, packet filters), stress and soak, and multiple queue depths.
7. **Validate on real hardware** and add a quirk table where needed.

**Linking C libraries.** This is allowed only where rewriting returns little: uACPI for AML, optionally FatFs and lwIP. They sit behind a narrow C# interface, compiled freestanding with the same flags as the other vendored native code.

**Rejected for now:**
- compatibility shims such as DDE, LinuxKPI or rump (large, and against the "core in IL" goal);
- user-space driver processes (they need ring-3 domains first).

## 9. Test strategy

What must be proven, layer by layer:

1. **Host unit tests (xUnit on stock .NET).** Pure-logic kernel components run on the host through the hardware facade seam:
   - frame and VA allocators, page-table builders;
   - scheduler policy, timer wheel/heap, ring buffers;
   - key decoding and line editing;
   - ACPI table parsing, FAT parsing.

   **Must prove:** logic correctness with fast feedback.
2. **EE-on-host harness (from S2).** The execution engine runs as a NativeAOT Linux process and executes IL test assemblies. Results are compared **differentially against stock CoreCLR** for the same assembly. This is where most EE bugs should be caught, with normal debuggers and sanitizers on the native parts.
3. **In-kernel test suites.**
   - Test-mode boot images run registered suites (discovered at build time by a source generator, not reflection).
   - Results go over serial in a framed format to a host runner that emits JUnit XML.
   - Pass/fail is reported through `isa-debug-exit`.

   **Must prove:** subsystems work on real (emulated) hardware semantics: interrupts, timers, paging, suspension.
4. **System tests.** Boot to the shell, drive it with scripted serial input (and QEMU `sendkey` for the PS/2 path), and compare output with golden files. Covers the demo criteria in section 2.
5. **Conformance.**
   - The selected subset of dotnet/runtime `src/tests` (JIT, GC, EH, threading) runs as IL apps on os.net, with the pass rate tracked over time.
   - Libraries tests come later; they need heavy reflection and xUnit hosting.
6. **Differential fuzzing.** Fuzzlyn-generated programs run on host CoreCLR and on os.net, and the outputs are compared. This catches JIT-host, GC-info and EH-registration bugs.
7. **Stress modes.**
   - GC stress: collect at every Nth allocation, and at safe points when supported.
   - Scheduler chaos: randomised quantum and preemption points.
   - Allocation pressure, long soak runs.
   - SMP variants (`-smp 1/2/4/8`).
8. **Determinism and diagnosis.**
   - QEMU icount record/replay for any flaky failure, so it can be replayed, debugged in reverse with GDB, and kept as a CI artifact.
   - Panic output always includes registers, the native stack and the managed stack.
9. **CI matrix.**
   - TCG and KVM; Debug and Release; 1 and 4 vCPUs.
   - Artifacts: ISO, serial logs, and replay files on failure.
10. **Real-hardware lab (M8).** Two or three machines with serial output where possible, USB/iPXE boot, and switchable power.

## 10. Risks and failure modes

| Risk | Impact | Mitigation |
|---|---|---|
| clrjit cannot be built freestanding at acceptable cost (C++ EH, PAL, CRT) | Blocks 4.3 A | Spike S1 first. Fallback: C# interpreter executor; revisit JIT later. |
| Reviving CoreRT JIT mode on current ILC code is larger than expected (type building, dictionaries, dispatch cells, statics, code manager) | M4/M5 slip | S2 on host first, with differential tests. Build incrementally behind the EE-on-host harness. |
| NativeAOT runtime does not support multiple class libraries / type universes cleanly | 4.4 A fails | S2 decides early. Fallback is 4.4 B (shared universe) with full metadata kept in the boot image. |
| JIT-EE interface and CoreLib internals change between .NET versions | Silent breakage on upgrades | Pin one release tag for every vendored piece. Upgrades are dedicated tasks gated by the full test matrix. |
| GC holes: wrong GC info or unwind registration for JIT-ed frames, or suspension at unsafe kernel points | Random memory corruption, hard to debug | Conservative mode first. GC stress. Differential fuzzing. No-GC regions enforced by analyzer and asserts. icount replay. |
| SIMD state corruption (AVX code with only SSE state saved) | Data corruption across context switches | ISA cap tied to saved state (5.3). Context-switch tests that check vector registers. |
| Red-zone or stack corruption on ring-0 interrupts | Sporadic crashes | IST or stub-switched stacks for all vectors. `-mno-red-zone` for native code. Verify RyuJIT behaviour in S1. |
| BCL Unix-isms (terminfo, termios, `/proc`, zoneinfo, environment) | Missing P/Invokes or wrong behaviour | Unresolved P/Invoke fails loudly with its name. Implement minimal semantics or substitute the assembly (4.6 B). Keep an inventory of the ABI surface. |
| Per-domain CoreLib JIT cost makes startup slow | Poor demo feel | Measure in S2. MinOpts for cold code. Later: persistent code cache or a shared-universe hybrid. |
| No real isolation in ring 0 / single address space | An app can corrupt the kernel | Documented demo limitation (trusted apps). ABI designed for a later move to ring 3. |
| Scope creep into drivers/networking | Demo never lands | Console-first criteria (section 2) are the gate. Drivers beyond Tier 0 start after M5. |
| Debuggability of JIT-ed code under QEMU | Slow bug fixing | GDB JIT interface, boot-image symbol map, managed stack traces in panics, EE-on-host harness for most EE work. |
| Single-maintainer bus factor (common failure of prior art) | Project stalls | Keep layers independently testable and documented. Prefer reuse over invention at every layer. |

## 11. Open decisions (deferred to implementation)

1. **Type-universe model.** Per-domain (recommended) or shared. Decided by S2 measurements.
2. **Freestanding C/C++ base for vendored native code.** picolibc, mlibc or a minimal in-house libc; how libm/printf are provided for clrjit; and whether C++ exceptions stay or the JIT's error trap is reworked.
3. **Kernel PAL implementation language.** C# `UnmanagedCallersOnly` exports (preferred), or a thin C layer forwarding to C#.
4. **Initial ISA level** for the boot image and JIT (x86-64-v2 proposed) and when to enable AVX.
5. **Boot-image CoreLib.** *Resolved 2026-11-26: the real CoreLib, through the stock NativeAOT pipeline (`NativeLib=Static`). The kernel implements its runtime contract and OS ABI.* Earlier note: *Narrowed 2026-11-26 (OS-Research.md §11).* Steps 1–6 of M2 run on NativeAOT's Test.CoreLib layer. The real CoreLib is reachable unchanged: its contract is 74 `Rh*` + 57 `SystemNative_*` + TLS. The remaining choice is how the kernel build consumes it; recommendation: the stock NativeAOT MSBuild pipeline producing a static object.
6. **Scope of the os.net ABI** and which BCL assemblies get substituted rather than served through it. Decide per failure, keeping an inventory.
7. **Interpreter.** Whether to build one at all (S1 fallback only, or a tier-0 for startup).
8. **Console rendering.** Own PSF renderer (proposed) or vendored Flanterm.
9. **GC long-term.** Stay on the reused GC or move to a C# GC behind `IGCHeap`. Revisit after M5.
10. **Ramdisk format** (tar/cpio-like) and **the image builder's form:** a standalone tool or `qq` tooling.
11. **Ring 3 and per-domain heaps.** Whether and when, after M5.
12. **Self-hosting (ILC on os.net).** Stretch goal; timing open.

13. ~~How the NativeAOT runtime meets the kernel (M2).~~ **Resolved 2026-11-25:** the managed runtime in C# (§4.2 B). The C++ runtime is not used.

## 12. Environment notes (observed 2026-11-25 on the dev host)

- **Present:** .NET SDK 11.0.100, gcc.
- **Missing:** qemu-system-x86_64, clang, ld.lld, xorriso, gdb, strace.
- The host looks like an immutable Fedora variant, so M0 should define a dev container or toolbox image with the full toolchain. CI should use that same image, so local and CI builds match.
- Native dependencies come from the default package sources and upstream release tags. Pin versions and record checksums.

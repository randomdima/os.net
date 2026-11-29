# 1-boot: the nucleus

The ahead-of-time compiled kernel: what brings the machine up and what the nucleus itself needs to run C#. It depends on nothing above it; [2-runtime](../2-runtime/README.md) adds the JIT world on top, and both compile into one image.

| Slice | Holds | Docs |
|---|---|---|
| `common/` | Logging, panic and crash diagnostics, profiler, digests, the in-image test harness | |
| `machine/` | Boot shim, linker script and Limine, boot modules and command line; x86-64 (GDT, IDT, APIC, SMP, FPU state); ACPI; time sources | [Interrupt-Path-Plan.md](machine/Interrupt-Path-Plan.md) |
| `memory/` | Physical frames, page tables, address space, TLB shootdown, native heap; the GC heap and upstream's standalone GC glue | |
| `runtime/` | The runtime contract (`Rh*`), MethodTables, modules, string data; hardware exceptions and unwinding | |
| `threading/` | Scheduler, run queues, locks, events, TLS | [Scheduling-Plan.md](threading/Scheduling-Plan.md) |
| `devices/` | PCI window and MSI-X, capabilities handed to the host, PS/2 and serial, the framebuffer console and line editor | [Keyboard-Input-Path.md](devices/Keyboard-Input-Path.md), [Keyboard-Code-Flow.md](devices/Keyboard-Code-Flow.md) |

`OsNet.Nucleus.csproj` builds this layer as one assembly, which the image (`2-runtime/OsNet.Kernel.csproj`) compiles in. It references nothing above it; where the nucleus must call the engine it calls through hooks the engine registers at start (`memory/gc/UnloadingHooks.cs`, `Panic.CheckedCodeName`). The recovery shell, which runs apps, lives with the image in `2-runtime/common/image`. Each slice keeps its in-image suites in `tests/image` and its stock-.NET unit tests in `tests/unit` (`common/tests` runs them).

## Image pipeline

C# → IL → x86_64 object (`dotnet publish`: stock NativeAOT, `NativeLib=Static`, x86-64-v2; NativeAOT's C++ runtime is not linked) → `ld.lld` with the asm shim and `1-boot/machine/boot/linker.ld` → Limine hybrid ISO (`xorriso`).

## Kernel-world rules

The kernel world runs the real System.Private.CoreLib and BCL on its own runtime. These rules apply to code compiled into the boot image. In the target architecture that is only the nucleus; app and host code is ordinary .NET. They are the nucleus coding rules that OS-Plan.md §5.1 refers to.
- **Garbage collection.** Upstream's generational, compacting GC (stop-the-world). Kernel-world finalizers do not run.
- **GC roots.** Only thread stacks, saved registers, TLS blocks, statics, GC handles and thread arguments are roots. Stacks, registers, TLS and thread arguments are scanned conservatively, which pins what they point at; everything else may move. An object referenced only from unmanaged memory must also be reachable from a root, and must not move under the code that holds its address: copy what native code keeps (as the engine does for RyuJIT), or pin it.
- **No GC under the kernel lock.** Code holding the kernel lock or a spinlock must not reach the GC's slow path (a managed allocation that refills, a lazy class constructor): that panics. Allocate before taking the lock.
- **Exceptions.** They work in thread context, including `NullReferenceException` and `DivideByZeroException` raised by CPU faults. An unhandled exception panics the kernel.
- **No managed code before module start.** Code that runs before `Modules.Initialize` must not touch reference-type statics; CoreLib's `InitializeModules` sets them up.
- **Faults with interrupts off.** A null dereference or division by zero inside an `InterruptGuard` section (or anywhere interrupts are disabled) panics instead of throwing: unwinding past the guard would leave the kernel lock held.
- **Threads.** In the kernel world, `System.Threading.Thread` is not wired to kernel threads (`SystemNative_CreateThread` is bound for apps only). Use `Scheduler.Create`. `lock`, `Monitor` and `[ThreadStatic]` work. A blocked thread costs about 9 KiB: stacks are committed as they grow.
- **Globalization** is invariant. The kernel world has no files: the file system is the host's.
- **Allocation-free paths.** None of these paths may use a GC allocation, a lazy class constructor, an exception, or a lock that GC-suspendable code can hold:
  - interrupt handlers;
  - the scheduler core;
  - the allocator slow path;
  - stop-the-world;
  - the panic path.
- **Lock order** (P4):
  1. the kernel lock;
  2. a wait object's spinlock;
  3. a CPU's timer lock;
  4. one run-queue lock.

  No thread switches while holding a lock, except the run-queue lock that the switch hands to the next thread.
- **Interrupts are off only for microseconds.** Interrupts may be off only:
  - inside IRQ-safe locks;
  - in the context switch;
  - in the idle loop's `sti; hlt`;
  - in interrupt handlers, which only acknowledge and signal.

  Everything else runs with interrupts on. Nothing measures interrupts-off time yet (Tech-Debt R24).
- **Interrupt entry** saves the full register and XSAVE state and keeps RSP 16-byte aligned. Native code is built `-mno-red-zone`.
- **Apps reach the nucleus only through the app ABI exports**, never through privileged entry points. The binder decides by the calling assembly (OS-Plan.md D19).
- **Hardware mechanisms cite their manual** (OS-Plan.md §5.2). Code that implements a privileged mechanism names the section it follows in the Intel SDM, AMD APM, ACPI or PCI specification, as virtio code cites the virtio specification. Such mechanisms include:
  - interrupt entry and EOI;
  - APIC and IPIs;
  - paging and TLB shootdown;
  - XSAVE;
  - SMP bring-up;
  - cross-modifying code;
  - ACPI tables.

  Where the code relies on behaviour the manual leaves open, or departs from its protocol, the comment says so (Tech-Debt E33).

Interrupt handlers have further constraints:
- They run with interrupts disabled, on the interrupted thread's stack (#DF, NMI, #MC and #PF use IST stacks; #PF because stacks grow by page faults).
- The timer handler, and any handler that wakes a thread on its CPU, may switch threads on return.
- They must not allocate or block. They take only IRQ-safe spinlocks (`Threading/SpinLock.cs`), or the kernel lock in device handlers: interrupts arrive only in code that holds neither. The kernel lock is never taken under a spinlock.

RyuJIT treats allocation helpers as free of observable side effects. It may reorder a `new` relative to neighbouring calls and loads, so runtime-internal counters cannot be used to observe individual allocations.

ILC devirtualises interface calls when whole-program analysis allows. Tests that must exercise runtime dispatch need receivers it cannot predict (see `TypeSystemTests`).

Open defects and cleanups of this layer: [Tech-Debt.md](Tech-Debt.md).

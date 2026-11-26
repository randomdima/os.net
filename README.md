# os.net

A minimal x86_64 operating system where .NET is the native platform: the kernel is C#, IL is the executable format, and the kernel hosts the runtime. See [OS-Plan.md](OS-Plan.md) and [OS-Research.md](OS-Research.md).

## Status

**M0 — toolchain and first light: done.**
- A C# kernel, compiled by ILC (used only as the boot-image writer), boots through Limine on BIOS and UEFI.

**M1 — CPU and memory: done.**
- Own GDT/TSS with IST stacks and a 256-vector IDT. Interrupt entry saves the full register and XSAVE state and dispatches to C# handlers.
- Unhandled exceptions panic with a register dump and a frame-pointer stack trace, which the host symbolises against the kernel ELF.
- A bitmap frame allocator, the kernel's own 4-level page tables (W^X kernel image, NX direct map), a kernel virtual-range allocator, and guard-paged stacks.
- TSC and a periodic LAPIC timer at 100 Hz.

**Deviation from plan:** the timer is periodic. TSC-deadline one-shot mode moves to the scheduler work in M2.

**M3 — console: done.**
- A framebuffer text console (Terminus 8×16, drawn through a RAM shadow buffer) mirrors all kernel output, alongside serial.
- Input comes from the PS/2 keyboard and the serial port, routed through the I/O APIC (ACPI MADT, honouring interrupt source overrides).
- Line editing feeds a built-in recovery shell: `help`, `echo`, `clear`, `mem`, `gc`, `threads`, `uptime`, `run`, `crash`, `poweroff`.
- `make run` opens the VM window at the shell.

**M2 — runtime in the kernel: done.** Decision: a managed runtime written in C#, with no NativeAOT C++ runtime (OS-Plan.md §4.2).
- [x] Object, array and boxing allocation on a walkable, on-demand-committed heap, plus asm write barriers.
- [x] Module initialisation: GC static bases (including pre-initialised data), eager and lazy class constructors, module initializers.
- [x] Casting, type tests, virtual and interface dispatch. The kernel world now builds on NativeAOT's managed runtime layer (`Runtime.Base` + `Test.CoreLib`, vendored unmodified in `third_party/dotnet-runtime`), whose native imports the kernel implements in C#.
- [x] Stack walking and exception dispatch. A C# DWARF CFI unwinder over ILC's `.eh_frame` and an EH clause decoder for ILC's unwind blocks support upstream's managed two-pass dispatcher: catch, filter, finally, rethrow, and exceptions thrown inside catch/finally/filter. `eh-trace` on the kernel command line logs the walk.
- [x] Threads and a preemptive round-robin scheduler (single CPU): kernel threads with guard-paged stacks, timer preemption, yield/sleep/join, events, and per-thread exception chains.
- [x] Mark-sweep GC: stop-the-world, non-moving, conservative stack roots (interior pointers via an object-start bitmap), precise tracing through GCDesc, free-list reuse with coalescing. Finalizers are not run yet.
- [x] Switch to the real CoreLib. The kernel is an ordinary NativeAOT static library over the full BCL (stock publish pipeline). The kernel implements CoreLib's runtime contract (`Rh*`) and the BCL's OS ABI (`SystemNative_*`: native heap, futex, low-level monitor, time, random, errno), plus per-thread TLS via the FS base.

**S1 — RyuJIT in the kernel: done.** RyuJIT (dotnet/runtime `v11.0.0`) is built with kernel flags into `libosnet-jit.a` and linked into the kernel image (`spikes/s1-clrjit/README.md`).

**M4 — execution engine: in progress.** The shell's `run smoke` and `run objects` commands run `apps/Smoke` and `apps/Objects` from the ramdisk. Both are ordinary IL `.dll`s.
- [x] Ramdisk: Limine modules carry the app world's framework as IL (NativeAOT's `System.Private.CoreLib`, `System.Runtime`) and the apps.
- [x] Type system: upstream ILC's `Internal.TypeSystem`, compiled unmodified into the kernel (`src/TypeSystem`), with ILC's NativeAOT field-layout rules. It loads ramdisk assemblies in place and follows type forwarders.
- [x] JIT-EE host in C# (`src/Kernel/Execution`). It covers methods, signatures, tokens, inlining and direct calls. Code goes to a double-mapped code heap (W^X).
- [x] Lazy compilation: each method has an entry cell that starts at a precode stub. The first call compiles the method and patches the cell.
- [x] Objects:
  - MethodTables for app types are built at run time in NativeAOT's dynamic-type format: vtable, interface list, GCDesc and generic composition.
  - Allocation, write barriers and string literals work.
  - Virtual calls go through the vtable. Value types get unboxing stubs.
  - JIT-compiled code sits within rel32 reach of the kernel image.
- [x] Statics and class constructors: non-GC statics in unmanaged memory, GC statics in pinned holder objects, RVA data in place, lazy and precise `.cctor` semantics through static-base helpers.
- [x] Interface dispatch: dispatch maps in app MethodTables, dynamic dispatch cells, and the kernel's `RhpInterfaceDispatch` and resolver (`CORJIT_FLAG_USE_DISPATCH_HELPERS`). Exact generic instantiations compile.
- [ ] Generics: shared canonical code and dictionaries; default interface methods.
- [x] Binding without IL: `[RuntimeImport]` binds to the app CoreLib's own `[RuntimeExport]`, else to a kernel export. P/Invokes bind to kernel exports by entry point (OS-Plan.md §4.6 A). The table is generated at build time (`tools/gen-export-table.sh`). App code already runs CoreLib (`GC.Collect`, `Environment.ProcessorCount`).
- [ ] Exceptions, which need unwind and EH info for JIT-compiled code.
- [ ] Unmodified `hello.dll` prints through `System.Console`.

## Prerequisites

- .NET SDK 11.0.100 (pinned in `global.json`).
- Fedora packages:

  ```
  qemu-system-x86-core edk2-ovmf xorriso clang lld llvm
  ```

  Optional: `gdb`, `qemu-img`, `mtools`, `dosfstools`, `cmake`, `ninja-build`.
- Fetched automatically on first build:
  - the ILCompiler package, pinned in `Makefile`;
  - Limine 12.11.1, pinned with SHA-256 in `tools/fetch-limine.sh`.

## Build and run

| Command | Effect |
|---|---|
| `make` | Build `build/osnet.iso` |
| `make run` / `make run-uefi` | Boot in QEMU; serial on the terminal |
| `make test` / `make test-uefi` | Headless boot of the test image (kernel command line `test`): runs the in-kernel suites and exits 0 iff all pass. On failure, panic stacks are symbolised. |
| `make host-test` | Host-side unit tests (`tests/HostTests`) for hardware-independent kernel logic |
| `make system-test` / `make system-test-uefi` | Boots the normal image and drives the kernel shell over serial (`tools/system-test.py`) |
| `make check` | Host tests, plus kernel and shell tests under BIOS and UEFI |
| `make run CMDLINE=crash` | Boot with a kernel command line. `crash` triggers a deliberate page fault to show the panic path. |
| `make debug` | Boot paused, with the GDB stub on `:1234` (`gdb build/kernel/osnet-kernel.elf -ex 'target remote :1234'`) |

KVM is used when `/dev/kvm` is accessible; otherwise QEMU falls back to TCG.

## Layout

```
apps/         IL apps for the ramdisk (plain SDK projects)
boot/         asm shim (entry, privileged instructions), linker script, Limine config
native/jit/   C/C++ glue that lets RyuJIT run in the kernel
third_party/  vendored data: Terminus font (OFL-1.1)
spikes/       reproducible feasibility spikes (S1: freestanding RyuJIT)
src/Kernel/   kernel (C#): Arch/X64, Memory, Runtime, Threading, Time, Console, Drivers, Platform, Execution, Diagnostics, Testing
src/TypeSystem/  upstream ILC type system and JIT-EE types, built from the pinned runtime sources
tests/        host-side unit tests (kernel sources compiled against the real BCL)
tools/        build, run and symbolisation helpers
```

## Pipeline

C# → IL → x86_64 object (`dotnet publish`: stock NativeAOT, `NativeLib=Static`, x86-64-v2; NativeAOT's C++ runtime is not linked) → `ld.lld` with the asm shim and `boot/linker.ld` → Limine hybrid ISO (`xorriso`).

## Kernel-world rules (current)

The kernel world runs the real System.Private.CoreLib and BCL on its own runtime.
- **Garbage collection.** Allocation works and garbage is collected (stop-the-world mark-sweep, non-moving). Finalizers do not run.
- **GC roots.** Only thread stacks, saved registers, TLS blocks, statics, GC handles and thread arguments are roots. An object referenced only from unmanaged memory must also be reachable from one of these.
- **Exceptions.** They work in thread context, including `NullReferenceException` and `DivideByZeroException` raised by CPU faults. An unhandled exception panics the kernel.
- **No managed code before module start.** Code that runs before `Modules.Initialize` must not touch reference-type statics; CoreLib's `InitializeModules` sets them up.
- **Threads.** `System.Threading.Thread` is not wired to kernel threads yet (`SystemNative_CreateThread`). Use `Scheduler.Create`. `lock`, `Monitor` and `[ThreadStatic]` work.
- **Globalization** is invariant. There is no file system.

Interrupt handlers have further constraints:
- They run with interrupts disabled, on the interrupted thread's stack (#DF, NMI and #MC use IST stacks).
- The timer handler may switch threads.
- They must not allocate, block, or take locks that interrupted code may hold.

RyuJIT treats allocation helpers as free of observable side effects. It may reorder a `new` relative to neighbouring calls and loads, so runtime-internal counters cannot be used to observe individual allocations.

ILC devirtualises interface calls when whole-program analysis allows. Tests that must exercise runtime dispatch need receivers it cannot predict (see `TypeSystemTests`).

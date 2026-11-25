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
- Line editing feeds a built-in recovery shell: `help`, `echo`, `clear`, `mem`, `gc`, `threads`, `uptime`, `crash`, `poweroff`.
- `make run` opens the VM window at the shell.

**M2 — runtime in the kernel: in progress.** Decision: a managed runtime written in C#, with no NativeAOT C++ runtime (OS-Plan.md §4.2).
- [x] Object, array and boxing allocation on a walkable, on-demand-committed heap, plus asm write barriers.
- [x] Module initialisation: GC static bases (including pre-initialised data), eager and lazy class constructors, module initializers.
- [x] Casting, type tests, virtual and interface dispatch. The kernel world now builds on NativeAOT's managed runtime layer (`Runtime.Base` + `Test.CoreLib`, vendored unmodified in `third_party/dotnet-runtime`), whose native imports the kernel implements in C#.
- [x] Stack walking and exception dispatch. A C# DWARF CFI unwinder over ILC's `.eh_frame` and an EH clause decoder for ILC's unwind blocks support upstream's managed two-pass dispatcher: catch, filter, finally, rethrow, and exceptions thrown inside catch/finally/filter. `eh-trace` on the kernel command line logs the walk.
- [x] Threads and a preemptive round-robin scheduler (single CPU): kernel threads with guard-paged stacks, timer preemption, yield/sleep/join, events, and per-thread exception chains.
- [x] Mark-sweep GC: stop-the-world, non-moving, conservative stack roots (interior pointers via an object-start bitmap), precise tracing through GCDesc, free-list reuse with coalescing. Finalizers are not run yet.
- [ ] Switch to the real CoreLib.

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
boot/         asm shim (entry, privileged instructions), linker script, Limine config
src/CoreLib/  kernel-world System.Private.CoreLib: vendored NativeAOT runtime layer plus the os.net overlay (OsNet/)
third_party/  vendored upstream code and data: dotnet/runtime v11.0.0 subset (MIT), Terminus font (OFL-1.1)
src/Kernel/   kernel (C#): Arch/X64, Memory, Runtime, Threading, Time, Console, Drivers, Platform, Diagnostics, Testing
tests/        host-side unit tests (kernel sources compiled against the real BCL)
tools/        build, run and symbolisation helpers
```

## Pipeline

C# → IL (`dotnet build`) → x86_64 ELF object (ILC, `--nativelib`, x86-64-v2) → `ld.lld` with `boot/linker.ld` → Limine hybrid ISO (`xorriso`).

## Kernel-world rules (current)

The kernel world has a collected heap, initialised statics, casting, dispatch, exceptions and threads:
- **Allocation (`new`) works and garbage is collected** (automatically every 16 MiB, or more as live data grows). It is forbidden in interrupt handlers.
- **Objects referenced only from unmanaged memory are not roots.** Only thread stacks, saved registers, statics, GC handles and thread arguments are; keep such objects reachable from one of those.
- **Exceptions work in thread context, not inside interrupt handlers.** An unhandled exception panics the kernel. In managed thread code, null dereferences raise `NullReferenceException` and integer division by zero raises `DivideByZeroException`, as in .NET. Other CPU faults panic.
- **No `[ThreadStatic]`, finalizers, or generic virtual methods** (those need the type loader).
- **The system module is minimal** (Test.CoreLib): no `List<T>`, no string formatting, no `Span<T>` helpers.

Interrupt handlers have further constraints:
- They run with interrupts disabled, on the interrupted thread's stack (#DF, NMI and #MC use IST stacks).
- The timer handler may switch threads.
- They must not allocate, block, or take locks that interrupted code may hold.

Shared kernel state is protected by `InterruptGuard` (interrupts off), which is sufficient on one CPU. Class constructors are not yet thread-safe.

RyuJIT treats allocation helpers as free of observable side effects. It may reorder a `new` relative to neighbouring calls and loads, so runtime-internal counters cannot be used to observe individual allocations.

ILC devirtualises interface calls when whole-program analysis allows. Tests that must exercise runtime dispatch need receivers it cannot predict (see `TypeSystemTests`).

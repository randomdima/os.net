# os.net

A minimal x86_64 operating system where .NET is the native platform: the kernel is C#, IL is the executable format, and the kernel hosts the runtime. See [OS-Plan.md](OS-Plan.md) and [OS-Research.md](OS-Research.md).

## Status

**M0 — toolchain and first light: done.**
- A C# kernel, compiled by ILC (used only as the boot-image writer), boots through Limine on BIOS and UEFI.
- It reports boot information over serial, then exits QEMU with a pass/fail status.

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
| `make test` / `make test-uefi` | Headless boot; exit 0 iff the kernel reports success |
| `make check` | Both boot tests |
| `make debug` | Boot paused, with the GDB stub on `:1234` (`gdb build/kernel/osnet-kernel.elf -ex 'target remote :1234'`) |

KVM is used when `/dev/kvm` is accessible; otherwise QEMU falls back to TCG.

## Layout

```
boot/         asm shim (entry, privileged instructions), linker script, Limine config
src/CoreLib/  kernel-world system module (minimal; replaced by the real CoreLib in M2)
src/Kernel/   kernel (C#)
tools/        build/run helpers
```

## Pipeline

C# → IL (`dotnet build`) → x86_64 ELF object (ILC, `--nativelib`, x86-64-v2) → `ld.lld` with `boot/linker.ld` → Limine hybrid ISO (`xorriso`).

## Kernel-world rules until M2

The kernel world has no GC, no exception dispatch and no module initialisation yet:
- **No reference-type allocation.** `new` of a class or array has no runtime behind it.
- **No reference-type static fields.**
- **No static constructors** that ILC cannot pre-initialise.
- **No casts**, `is`, `as`, or covariant array stores.

Compiler-generated checks (bounds, null, overflow) fail fast into a kernel panic.

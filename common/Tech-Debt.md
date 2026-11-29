# os.net — Tech debt

Defects, cleanups and simplifications found in the code review of 2026-11-26 (commit `797a8cd`). Each item says where the problem is, what is wrong, the intended fix, its size (S/M/L) and the **phase** of [OS-Plan.md](OS-Plan.md) §6 that closes it.

- **P0** items are fixed first, on their own.
- **Pn** items are fixed when phase *n* rewrites or moves that code. They are not patched beforehand unless they bite.
- **Any** items are independent and can be taken whenever convenient.

Remove an item when it is fixed: git history keeps the record. Line numbers are as of the review and will drift.

- **A fix cites its evidence:** the faulting site, a reproducer, or a test that failed before the fix and passes after it. A plausible cause without one is a lead, and the item stays open.
- **An item whose root cause is unknown stays open.** Not recurring is not a fix.
  - It closes when the cause is found, or by a recorded decision to stop chasing it that says what would reopen it.
  - Until then it keeps its trap: what to record on the next occurrence.
- **Never run.** Code written for a target it has never run on (a device, a desktop, a phone, real firmware) has an item. The item says "never run" and what was checked instead (OS-Plan.md §7, "Verified on target").

## Where each item is

Each layer keeps its own items in its `Tech-Debt.md`; this file keeps the ones that span layers (build, tests, layering). IDs are stable: a reference such as `Tech-Debt C28` finds its row through this index.

| Layer | Items |
|---|---|
| [1-boot](../1-boot/Tech-Debt.md) | R29, R30, R32, R31, R27, R28, R36, R37, R38, R39, R40, R41, R14, R15, R16, R17, R18, R24, R25, S46, S35, T5, T19, T20, T23 |
| [2-runtime](../2-runtime/Tech-Debt.md) | C31, C32, C33, C34, E38, E5, E10, E13, E20, E21, E22, E23, E24, E25, E29, E33, E34, E32, E27, E35, E36, S40, B15, B17, B19, T4, T11 |
| [3-system](../3-system/Tech-Debt.md) | C30, E39, E26, S31, S32, S27, S36, S38, S39, S41, S44, S45, S48, S49, S29, S34, S30, T16, T18, L1, L6 |
| [4-apps](../4-apps/Tech-Debt.md) | E28, S47, T17, L5 |
| Blazor Native (its `docs/Tech-Debt.md`; [4-apps/ui/README.md](../4-apps/ui/README.md)) | S42, S43, S50, S51, W1, W2, W3, W4, W5, W6, W7, W8, W9, W10, W11, W12, W13, W14, W15, W16, W17, W18, W19, W20, W21, W22 |
| common (below) | E37, B6, B7, B8, B9, B13, B14, B16, B18, T3, T7, T14, T21, T22, L7, L8 |

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E37 | `common/build/image.mk` (`$(JITCACHE)`), `2-runtime/code/codecache/CacheImage.cs` (`Open`) | The boot image's code cache is trained at the training machine's ISA level, and an image whose fingerprint differs is refused whole. So a boot with `isa=v2`/`isa=v3` below that level, or on a CPU of another level (an image trained on an AVX-512 host booted on one without, or under TCG), compiles everything the boot image would have supplied: the cold boot's 680 ms to the shell instead of 480 ms under KVM (Runtime-Perf-Plan.md §12). | Accept a unit whose ISA flags are a subset of this boot's: code compiled for less is correct on more, since every method's acceleration checks are folded consistently and Vector&lt;T&gt; is fixed (E35); tier-up then recompiles the hot part. Or train the boot image at v2 as well and ship both. | S | Any |

## 5. Build and tools

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| B6 | `2-runtime/layer.mk` (`FRAMEWORK_PACK`), `3-system/layer.mk` (`ASPNET_DIR`), `common/build/fetch-runtime-sources.sh:6` | `11.0.0` is hard-coded three times; the ILCompiler version is implicit from the SDK. | One `RUNTIME_VERSION`; pin `RuntimeFrameworkVersion`. | S | Any |
| B7 | each `layer.mk`'s app rules | 16 copy-paste `dotnet build` rules run one after another. Rules ignore `Directory.Build.props`, and `wildcard *.cs` misses subdirectories. | One traversal project, or a `foreach` generator. | M | Any |
| B8 | `common/build/image.mk` (the ISOs) | Three 50 MB ISOs; the system-test ISO equals the run ISO. `make` builds both run and test ISOs. | Reuse `$(ISO)` for system tests; build only what the target needs. | M | Any |
| B9 | `common/build/image.mk`, `2-runtime/layer.mk` (`$(BUILD_FILES)` prerequisites) | The build files are a prerequisite of the disk, metadata and ISOs, so a comment edit regenerates 15 MB of metadata. | A stamp of the variables that matter. | S | Any |
| B13 | `common/tests/system-test.py:96-109` | Duplicates `qemu.sh`'s command line (machine, memory, SMP, network, KVM detection, OVMF). | A headless mode in `qemu.sh` that the test spawns. | M | Any |
| B14 | `common/tools/symbolize.sh:16` | One `llvm-symbolizer` process per frame. | Batch, as `profile-report.py` does. | S | Any |
| B16 | `common/build/fetch-runtime-sources.sh:23` | The sparse checkout includes an unused path. | Drop it. | S | Any |
| B18 | `common/tools/qemu.sh:4` | The usage line omits `--symbols` and `--keep-disk-writes`. | Update it. | S | Any |

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T3 | `build/serial-*.log` | Suite time is about 99 s, of which `ee.csc_compiles_and_runs` takes 60 s and `ee.run_bcl` 21 s. UEFI once took 145 s for `run_bcl`. `make check` runs everything twice. | A firmware smoke subset for UEFI; investigate the UEFI slowdown. | M | Any |
| T7 | `common/tests/system-test.py:73` | Expects the exact size of `4-apps/dev/disk/readme.txt`. | Compute it from the file. | S | Any |
| T14 | `common/tools/qemu.sh`, `common/tests/system-test.py` (`--venus`) | QEMU segfaults at exit when its virtio-gpu-gl device was reset during the run (any host restart, or the host stopping at the end of `make venus-test`): the host's Mesa GL driver (radeonsi, `si_delete_shader_selector` in `_mesa_free_context_data`) crashes destroying virgl's GL context (seen with QEMU 11.1.3, virglrenderer 1.3.0, Mesa 26.2.6; also V0's Linux guest). The Venus runs judge by the guest's verdict when QEMU dies by SIGSEGV after it (the kernel's test summary, or `os.net: powering off`). Still in every full `make venus-test` of GPU-Plan V5. | Report it upstream with a reproducer; drop the exception once fixed. | S | Any |
| T21 | `common/tests/system-test.py` (`gpu bench`), `3-system/host/OsNet.Host/graphics/GpuCommands.cs` (`Measure`) | Once, in the first `make check` of Tech-Debt R33 (KVM, BIOS, virtio-vga): "one text row present" counted 800 B allocated on its thread over 200 presents after its warm-up pass, where every other run counts 0 B, and the step failed. Not reproduced in three `make gpu-test` runs straight after, nor in the next `make check`. The count is the thread's allocation context (`GC.GetAllocatedBytesForCurrentThread`), whose arithmetic R33 left as it was; a blocking wait under contention, or a method compiled late on that thread, would allocate there. | Again in Runtime-Perf-Plan.md S4's first `make venus-test`: `vkcompute bench 1000`'s first loop (vkQueueSubmit of an empty command buffer) counted 120 B over 1000 submissions where the others count 0, and the app failed. On the next occurrence, log what the thread allocated (a GC allocation tick per type during the measured pass). | S | Any |
| T22 | `common/tests/system-test.py` (QEMU's stderr merged into the serial stream) | In the closing `make venus-test` of Tech-Debt R34, the host's Mesa printed "WARNING: radv is not a conformant Vulkan implementation" (QEMU's render server, as an app starts) into the middle of the guest's `gpu: waiting for a mode change`. The harness never saw its marker, never asked for the mode change, and `gpu wait-mode 20` failed after 20 s; the rerun passed. Any host line on QEMU's stderr can split a marker this way. Again in Runtime-Perf-Plan.md S4's first `make venus-test` (the same warning inside the same marker). | Read the serial port on its own (a chardev socket or file) and QEMU's stderr separately, as `qemu.sh` does with its log file. | S | Any |

## 7. Documentation and licensing

No open items.

## 8. Layering and portability

Found in a survey of project references and os.net-specific code on 2026-11-29, against OS-Plan.md §3.14 (D64): apps and their libraries must run unchanged on any .NET runtime. **X0** is Cross-Platform-Plan.md's stage of that name.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| L7 | The whole tree | This survey covered project references, `osnet` P/Invokes and literal paths only. Not yet reviewed: other P/Invokes and native library names; os.net assumptions in portable code (one process, invariant globalization, exit codes, console behaviour, `/`-rooted paths); services reached outside DI; which apps are os.net system apps. | A code review against OS-Plan.md §3.14, listing each finding here; settle L1 and L6. | M | Any |
| L8 | `Directory.Build.props`, the projects | Nothing states a project's layer or enforces §3.14, so violations come back silently. | Give each project its layer (an MSBuild property) and a check that fails the build or a test when a portable project references L0–L2, an `osnet` P/Invoke or a host type: a reference-listing test, or an analyzer. | M | Any |

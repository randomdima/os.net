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
| [1-boot](../1-boot/Tech-Debt.md) | R29, R30, R32, R31, R27, R28, R36, R37, R38, R40, R24, R25, S35, T19, T20, T23 |
| [2-runtime](../2-runtime/Tech-Debt.md) | C31, C32, C33, E38, E5, E13, E20, E21, E22, E23, E24, E25, E29, E33, E34, E32, E27, E35, E36, S40, B19, T4, T11 |
| [3-system](../3-system/Tech-Debt.md) | C30, E39, S31, S32, S27, S36, S38, S39, S41, S44, S45, S48, S49, S29, S34, S30, T16, L1, L6, L10 |
| [4-apps](../4-apps/Tech-Debt.md) | E28, T17, L5, L12 |
| Blazor Native (its `docs/Tech-Debt.md`; [4-apps/ui/README.md](../4-apps/ui/README.md)) | S42, S43, S50, S51, W1, W2, W3, W4, W5, W6, W7, W8, W9, W10, W11, W12, W13, W14, W15, W16, W17, W18, W19, W20, W21, W22 |
| common (below) | E37, B7, B8, B13, T3, T14, T21, L8 |

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E37 | `common/build/image.mk` (`$(JITCACHE)`), `2-runtime/code/codecache/CacheImage.cs` (`Open`) | The boot image's code cache is trained at the training machine's ISA level, and an image whose fingerprint differs is refused whole. So a boot with `isa=v2`/`isa=v3` below that level, or on a CPU of another level (an image trained on an AVX-512 host booted on one without, or under TCG), compiles everything the boot image would have supplied: the cold boot's 680 ms to the shell instead of 480 ms under KVM (Runtime-Perf-Plan.md §12). | Accept a unit whose ISA flags are a subset of this boot's: code compiled for less is correct on more, since every method's acceleration checks are folded consistently and Vector&lt;T&gt; is fixed (E35); tier-up then recompiles the hot part. Or train the boot image at v2 as well and ship both. | S | Any |

## 5. Build and tools

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| B7 | each `layer.mk`'s app rules | 16 copy-paste `dotnet build` rules run one after another. Rules ignore `Directory.Build.props`, and `wildcard *.cs` misses subdirectories. | One traversal project, or a `foreach` generator. | M | Any |
| B8 | `common/build/image.mk` (the ISOs) | Three 50 MB ISOs (run, test, system test) that differ only in their Limine command line (the system test's `Shell.MaxFailures=2`, the test's `test` and `tests=`); `make` builds both run and test ISOs. | One ISO, the command line's extra words passed by QEMU (an fw_cfg file the nucleus reads, which real hardware lacks); build only what the target needs. | M | Any |
| B13 | `common/tests/system-test.py:96-109` | Duplicates `qemu.sh`'s command line (machine, memory, SMP, network, KVM detection, OVMF). | A headless mode in `qemu.sh` that the test spawns. | M | Any |

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T3 | `build/serial-*.log` | Suite time is about 99 s, of which `ee.csc_compiles_and_runs` takes 60 s and `ee.run_bcl` 21 s. UEFI once took 145 s for `run_bcl`. `make check` runs everything twice. | A firmware smoke subset for UEFI; investigate the UEFI slowdown. | M | Any |
| T14 | `common/tools/qemu.sh`, `common/tests/system-test.py` (`--venus`) | QEMU segfaults at exit when its virtio-gpu-gl device was reset during the run (any host restart, or the host stopping at the end of `make venus-test`): the host's Mesa GL driver (radeonsi, `si_delete_shader_selector` in `_mesa_free_context_data`) crashes destroying virgl's GL context (seen with QEMU 11.1.3, virglrenderer 1.3.0, Mesa 26.2.6; also V0's Linux guest). The Venus runs judge by the guest's verdict when QEMU dies by SIGSEGV after it (the kernel's test summary, or `os.net: powering off`). Still in every full `make venus-test` of GPU-Plan V5. | Report it upstream with a reproducer; drop the exception once fixed. | S | Any |
| T21 | `common/tests/system-test.py` (`gpu bench`, the Venus steps), `3-system/host/OsNet.Host/graphics/GpuCommands.cs` (`Measure`), the samples' measurements | An allocation-free measurement now and then counts 120 B on its thread (`gpu bench`'s text row, `vkcompute bench`, `gpu bench3d`'s blocking submit and fence, a sample's steady frames) and the step fails; a rerun passes. Found on 2026-11-30 with `alloc-trace`, after a change of the log's timing (a thread of its own writing the serial port, since replaced) made it happen in most Venus runs: the 120 B are a lock's wait event (`AutoResetEvent` 24 B, its `WaitableObject` 64 B, `SafeWaitHandle` 32 B), which `System.Threading.Lock` makes on its first contended wait, on whichever thread waits. In the blocking fence waits that is `VirtioGpuFenceTimeline`'s monitor, which a woken waiter re-enters while the completion thread may still hold it (preempted). The same traces found the engine's own work charged to the app's thread (a rare path compiled at its first call inside the window, 2–8 KiB), fixed by `EngineAllocations`. Collections during the window were ruled out (the samples and `vkcompute` print them: none). | Make the waits' lock event before measuring: contend each such lock once when it is made, or wake blocking fence waiters without their re-entering a monitor the completion thread holds; then check the Venus suite repeatedly. `alloc-trace=AutoResetEvent` names the lock's frames, though sending every allocation down the C# path moves the timing enough that it may not happen. | S | Any |

## 7. Documentation and licensing

No open items.

## 8. Layering and portability

Found in a survey of project references and os.net-specific code on 2026-11-29, against OS-Plan.md §3.14 (D64): apps and their libraries must run unchanged on any .NET runtime. **X0** is Cross-Platform-Plan.md's stage of that name.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| L8 | `Directory.Build.props`, the projects | Nothing states a project's layer or enforces §3.14, so violations come back silently. | Give each project its layer (an MSBuild property) and a check that fails the build or a test when a portable project references L0–L2, an `osnet` P/Invoke or a host type: a reference-listing test, or an analyzer. | M | Any |

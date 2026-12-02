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
| [1-boot](../1-boot/Tech-Debt.md) | R29, R30, R32, R31, R42, R27, R28, R36, R37, R38, R40, R41, R24, R25, R43, S35, S84, S95, S98, T19, T20, T23 |
| [2-runtime](../2-runtime/Tech-Debt.md) | C31, C32, C33, C37, E38, E40, E42, E5, E13, E20, E21, E22, E23, E24, E25, E29, E33, E34, E32, E27, E35, E36, S40, B19, T4, T11, T24, T26 |
| [3-system](../3-system/Tech-Debt.md) | C30, E39, S31, S32, S27, S36, S38, S39, S41, S49, S29, S34, S30, S88, S89, S90, S91, S92, S97, S100, S102, S105, S106, S107, S108, S109, S110, S111, S112, S113, S114, S115, S116, S117, S119, S120, S121, S122, T16, L1, L6, L10 |
| [4-apps](../4-apps/Tech-Debt.md) | E28, S93, T17, L5, L12 |
| Blazor Native (its `docs/Tech-Debt.md`; [4-apps/ui/README.md](../4-apps/ui/README.md)) | S42, S43, S50, S51, S56, S57, S58, S59, S60, S61, S62, S64, S65, S66, W1, W2, W3, W4, W5, W6, W7, W8, W9, W10, W12, W14, W15, W16, W18, W19, W20, W21, W22, W23, W24 |
| common (below) | E37, B8, S118, B20, T3, T14, L8 |

## 2. Execution engine

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| E37 | `common/build/image.targets` (`Jitcache`), `2-runtime/code/codecache/CacheImage.cs` (`Open`) | The boot image's code cache is trained at the training machine's ISA level, and an image whose fingerprint differs is refused whole. So a boot with `isa=v2`/`isa=v3` below that level, or on a CPU of another level (an image trained on an AVX-512 host booted on one without, or under TCG), compiles everything the boot image would have supplied: the cold boot's 680 ms to the shell instead of 480 ms under KVM (Runtime-Perf-Plan.md §12). On the Ryzen 7 255 mini PC (Zen 4, AVX-512) an image trained on the Zen 5 development machine was accepted (Hardware-Plan.md §9, 2026-12-01): the two share a level. | Accept a unit whose ISA flags are a subset of this boot's: code compiled for less is correct on more, since every method's acceleration checks are folded consistently and Vector&lt;T&gt; is fixed (E35); tier-up then recompiles the hot part. Or train the boot image at v2 as well and ship both. | S | Any |

## 5. Build and tools

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| B8 | `common/build/image.targets` (the ISOs) | Three 50 MB ISOs (run, test, system test) that differ only in their Limine command line (the system test's `Shell.MaxFailures=2`, the test's `test` and `tests=`); `dotnet build` builds both run and test ISOs. Since Hardware-Plan.md H1, `DeviceIso` builds three more on demand: the USB stick's menu, and two copies whose default entry differs for the device-like machine, which has no one to choose. | One ISO, the command line's extra words passed by QEMU (an fw_cfg file the nucleus reads, which real hardware lacks); build only what the target needs. | M | Any |
| S118 | `common/tools/remote` (`Ensure`, `EnsureState`, `DiskSet`), `common/build/tasks/ImageBuild.cs` (the stick's `image.build=`), the data disk's `/SHA256SUMS`, `2-runtime/types/reflection/AppReflection.cs` (the MVID check), the device | [Remote-Diagnostics-Plan.md](Remote-Diagnostics-Plan.md) A8's golden stick, on the device only in part. Run there on 2026-12-02 (§9, "A8"): `osnet-remote ensure build/reload/device` from the old stick's boot (about `513c96f`, older than A6): the stick has no `/disk/SHA256SUMS`, so 179 files were read back and hashed and the 14 that differed sent (1.4 MiB), then the image, the reload, `/status` naming the build, the confirm, in 35.7 s; a second `ensure` did nothing; the reloaded boot logged no `reflection: … is not the build` line. Never run on the device: a stick with this stage's image, which is golden with a build ID (`image.build=`) and a `/disk/SHA256SUMS`, so `ensure` compares the disk by one read and can find the stick already the build; a failed attempt counted there, with the failed boot's record read from the stick after the reset (QEMU only, the reload tier's A8 part); the refusal after two. | After the user writes the stick (`dotnet build && dotnet build -t:DeviceIso`, then `build/osnet-device.iso`): `osnet-remote status` on its own boot (`image the machine's own image (golden), build ID`, the ID of `build/reload/device` from the same build), then `ensure build/reload/device` (nothing to do when the stick is that build; otherwise a reload whose `disk:` line compares by the manifest); record it in §9. A failure on the device is counted when one happens, not provoked. | S | Any |
| B20 | `common/build/tasks/LimineModules.cs`, `common/build/image.targets` (every ISO's ramdisk) | Every ramdisk file is a Limine module, and each module splits Limine's memory map, whose table is fixed: a device ISO with 16 more modules than its 224 stopped in Limine with `PANIC: Memory map exhausted` at the 14th (2026-12-02, OVMF on q35; [GPU-Device-Plan.md](../3-system/graphics/GPU-Device-Plan.md) R6, which then carried its 16 firmware files as one archive). So the images have room for about 13 more files, fewer under a firmware whose own memory map is longer, and the failure shows only as a boot that never reaches the kernel (on the device-like machine, which has no serial port, as a timeout). Nothing checks the count. | Pack what the ramdisk carries into fewer modules (the framework's 204 assemblies are most of them: one archive the nucleus indexes, as OS-Plan §8 item 5 asks), or check the module count against a measured limit in `BootImage`. | M | Any |

## 6. Tests

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| T3 | `build/serial-*.log` | Suite time is about 99 s, of which `ee.csc_compiles_and_runs` takes 60 s and `ee.run_bcl` 21 s. UEFI once took 145 s for `run_bcl`. `dotnet build -t:Check` runs everything twice. | A firmware smoke subset for UEFI; investigate the UEFI slowdown. | M | Any |
| T14 | `common/tools/qemu` (`Program.RunTest`), `common/tests/system` (`--venus`) | QEMU segfaults at exit when its virtio-gpu-gl device was reset during the run (any host restart, or the host stopping at the end of `dotnet build -t:VenusTest`): the host's Mesa GL driver (radeonsi, `si_delete_shader_selector` in `_mesa_free_context_data`) crashes destroying virgl's GL context (seen with QEMU 11.1.3, virglrenderer 1.3.0, Mesa 26.2.6; also V0's Linux guest). The Venus runs judge by the guest's verdict when QEMU dies by SIGSEGV after it: QMP's SHUTDOWN event for its ACPI power-off (`guest-shutdown`; since Hardware-Plan.md H1), or the kernel's test summary. Still in every full `dotnet build -t:VenusTest` of GPU-Plan V5. | Report it upstream with a reproducer; drop the exception once fixed. | S | Any |

## 7. Documentation and licensing

No open items.

## 8. Layering and portability

Found in a survey of project references and os.net-specific code on 2026-11-29, against OS-Plan.md §3.14 (D64): apps and their libraries must run unchanged on any .NET runtime. **X0** is Cross-Platform-Plan.md's stage of that name.

| ID | Where | Problem | Fix | Size | Phase |
|---|---|---|---|---|---|
| L8 | `Directory.Build.props`, the projects | Nothing states a project's layer or enforces §3.14, so violations come back silently. | Give each project its layer (an MSBuild property) and a check that fails the build or a test when a portable project references L0–L2, an `osnet` P/Invoke or a host type: a reference-listing test, or an analyzer. | M | Any |

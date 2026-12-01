# os.net — Build Plan: MSBuild instead of make

The build moves from GNU make to MSBuild, so `dotnet build` at the repository's root builds everything `make` built, and the test tiers are MSBuild targets. Where it stands: [Status.md](Status.md).

## 1. Why

- **One tool fewer.** The .NET SDK is already required; make, and the sed, grep, find, cmp and awk its recipes use, are not needed for anything else.
- **The IL projects build as one graph.** The layers' `.mk` files hold 40 copy-paste `dotnet build` rules, each a cold SDK start, run one after another, with dependencies written by hand from `wildcard *.cs` lists that miss subfolders and `ProjectReference`s (Tech-Debt B7). One MSBuild graph builds them in parallel with MSBuild's own up-to-date checks.
- **The image steps say what they depend on.** Make rebuilds images when a makefile's non-comment lines change (B9's stamp); MSBuild targets can depend on the content that matters (the file lists, the Limine command line) instead.

## 2. Goal

- `dotnet build` at the root builds the kernel, the IL assemblies, the data disk and the ISOs: what `make` (`all`) builds today, byte for byte in content (the same files at the same paths in the ISOs and the disk).
- Every make target has an MSBuild target or a documented replacement; `Makefile` and the `.mk` files are gone; the docs, VS Code's tasks and CI name the new commands.
- A no-op `dotnet build` is quick (measure; make's no-op is under a second, and a graph of 60 projects will not be): the image steps skip when their inputs did not change, and no QEMU boot (the JIT cache's training) runs again unless the kernel or the image's assemblies changed.

## 3. Scope

**MSBuild does** what it does in its normal flow: building and publishing projects, items and globs, property functions, `Exec`, `Copy`, `WriteLinesToFile` (`WriteOnlyWhenDifferent`), `Inputs`/`Outputs` incrementality, and small inline tasks (`RoslynCodeTaskFactory`, part of MSBuild) where a step needs a loop or a file's size.

**Stays outside** (called through `Exec`, as make calls it):

- the native toolchain: `clang`, `ld.lld`, `llvm-nm` and cmake, behind the existing scripts (`build-native-jit.sh`, `build-native-gc.sh`, `build-libm.sh`, `gen-export-table.sh`);
- the fetches (`fetch-runtime-sources.sh`: a sparse git clone; `fetch-limine.sh`, `fetch-musl.sh`: curl and tar with a checksum);
- the images: `mkfs.fat` and mtools for the data disk, `xorriso` and `limine bios-install` for the ISOs;
- QEMU through `common/tools/qemu.sh`, and the Python harnesses and checks (`system-test.py`, `gpu_harness.py`, `gen-venus.py`, `check-*.py`).

Replacing any of these with .NET code is not part of this plan: none fits MSBuild's normal flow, and each would be new code to own (a FAT writer, a hybrid El Torito image, an untar task). They are candidates for later, one at a time, if a dependency starts to cost something.

## 4. Design

- **A root project** that `dotnet build` finds alone in the root folder. It references every IL project (apps, system assemblies, tools, unit tests) and imports each layer's targets file, which replaces its `layer.mk`; `common/build` keeps the image's and the tests' targets. Recommended: the Microsoft.Build.Traversal SDK (microsoft/MSBuildSdks, MIT, only `.props`/`.targets`), pinned in `global.json`'s `msbuild-sdks`. The alternative, a project without an SDK and its own Restore target, saves one package and costs a hand-written restore.
- **Output paths stay** (`build/bin/<project>/Release/net11.0/...`, `build/kernel`, `build/*.iso`): the scripts, harnesses and docs that name them keep working.
- **Projects say what make said for them.** Settings passed on make's command line move into the project (Csc's and Csi's `RoslynDir`, from the SDK MSBuild runs on); dependencies make wrote by hand become `ProjectReference`s where they are real references, or targets' inputs.
- **Inputs by content.** A step whose inputs are a computed list (the framework list, the ASP.NET closure, the Limine configurations) writes that list only when it changes, and later steps take the list file as an input, as make's `cmp -s` rules do now. The makefile stamp (B9) is not carried over.
- **Variables become properties.** `make test SMP=8 TESTS=ee.` becomes `dotnet build -t:Kernel -p:Smp=8 -p:Tests=ee.` (MSBuild's property names ignore case). The names stay as close to make's as MSBuild allows.
- **Interactive runs stay scripts.** `make run`, `run-uefi` and `debug` give QEMU's serial console the terminal; MSBuild captures a tool's output and gives it no standard input, so these become `qemu.sh` calls after `dotnet build`, with the built image and disk as its defaults. Non-interactive runs (the test tiers, the training boot) are targets.

## 5. Stages

Each stage keeps the build working and is committed when its gate is green.

- **M1 — one graph for the IL projects.** The root project builds every IL project; make calls it once instead of its per-app rules, and keeps the native, image and test rules. Closes Tech-Debt B7. Gate: `make check-fast`; the ISOs' and the disk's file lists unchanged.
- **M2 — the image in MSBuild.** The fetches, the native libraries, the asm shim, the export table, the link, the framework list, the metadata, the data disk, the training boot and the ISOs become targets; `dotnet build` builds what `make all` built. Gate: the ISOs' and the disk's file lists and the kernel's export table unchanged; a no-op `dotnet build` boots nothing; `make check-fast` through the new build.
- **M3 — tests and runs; make goes.** The tiers (`Unit`, `Kernel`, `E2e`, `Matrix`, `Check`, the Venus tier, `NetBench`, the GPU reference and baseline targets, `Regen`, `VenusProtocol`, `TreeCheck`, `Clean`) become targets, the interactive runs `qemu.sh` calls; `Makefile` and the `.mk` files are deleted; OS-Plan §7, the READMEs, Engineering-Notes, VS Code's tasks and launch configurations and CI name the new commands; a decision record entry in OS-Plan §4. Gate: `check` and the matrix tier through the new targets; CI green.

## 6. Results

- **M1 (done).** `OsNet.proj` (Microsoft.Build.Traversal 4.1.82, pinned in `global.json`) references every project under the four layers but the kernel and the nucleus; make runs it once per invocation (`il-build`), and the IL outputs hang off it with empty recipes, so an assembly MSBuild does not rewrite keeps its timestamp and the images do not rebuild. A no-op build of the graph takes 1–2 s (make's per-app rules took under one when nothing changed, and started 40 SDKs when everything had). The ISOs' and the data disk's file lists are unchanged; `make check-fast` passes (168 kernel tests). The unit test projects and the tools (HttpLoad) now build with everything else. A broken reused MSBuild node once failed a make-started build (Engineering-Notes).
- **M2 (done).** `dotnet build` at the root builds everything make's `all` built: the kernel's publish is a reference of `OsNet.proj` with `Targets="Publish"`, and the native steps, the framework list, the metadata, the data disk, the JIT cache's training boot and the ISOs are targets (each layer's `layer.targets`, `common/build/image.targets`), with four small inline tasks (`common/build/tasks.targets`) where a step needed a loop or a file's size; the layers' `.mk` files and `image.mk` are gone, and make runs `dotnet build` before its tests. sed, grep, find, cmp, truncate and the shell loops left the image build; `mkfs.fat -C` creates the disk images. Configuration defaults to Release in `Directory.Build.props`. A no-op build takes 1.3 s and rewrites nothing; two things had to give for that: `fetch-musl.sh` no longer touches its stamp (a make workaround), and a target's inputs must be items, since a property function's `;` is escaped and named one file that never exists. The three ISOs' and the disk's file lists and the ISOs' module lines are unchanged; the metadata's bytes depend on the order of its input assemblies, which follows the layers now, not make's lists. `make check-fast` passes (168 kernel tests).

- **M3 (done).** The tiers are targets of `OsNet.proj` (`common/build/tests.targets`): `Unit` (`TreeCheck`, `HostTest`), `Kernel`, `KernelUefi`, `KernelSmp`, `GcStress`, `SystemTest`, `SystemTestUefi`, `GpuTest`, `E2e`, `Matrix`, `CheckFast`, `Check`, `VenusTest`, `NetBench`, and the non-tests `GpuReference`, `GpuBaseline`, `Regen`, `VenusProtocol`; `dotnet clean` also deletes the images. Make's variables are properties (`-p:Tests=`, `Smp`, `Only`, `Cmdline`, `Profile`, `Scenes`, `Force`, `GcStress`, `QemuTimeout`); runs on other CPU counts or command lines are the same project with other global properties, built by the `MSBuild` task without rebuilding the graph. Interactive boots are `common/tools/qemu.sh`, which boots the built image and disk when given no image. `Makefile` and `tests.mk` are gone; the docs, code comments, VS Code's tasks and launch configuration and CI name the targets (OS-Plan D66). `Check` passes in 4 min 18 s under KVM (both firmwares' kernel suites, 168 tests each; the system tests under both; the GPU test). In `Matrix`, UEFI and SMP 1, 2, 4 and 8 passed; GC stress failed once with a heap verification break during `ee.unload_reclaims` and passed when rerun (Tech-Debt C37, root cause unknown). CI was not run: nothing was pushed, and its job still needs make for Blazor Native's `make pack`.

## 7. Risks

- **No-op cost.** Evaluating and checking 60 projects takes seconds where make took under one. If it hurts the edit-boot loop, the image targets can skip the project graph when asked (a property), or the graph can build with `-graph` and static restore; measure first.
- **Terminal logger.** `dotnet build`'s default logger shows a tool's output only when it is logged as important; a test run's serial output must reach the terminal as it happens, and failures must not be summarised away.
- **Parallel QEMU runs.** Make's `-j` ran independent tiers at once; MSBuild runs one project's targets in order. The tiers already take turns for the echo server's fixed port, so sequential is today's behaviour in practice.
- **The kernel's restore.** The kernel publish restores the NativeAOT runtime pack that the framework list reads; on a clean NuGet cache the list must be computed after the publish, as it is now.

## 8. Open decisions

- The root project's name, and whether the layers' targets files keep make's split one for one.
- Whether the three ISOs stay three (Tech-Debt B8 is independent of this plan).
- Whether a short wrapper (a shell alias, a `Directory.Build.rsp` with logger defaults) is worth having for the long `-t:`/`-p:` command lines.
- Whether Blazor Native's own `make pack` follows; it is that project's decision.

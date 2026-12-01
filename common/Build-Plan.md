# os.net — Build Plan: MSBuild instead of make, .NET instead of Python

The build moves from GNU make to MSBuild, so `dotnet build` at the repository's root builds everything `make` built, and the test tiers are MSBuild targets (M1–M3). Then os.net's own Python (the checks, generators, harnesses and tools) moves to .NET, so the SDK is the only language runtime the project needs (M4–M6). Where it stands: [Status.md](Status.md).

## 1. Why

- **One tool fewer.** The .NET SDK is already required; make, and the sed, grep, find, cmp and awk its recipes use, are not needed for anything else.
- **The IL projects build as one graph.** The layers' `.mk` files hold 40 copy-paste `dotnet build` rules, each a cold SDK start, run one after another, with dependencies written by hand from `wildcard *.cs` lists that miss subfolders and `ProjectReference`s (Tech-Debt B7). One MSBuild graph builds them in parallel with MSBuild's own up-to-date checks.
- **The image steps say what they depend on.** Make rebuilds images when a makefile's non-comment lines change (B9's stamp); MSBuild targets can depend on the content that matters (the file lists, the Limine command line) instead.
- **One language for the project's code.** After M3, Python is the only other runtime the project's own code needs: 13 files, about 3,900 lines, from three-line CMake parsers inside shell scripts to the 1,700-line system test. C# is what everyone here reads and writes; the harnesses can share code with each other and be unit-tested like the rest; and the .NET SDK runs a single C# file as a script (`dotnet run file.cs`, SDK 10 and later), so a small tool costs no more ceremony than a Python one.

## 2. Goal

- `dotnet build` at the root builds the kernel, the IL assemblies, the data disk and the ISOs: what `make` (`all`) builds today, byte for byte in content (the same files at the same paths in the ISOs and the disk).
- Every make target has an MSBuild target or a documented replacement; `Makefile` and the `.mk` files are gone; the docs, VS Code's tasks and CI name the new commands.
- A no-op `dotnet build` is quick (measure; make's no-op is under a second, and a graph of 60 projects will not be): the image steps skip when their inputs did not change, and no QEMU boot (the JIT cache's training) runs again unless the kernel or the image's assemblies changed.
- No Python in os.net's own code but the Venus generator (§3): the build, the tiers and the tools run on the .NET SDK, and `python3` leaves the prerequisites (it stays only for regenerating the Venus encoder). Generated files come out byte for byte as the Python generators wrote them; the harnesses check what they checked.

## 3. Scope

**MSBuild does** what it does in its normal flow: building and publishing projects, items and globs, property functions, `Exec`, `Copy`, `WriteLinesToFile` (`WriteOnlyWhenDifferent`), `Inputs`/`Outputs` incrementality, and small inline tasks (`RoslynCodeTaskFactory`, part of MSBuild) where a step needs a loop or a file's size.

**Stays outside** (called through `Exec`, as make calls it):

- the native toolchain: `clang`, `ld.lld`, `llvm-nm` and cmake, behind the existing scripts (`build-native-jit.sh`, `build-native-gc.sh`, `build-libm.sh`, `gen-export-table.sh`);
- the fetches (`fetch-runtime-sources.sh`: a sparse git clone; `fetch-limine.sh`, `fetch-musl.sh`: curl and tar with a checksum);
- the images: `mkfs.fat` and mtools for the data disk, `xorriso` and `limine bios-install` for the ISOs;
- QEMU through `common/tools/qemu.sh` (M1–M3 also kept the Python harnesses and checks; M4–M6 port them).

Replacing these with .NET code is not part of this plan: none fits MSBuild's normal flow, and each would be new code to own (a FAT writer, a hybrid El Torito image, an untar task). They are candidates for later, one at a time, if a dependency starts to cost something.

**Python that is not os.net's stays,** and so does the one script of ours that is a layer over it:

- upstream's generators vendored with venus-protocol (`vn_protocol.py`, `vkxml.py`), which the opt-in Venus test-vector tool (`venus-vectors/run.sh`) runs in a virtual environment of its own;
- `gen-venus.py`, which writes the C# encoder from venus-protocol's own analysis (`vn_protocol.Gen` over `vkxml`'s registry, about 3,100 lines): a C# port would have to port that analysis too, a fork to re-port at every venus-protocol update (the user's decision). It runs only to regenerate (`VenusProtocol`), when venus-protocol or the subset changes; the tiers' staleness check becomes .NET (M5).

## 4. Design

- **A root project** that `dotnet build` finds alone in the root folder. It references every IL project (apps, system assemblies, tools, unit tests) and imports each layer's targets file, which replaces its `layer.mk`; `common/build` keeps the image's and the tests' targets. Recommended: the Microsoft.Build.Traversal SDK (microsoft/MSBuildSdks, MIT, only `.props`/`.targets`), pinned in `global.json`'s `msbuild-sdks`. The alternative, a project without an SDK and its own Restore target, saves one package and costs a hand-written restore.
- **Output paths stay** (`build/bin/<project>/Release/net11.0/...`, `build/kernel`, `build/*.iso`): the scripts, harnesses and docs that name them keep working.
- **Projects say what make said for them.** Settings passed on make's command line move into the project (Csc's and Csi's `RoslynDir`, from the SDK MSBuild runs on); dependencies make wrote by hand become `ProjectReference`s where they are real references, or targets' inputs.
- **Inputs by content.** A step whose inputs are a computed list (the framework list, the ASP.NET closure, the Limine configurations) writes that list only when it changes, and later steps take the list file as an input, as make's `cmp -s` rules do now. The makefile stamp (B9) is not carried over.
- **Variables become properties.** `make test SMP=8 TESTS=ee.` becomes `dotnet build -t:Kernel -p:Smp=8 -p:Tests=ee.` (MSBuild's property names ignore case). The names stay as close to make's as MSBuild allows.
- **Interactive runs stay scripts.** `make run`, `run-uefi` and `debug` give QEMU's serial console the terminal; MSBuild captures a tool's output and gives it no standard input, so these become `qemu.sh` calls after `dotnet build`, with the built image and disk as its defaults. Non-interactive runs (the test tiers, the training boot) are targets.
- **C# in three forms, by size and use** (M4–M6):
  - a transform the build itself consumes, a few dozen lines (a source list out of a CMakeLists, SPIR-V words into a C# array), is an inline task beside the others in `tasks.targets`: no process, no extra file;
  - a single-file tool or generator, whoever runs it, is a file-based C# program with no project (the user's rule) with a `#!/usr/bin/env -S dotnet run` line, in the place of the script it replaces; the SDK compiles it on first run and caches it;
  - code that other code shares or that deserves unit tests (the system test and the GPU harness, which share QEMU, VNC and image code), is a project in the graph, built by `dotnet build` and run from its output.
- **Only the BCL.** JSON, zlib for PNG, sockets, HTTP and XML are in the framework; a port adds no package.
- **Same results.** A generator's port writes exactly what the Python wrote (the committed files are the test); a check reports the same findings; a harness keeps its options, its exit codes (77 for a skip) and its logs' paths, since targets, docs and people use them.

## 5. Stages

Each stage keeps the build working and is committed when its gate is green.

- **M1 — one graph for the IL projects.** The root project builds every IL project; make calls it once instead of its per-app rules, and keeps the native, image and test rules. Closes Tech-Debt B7. Gate: `make check-fast`; the ISOs' and the disk's file lists unchanged.
- **M2 — the image in MSBuild.** The fetches, the native libraries, the asm shim, the export table, the link, the framework list, the metadata, the data disk, the training boot and the ISOs become targets; `dotnet build` builds what `make all` built. Gate: the ISOs' and the disk's file lists and the kernel's export table unchanged; a no-op `dotnet build` boots nothing; `make check-fast` through the new build.
- **M3 — tests and runs; make goes.** The tiers (`Unit`, `Kernel`, `E2e`, `Matrix`, `Check`, the Venus tier, `NetBench`, the GPU reference and baseline targets, `Regen`, `VenusProtocol`, `TreeCheck`, `Clean`) become targets, the interactive runs `qemu.sh` calls; `Makefile` and the `.mk` files are deleted; OS-Plan §7, the READMEs, Engineering-Notes, VS Code's tasks and launch configurations and CI name the new commands; a decision record entry in OS-Plan §4. Gate: `check` and the matrix tier through the new targets; CI green.
- **M4 — the build's and the tools' Python.** The tree checks (`check-structure`, `check-layers`, `check-links`), the shader step (`spirv-cs.py`), the CMake source lists inside `build-native-jit.sh` and `build-native-gc.sh`, the `Regen` generators (`gen-jit-callbacks.py`, `gen-typesystem-sources.py`), `profile-report.py`, the echo server and `qemu.sh`'s NMI. Gate: the checks' findings unchanged; `Regen` and the shader step rewrite nothing; the native libraries' source lists unchanged; `profile-report` gives the same tables from one log; `CheckFast` and `SystemTest` (the echo server's users).
- **M5 — the Venus generator's check.** `gen-venus.py` stays (§3); `HostTest` stops running it. `VenusProtocol` records the SHA-256 of the generator's inputs (venus-protocol's XML and scripts, the subset, the script) and of its outputs beside the outputs, and `HostTest` fails when they no longer match: a changed input or a hand-edited output. Gate: `VenusProtocol` rewrites no generated file; `HostTest` passes, and fails on a touched input or output.
- **M6 — the system test and the GPU harness.** `system-test.py` and `gpu_harness.py` become one project; `python3` leaves the prerequisites and CI. Gate: `Check`, `NetBench` and `VenusTest` (this host has KVM and a GPU with Venus), and `GpuBaseline`'s and the harness's self-test.

## 6. Results

- **M1 (done).** `OsNet.proj` (Microsoft.Build.Traversal 4.1.82, pinned in `global.json`) references every project under the four layers but the kernel and the nucleus; make runs it once per invocation (`il-build`), and the IL outputs hang off it with empty recipes, so an assembly MSBuild does not rewrite keeps its timestamp and the images do not rebuild. A no-op build of the graph takes 1–2 s (make's per-app rules took under one when nothing changed, and started 40 SDKs when everything had). The ISOs' and the data disk's file lists are unchanged; `make check-fast` passes (168 kernel tests). The unit test projects and the tools (HttpLoad) now build with everything else. A broken reused MSBuild node once failed a make-started build (Engineering-Notes).
- **M2 (done).** `dotnet build` at the root builds everything make's `all` built: the kernel's publish is a reference of `OsNet.proj` with `Targets="Publish"`, and the native steps, the framework list, the metadata, the data disk, the JIT cache's training boot and the ISOs are targets (each layer's `layer.targets`, `common/build/image.targets`), with four small inline tasks (`common/build/tasks.targets`) where a step needed a loop or a file's size; the layers' `.mk` files and `image.mk` are gone, and make runs `dotnet build` before its tests. sed, grep, find, cmp, truncate and the shell loops left the image build; `mkfs.fat -C` creates the disk images. Configuration defaults to Release in `Directory.Build.props`. A no-op build takes 1.3 s and rewrites nothing; two things had to give for that: `fetch-musl.sh` no longer touches its stamp (a make workaround), and a target's inputs must be items, since a property function's `;` is escaped and named one file that never exists. The three ISOs' and the disk's file lists and the ISOs' module lines are unchanged; the metadata's bytes depend on the order of its input assemblies, which follows the layers now, not make's lists. `make check-fast` passes (168 kernel tests).

- **M3 (done).** The tiers are targets of `OsNet.proj` (`common/build/tests.targets`): `Unit` (`TreeCheck`, `HostTest`), `Kernel`, `KernelUefi`, `KernelSmp`, `GcStress`, `SystemTest`, `SystemTestUefi`, `GpuTest`, `E2e`, `Matrix`, `CheckFast`, `Check`, `VenusTest`, `NetBench`, and the non-tests `GpuReference`, `GpuBaseline`, `Regen`, `VenusProtocol`; `dotnet clean` also deletes the images. Make's variables are properties (`-p:Tests=`, `Smp`, `Only`, `Cmdline`, `Profile`, `Scenes`, `Force`, `GcStress`, `QemuTimeout`); runs on other CPU counts or command lines are the same project with other global properties, built by the `MSBuild` task without rebuilding the graph. Interactive boots are `common/tools/qemu.sh`, which boots the built image and disk when given no image. `Makefile` and `tests.mk` are gone; the docs, code comments, VS Code's tasks and launch configuration and CI name the targets (OS-Plan D66). `Check` passes in 4 min 18 s under KVM (both firmwares' kernel suites, 168 tests each; the system tests under both; the GPU test). In `Matrix`, UEFI and SMP 1, 2, 4 and 8 passed; GC stress failed once with a heap verification break during `ee.unload_reclaims` and passed when rerun (Tech-Debt C37, root cause unknown). CI was not run: nothing was pushed, and its job still needs make for Blazor Native's `make pack`.

- **M4 (done).** The build's and the tools' Python is C#:
  - the three checks are one file-based program, `common/build/tree-check.cs`, with the same findings line for line;
  - the `Regen` generators are `2-runtime/code/tools/gen-jit-callbacks.cs` (out of `code/jit`, whose `.cs` files the kernel compiles) and `gen-typesystem-sources.cs`; their outputs differ from the Python's only in the line naming the generator;
  - `profile-report.cs` prints the same tables as the Python from one log (a synthetic one over the kernel's real symbols: no profile log was at hand);
  - the shader step is glslc in an `Exec` plus an inline task in `Shaders.targets` that writes the C# array; the six samples' sources differ only in the generator's line;
  - the CMake source lists inside `build-native-jit.sh` and `build-native-gc.sh` are a bash regular expression (no tool at all), with the same 107 and 34 files;
  - the echo server is a file-based program too (`echo-server.cs`), answering byte for byte as the Python did. It binds its four sockets before printing a ready line, and `with-echo-server.sh` starts the command only after that line, so a first-run compile (about 3 s) cannot race the guest. It began as a project for that reason; the user asked for no projects for single-file tools. HttpListener could not serve it: it matches the request's Host header against its prefix, the guest asks for 10.0.2.2, and a wildcard prefix would listen beyond the loopback, so HTTP is a small socket server (the first gate run failed `ee.run_net` on a 404);
  - `qemu.sh`'s NMI goes through `common/tools/qemu-monitor.cs`.

  At the root, a bare `dotnet run tool.cs` takes `OsNet.proj` for the project to run, so the tools' shebang line is `dotnet run --file` (Engineering-Notes). Gate: `CheckFast` (unit tests; 168 kernel tests, the network ones against the new echo server) and `SystemTest` (61 steps) pass.
- **M5 (done).** `VenusProtocol` runs `gen-venus.py`, then writes `3-system/graphics/OsNet.Vulkan/Generated/gen-venus.sha256`: the SHA-256 of venus-protocol's XML and scripts, the subset, the script and the two generated files, in `sha256sum`'s format. `HostTest` checks it with an inline task (`OsNetHashStamp`, `tasks.targets`) and names each file that changed. Regenerating rewrote neither generated file. `HostTest` passes, and fails on a line added to `VK_MESA_venus_protocol.xml` or to `Vulkan.g.cs`. A change to the script itself, even a comment, now needs a `VenusProtocol` run, as a change to its inputs always did.

## 7. Risks

- **No-op cost.** Evaluating and checking 60 projects takes seconds where make took under one. If it hurts the edit-boot loop, the image targets can skip the project graph when asked (a property), or the graph can build with `-graph` and static restore; measure first.
- **Terminal logger.** `dotnet build`'s default logger shows a tool's output only when it is logged as important; a test run's serial output must reach the terminal as it happens, and failures must not be summarised away.
- **Parallel QEMU runs.** Make's `-j` ran independent tiers at once; MSBuild runs one project's targets in order. The tiers already take turns for the echo server's fixed port, so sequential is today's behaviour in practice.
- **The kernel's restore.** The kernel publish restores the NativeAOT runtime pack that the framework list reads; on a clean NuGet cache the list must be computed after the publish, as it is now.
- **A file-based program's first run compiles it** (seconds), and the repository's `Directory.Build.props` applies to it as to any project (warnings as errors, no implicit usings, the analyzers' rule that it starts with `#!`). A tool a target runs must not slow a no-op build; one that runs every build is an inline task instead.
- **A harness port that checks less.** The system test is 1,700 lines of steps, many with timing and pixel checks; a port can silently drop one. Each step's checks are compared with the Python's before it goes, and the first runs keep both logs.

## 8. Open decisions

- The root project's name, and whether the layers' targets files keep make's split one for one.
- Whether the three ISOs stay three (Tech-Debt B8 is independent of this plan).
- Whether a short wrapper (a shell alias, a `Directory.Build.rsp` with logger defaults) is worth having for the long `-t:`/`-p:` command lines.
- Whether Blazor Native's own `make pack` follows; it is that project's decision.
- Where the harness project lives (beside `common/tests`, or the GPU harness in its 4-apps slice with the system test referencing it), and its name.
- Whether `qemu.sh` itself becomes C#; M4 only replaces its Python.

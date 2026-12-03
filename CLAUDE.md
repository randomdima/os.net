# os.net — working here

Instructions for agents and contributors. What os.net is: [README.md](README.md); how to build and run it: [common/Build-And-Run.md](common/Build-And-Run.md). The plan, its phases and decisions: [common/OS-Plan.md](common/OS-Plan.md); where things stand: [common/Status.md](common/Status.md).

## Knowledge lives in the repository

Put what you learn where the next person will look, not in an agent's private memory:

| What | Where |
|---|---|
| A design choice, rule or decision | the plan it belongs to; OS-wide ones in OS-Plan.md (principles, §3, the decisions record §4) |
| A stage's result and measurements | the plan's results section, and Status.md when a phase or track moves |
| A defect, gap or cleanup | the layer's `Tech-Debt.md`, indexed in [common/Tech-Debt.md](common/Tech-Debt.md), under its rules |
| A gotcha, tool, debugging switch or environment fact | [common/Engineering-Notes.md](common/Engineering-Notes.md) |
| How to work here | this file |

Update the doc in the same commit as the change that taught it. A doc that has gone stale is fixed when found. Docs are cited by name and ID (`Tech-Debt C34`, `OS-Plan D64`), so names and IDs are stable.

## How work is done

- **By stages.** OS-Plan's phases (P0–P9) and the tracks' plans (GPU-Plan, GPU-Device-Plan, GPU-Perf-Plan, UI-Plan, System-UI-Plan, Panels-Plan, Input-Plan, Runtime-Perf-Plan, Build-Plan, Hardware-Plan, Remote-Diagnostics-Plan, …) are split into stages. Commit on `master` after each completed stage, once its gate is green, without waiting to be asked. The commit body says in full prose what was done and what was found. `.claude/` and `.tmp/` are never committed.
- **Optional plans wait.** Interrupt-Path-Plan.md is a list of possible improvements: none of its stages starts, or is folded into other work, unless the user asks.
- **Images are definitions.** A variation of the OS (what boots, which apps start, what the image carries) is a JSON file in `common/images` (Build-Plan.md M17), built with `-p:Image=NAME` and booted with `--image=NAME`; never a new MSBuild property, target or hard-coded command line. A tier names the image it boots.
- **Gates.** The test tiers and what to run before a commit are in OS-Plan.md §7. `dotnet build -t:TreeCheck` (folder rules, layer references, links) is part of `dotnet build -t:Unit`.
- **Layout.** Code goes in its layer and slice (Restructure-Plan.md §4.1): unit tests in `<slice>/tests/unit`, IL fixture apps in `<slice>/tests/apps`, in-image suites in `<slice>/tests/image`. Code that runs on the development machine (tools, generators, scripts, runners, harnesses) goes under a `tools/` or `tests/` folder, never beside image code, and builds into `build/host/` (§4.1 rule 7). A program outside .NET that the build or a tier runs is added to `common/build/prerequisites.targets`, and the build's glue is MSBuild targets and C# tasks (`common/build/tasks`), not shell scripts. A setting many projects share goes in the role that `Directory.Build.props`/`.targets` give them, not into each project file, and a package version in `Directory.Packages.props`. A move is a renames-only commit first, then the path fixes.
- **Temporary files** go in `.tmp/` (ignored); scripts there are throwaway, so anything worth keeping becomes a build target or a tool in its slice.
- **Tools are C#, not Python** (Build-Plan M4–M6). A single-file tool is a file-based program with no project (`#!/usr/bin/env -S dotnet run --file`, like `common/build/tools/tree-check.cs`); a project only for code that spans files or is shared; a few lines the build consumes, an inline task. Python stays only in upstream's vendored code and the Venus generator over it (Build-Plan §3); qq tools, outside the repository, may be Python.
- **The UI engine is Blazor Native,** a project of its own beside this one (`../blazor-native`), consumed as packages ([4-apps/ui/README.md](4-apps/ui/README.md)). Engine work happens there, under its own instructions; here only os.net's platform, the desktop and the samples package's use.

## Direction (the user's decisions)

- **.NET is the native platform.** A C# nucleus compiled by ILC hosts the runtime; everything else is IL JIT-compiled in the kernel. ILC is only the boot-image writer: never propose per-app NativeAOT binaries as the app model.
- **Everything in the image is IL;** no native user libraries. Upstream C/C++ is acceptable in the nucleus where dotnet/runtime provides it (RyuJIT, the GC). Prefer official dotnet/runtime source over writing our own (OS-Plan §3.13).
- **Apps are trusted and share objects** (D34) for performance. Isolated apps (P9) are opt-in and reserved for later: never add cost to the trusted path for them, and do not design new features around them.
- **Async where it pays, blocking where it is simpler;** a small preemptive scheduler stays because BCL code blocks.
- **Everything above the platform layer is portable .NET** (OS-Plan §3.14, D64), and **every UI is built on Blazor Native**; Vulkan and driver tests are not UIs (D65).
- **Licences:** only open-source licences with no further conditions (OS-Plan §5.4); check a package, and its build targets, before adopting or even spiking it.
- **Verified on target** (OS-Plan §7): code for a device, firmware or desktop is done only once it has run there; until then its Tech-Debt item says "never run".

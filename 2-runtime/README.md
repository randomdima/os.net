# 2-runtime: the execution engine

What the JIT world needs from the nucleus: types loaded from IL, code compiled by RyuJIT and cached, load contexts and their unloading, isolated universes, app threads and async, and the BCL ABI and exports the nucleus serves. AOT-compiled into the same image as [1-boot](../1-boot/README.md), on which it builds. `OsNet.Kernel.csproj` here is the image: this layer's code over `1-boot/OsNet.Nucleus`, with the upstream ILC projects.

| Slice | Holds | Docs |
|---|---|---|
| `common/` | `engine/` (execution engine, system-host start, statics), `image/` (`KernelMain`, the recovery shell, the in-image test runner), `System.Private.StackTraceMetadata` (the app world's substitute), `tests/` (the layer's unit-test runner, engine suites, the basic IL fixtures and benchmarks) | [Runtime-Perf-Plan.md](common/Runtime-Perf-Plan.md) |
| `types/` | `upstream/` (ILC's type system, compiler pieces, metadata transform), `loader/` (app type system, type loader, runtime types, type heap), `reflection/`, `tools/` (MetadataGen, the type-system source list) | |
| `code/` | `jit/` (JIT host, RyuJIT glue, entry points, stubs, tiering), `jit-native/` (C/C++ glue, its build, libm), `codecache/`, `frames/` (JIT frames, stack-trace names, compilation failures), `tools/` (the JIT-EE callback table's generator) | [GC-Roots-Plan.md](code/GC-Roots-Plan.md) |
| `contexts/` | `loading/` (load contexts, assembly requests, app class library, CoreLib, address map), `isolation/`, `unloading/` | |
| `threading/` | `app-threads/` (app threads, scheduling redirects, continuations) | |
| `abi/` | `system-native/` (the `SystemNative_*` the nucleus serves), `exports/` (kernel and load-context exports, native binding, the export table) | |

Each slice keeps in-image suites in `tests/image`, stock-.NET unit tests in `tests/unit` (`common/tests` runs them) and IL fixtures in `tests/apps`.

Open defects and cleanups of this layer: [Tech-Debt.md](Tech-Debt.md).

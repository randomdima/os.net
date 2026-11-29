# 2-runtime: the execution engine

What the JIT world needs from the nucleus: types loaded from IL, code compiled by RyuJIT and cached, load contexts and their unloading, isolated universes, app threads and async, and the BCL ABI and exports the nucleus serves. AOT-compiled into the same image as [1-boot](../1-boot/README.md), on which it builds; the image's composition root (`KernelMain`) lives here.

| Slice | Holds | Docs |
|---|---|---|
| `common/` | Execution engine and system-host start, statics; the image's composition root; engine bindings for the JIT world | [Runtime-Perf-Plan.md](common/Runtime-Perf-Plan.md) |
| `types/` | Upstream ILC type system, compiler pieces and metadata transform; the app type loader, runtime types, type heap, reflection metadata | |
| `code/` | JIT host and RyuJIT glue, entry points, stubs, tiering; the persistent code cache; JIT frames, stack-trace names, GC roots in JIT frames | [GC-Roots-Plan.md](code/GC-Roots-Plan.md) |
| `contexts/` | Load contexts, assembly requests, app class library; isolation and cross calls; unloading | |
| `threading/` | App threads, scheduling redirects, continuations | |
| `abi/` | `SystemNative_*` the nucleus serves, kernel and load-context exports, native binding | |

Code still lives in `src/` and `native/jit` until stage 4 of [Restructure-Plan.md](../common/Restructure-Plan.md).

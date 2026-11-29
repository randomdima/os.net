# Native support for the in-kernel JIT

Thin glue that lets RyuJIT link into the kernel image. RyuJIT is built from dotnet/runtime `v11.0.0` by `2-runtime/code/jit-native/build-native-jit.sh`. Each file answers one group of the JIT's imports (`2-runtime/code/tools/s1-clrjit/README.md`):

| File | Provides |
|---|---|
| `osnet_crt.c` | Freestanding C library subset: memory and string functions, `strtol`, formatted output (the `vsnprintf` family and `*_s` variants), and stdio stubs. Files never open; output goes to the kernel log. |
| `osnet_cxxrt.cpp` | C++ runtime pieces: `operator new/delete` on the kernel's native heap, static-local guards, and stubs for exception handling. No C++ exception is ever thrown (see below). |
| `osnet_pal.cpp` | The PAL, utilcode and minipal functions the JIT calls: critical sections, `RaiseException`, cycle timer, UTF-16 conversion, logging. |
| `osnet_jit_host.cpp` | The `ICorJitHost` the JIT allocates through. Configuration knobs keep their defaults except `TC_QuickJitForLoops` and `TC_OnStackReplacement`, which are 0: without on-stack replacement, methods with loops are compiled optimized at once. |

Everything else calls into C# through `osnet_*` exports (`OsNet.Kernel.Runtime.Jit.NativeSupport`).

**Fatal JIT errors.** A fatal JIT error (bad IL, an implementation limit, an internal assertion) reaches `osnet_native_fatal` through `RaiseException`, a C++ throw or `DebugBreak`. During a compilation, `NativeSupport.Fatal` throws a C# `InvalidProgramException` through the JIT's frames. That fails only the method being compiled, and the app sees the exception at the call. Outside a compilation, the error is a kernel panic.

The throw skips RyuJIT's own error traps: an inlinee failure fails the whole caller, and the compilation's arena leaks. The engine therefore retries a method the JIT gave up on once with MinOpts, which inlines nothing, as CoreCLR does; only a second failure fails the method. Returning through the JIT's own error path instead remains open (Tech-Debt E5).

**Concurrency.** Several threads compile at a time (P4, Tech-Debt E15). RyuJIT keeps its per-compilation state in a `thread_local`, which the kernel's TLS serves; the static-local guards are atomic, and the critical sections are recursive spinlocks owned by the calling thread.

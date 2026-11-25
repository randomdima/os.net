# Native support for the in-kernel JIT

Thin glue that lets RyuJIT (built from dotnet/runtime `v11.0.0` by `tools/build-native-jit.sh`) link into the kernel image. Each file answers one group of the JIT's imports (`spikes/s1-clrjit/README.md`):

| File | Provides |
|---|---|
| `osnet_crt.c` | Freestanding C library subset: memory and string functions, `strtol`, formatted output (`vsnprintf` family, `*_s` variants), and stdio stubs. Files never open; output goes to the kernel log. |
| `osnet_cxxrt.cpp` | C++ runtime pieces: `operator new/delete` on the kernel's native heap, static-local guards, and stubs for exception handling. The JIT throws only on fatal internal errors, which become kernel panics for now; a real libunwind/libc++abi is the upgrade path. |
| `osnet_pal.cpp` | The PAL, utilcode and minipal functions the JIT calls: critical sections, `RaiseException`, cycle timer, UTF-16 conversion, logging. |
| `osnet_libm.c` | libm entry points. They are stubs that panic until musl's libm is vendored; the JIT calls them only when constant-folding `Math` intrinsics. |
| `osnet_jit_host.cpp` | The `ICorJitHost` the JIT allocates through. Configuration knobs keep their defaults. |

Everything else calls into C# through `osnet_*` exports (OsNet.Kernel.Runtime.Jit.NativeSupport).

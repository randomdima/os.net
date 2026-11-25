# Spike S1: freestanding RyuJIT

**Question** (OS-Plan.md §6): can clrjit be built to run inside the os.net kernel, and what must the kernel provide?

**Result (2026-11-26): feasible, with a bounded and permissively licensed import surface.**

`build.sh` compiles the x64 JIT from dotnet/runtime `v11.0.0` with the kernel's code-generation flags:
- `-mcmodel=kernel -fno-pic -mno-red-zone -fno-stack-protector`;
- C++17, exceptions on, RTTI off.

All 107 sources compile unchanged into one 6.4 MB relocatable object, which imports 125 symbols:

| Group | Count | Plan |
|---|---|---|
| libm (`sin`, `pow`, `sqrt`, …, float and double) | 48 | musl's libm (MIT), compiled freestanding. Exact results matter: the JIT constant-folds `Math` calls. |
| `TGcInfoEncoder<AMD64GcInfoEncoding>` | 20 | Upstream `src/coreclr/gcinfo/gcinfoencoder.cpp` (MIT), built with the same flags. |
| C++ runtime: `__cxa_begin_catch/end_catch/rethrow/guard_*/pure_virtual`, `__gxx_personality_v0`, `_Unwind_Resume`, `std::terminate`, `operator delete`, class typeinfo vtable | 12 | LLVM libunwind in bare-metal mode (`.eh_frame` bounds from the linker, as the kernel already uses) plus the libc++abi pieces (Apache-2.0 with LLVM exception). The JIT's error trap (`PAL_TRY`) is C++ `try/catch`. |
| PAL and utilcode: `RaiseException`, `DebugBreak`, `OutputDebugStringA`, `PAL_InitializeDLL`, `Clr*CriticalSection`, `CycleTimer` | 10 | Thin shims over the kernel. `RaiseException` throws the PAL's `PAL_SEHException`. |
| libc: `mem*`, `str*`, `*printf*_s`, `strtol`, stdio (`fopen`, `fprintf`, …) | 31 | Freestanding implementations. File I/O exists only for JIT dumps: return failure. |
| minipal: hires ticks, UTF-16→UTF-8, log | 4 | TSC, a small converter, serial log. |

**What the spike also showed.**
- The JIT is the easy half. Its EE side, `ICorJitInfo`, is implemented in managed code by ILC's `CorInfoImpl` and type system.
- Those require the full BCL: collections, `System.Reflection.Metadata`, LINQ.
- So the kernel world must move from Test.CoreLib to the real System.Private.CoreLib (M2's last step) before the in-kernel JIT host (M4) can be built.

**Not yet done:**
- linking the JIT into the kernel against the shims above;
- running `jitStartup`/`getJit` and compiling a method in QEMU (spike completion criteria).

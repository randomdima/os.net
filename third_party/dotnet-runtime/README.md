# dotnet/runtime (vendored subset)

Unmodified files from https://github.com/dotnet/runtime at tag `v11.0.0` (commit `deae2e32bf0e018e09d64597b7c59b62b73bb3ce`), MIT licensed (see `LICENSE.TXT`). Paths mirror the upstream repository.

These files are NativeAOT's managed runtime layer:
- `Runtime.Base`: casting, interface dispatch, exception dispatch, boxing.
- `Test.CoreLib`: the minimal system module built on `Runtime.Base`.
- The shared type, module and dispatch definitions that ILC writes.

os.net compiles them into its kernel-world system module (`src/CoreLib`) and implements their native imports in the kernel (`src/Kernel/Runtime`), instead of NativeAOT's C++ runtime.

Do not edit these files. Adapt behaviour from `src/CoreLib`, or record a deliberate patch in this file. Update them only together with the pinned ILCompiler version (`Makefile`, `ILC_VERSION`).

## Substitutions

Files that os.net compiles in place of an upstream file:

| Upstream file (not compiled) | Replacement | Why |
|---|---|---|
| `Test.CoreLib/src/System/Runtime/CompilerServices/ClassConstructorRunner.cs` | `src/CoreLib/OsNet/ClassConstructorRunner.cs` | Upstream spins forever when a class constructor re-enters its own type, which the CLR allows on the initialising thread. |
| `Test.CoreLib/src/Internal/Runtime/Dispatch.cs` | `src/CoreLib/OsNet/Dispatch.cs` | Upstream's Test.CoreLib stub cannot resolve interface dispatch cells. The replacement follows the full CoreLib's `ResolveDispatch` for static cells. |

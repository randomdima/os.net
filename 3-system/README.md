# 3-system: the system host

The JIT-compiled Generic Host the nucleus starts at boot: its composition root, drivers as services over capabilities, OS services, the platform ABI adapters apps call through the BCL, and the contracts (the layer's upward API, the only part apps may reference).

| Slice | Holds | Docs |
|---|---|---|
| `common/` | `OsNet.Abstractions` (contracts and ports), `OsNet.Runtime` (app API and engine bindings), `OsNet.Drivers` (capabilities, PCI, virtio, display, input, GPU drivers), `tests/` (the layer's unit-test runner) | |
| `host/` | `OsNet.Host`, the composition root, grouped by slice: `core/` (start, lifetimes, restart policy, command line, power, status, self-tests), `apps/` (app manager, code cache), `shell/`, `input/`, `io/`, `graphics/`; `OsNet.Platform` (the BCL ABI adapters); `tests/` | |
| `io/` | `storage/` (`OsNet.Storage`: FAT, VFS) and `network/` (`OsNet.Network`: IPv4, TCP, UDP, DHCP, DNS; tools: `HttpLoad`; the echo server the tests talk to is the QEMU runner's, `common/tools/qemu`), each with its tests and IL fixtures | |
| `input/` | Tests and IL fixtures of the input path (its service is in `host/OsNet.Host/input`, its drivers and layouts in `common/OsNet.Drivers`) | [Input-Plan.md](input/Input-Plan.md) |
| `graphics/` | `OsNet.Vulkan` (the Vulkan front end and Venus backend); `tools/` (the encoder generator, venus-protocol, reference streams, the Venus reference guest); `tests/` | [GPU-Plan.md](graphics/GPU-Plan.md) |

Every slice keeps unit tests in `tests/unit` (run by `common/tests`, `dotnet build -t:HostTest`) and IL fixtures in `tests/apps`.

`OsNet.Drivers` and `OsNet.Host` are whole assemblies spanning slices, grouped by slice inside; a split per slice waits for a boot measurement ([Restructure-Plan.md](../common/Restructure-Plan.md) open decision 2). `OsNet.Runtime` and `OsNet.Abstractions` serve apps too; splitting them is Tech-Debt L1 and L6; the portability review of 2026-11-30 recommends splitting `OsNet.Runtime` and marking `OsNet.Abstractions`' ports, for the user to decide.

Open defects and cleanups of this layer: [Tech-Debt.md](Tech-Debt.md).

# 3-system: the system host

The JIT-compiled Generic Host the nucleus starts at boot: its composition root, drivers as services over capabilities, OS services, the platform ABI adapters apps call through the BCL, and the contracts (the layer's upward API, the only part apps may reference).

| Slice | Holds | Docs |
|---|---|---|
| `common/` | Contracts and ports (`OsNet.Abstractions`), hardware capabilities and PCI, the virtio transport, the layer's unit-test runner | |
| `host/` | Composition root, lifetimes, restart policy, kernel command line, power, status; the shell and terminal | |
| `apps/` | App manager, code-cache service, the platform ABI (`OsNet.Platform`) | |
| `io/` | Storage (virtio-blk, FAT, VFS) and network (virtio-net, IPv4, TCP, UDP, DHCP, DNS, sockets) | |
| `input/` | virtio-input, PS/2 service, input service, keyboard layouts, pointer cursor | [Input-Plan.md](input/Input-Plan.md) |
| `graphics/` | Display (firmware framebuffer, EDID, text screen), virtio-gpu, the Vulkan front end and Venus backend | [GPU-Plan.md](graphics/GPU-Plan.md) |

Code still lives in `host/` and `framework/` until stage 3 of [Restructure-Plan.md](../common/Restructure-Plan.md).

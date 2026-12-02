# GPU plan: managed AMD driver and Vulkan

A GPU stack for os.net in which every piece of CPU-side code is IL:

- a driver for AMD Radeon GPUs, running as a host service like virtio-blk and virtio-net;
- a shader compiler from SPIR-V to the RDNA instruction set;
- a Vulkan implementation that apps call.

No Mesa, no LLVM, no native libraries. GPU firmware that runs on the GPU's own microcontrollers is the one non-IL input (§4.1).

**The work runs as two tracks, in order.**

- **Virtual track (V0–V5), first:** QEMU's virtual GPU. It brings up, under KVM and without passthrough:
  - a virtio-gpu driver for 2D display;
  - the 3D plumbing virtio-gpu offers;
  - the Vulkan front end, with Venus as its first backend. Venus serialises Vulkan calls to the host's driver, RADV.
- **Hardware track (G0–G10), second:** the managed AMD driver, shader compiler and native backend, which plug in under the same front end.

The virtual track proves the parts the two tracks share: the platform plumbing, the front end, app binding and presentation. Its outputs then become the hardware track's interim display (virtio-gpu 2D) and its reference renderer (Venus, which runs on RADV).

This plan's own scope is IL-only graphics with no UI toolkit: apps get Vulkan, and nothing above it is in scope here. The UI above it is UI-Plan.md's, which replaced OS-Plan §1's "a GUI" non-goal with "a window system or compositor". The per-milestone placement in OS-Plan §6 is an open decision (§8).

## 1. Starting point

**In the OS.**

- The host owns PCI devices through the nucleus's capability API: MMIO, DMA, interrupt lines, port I/O and PCI config (P3, `1-boot/devices/capabilities/Capabilities.cs`, `3-system/common/OsNet.Drivers/`).
- The console draws on a display surface (`IDisplaySurface`, `3-system/common/OsNet.Drivers/Display/TextScreen.cs`): a virtio-gpu scanout when the machine has one (V1), else the firmware's linear framebuffer.
- Vulkan apps present through a swapchain over the presentation port (`IPresentationPort`, V4); with virtio-gpu-gl its images are scanned out in place.
- BAR mappings are checked against the BAR's size, which the nucleus probes at enumeration, and are uncached, write-combining or write-back, with 2 MiB pages for large ranges (V2, OS-Plan D47). A 64-bit prefetchable BAR of 4 GiB maps under both firmwares with QEMU's default q35 window.
- The JIT stops at x86-64-v2 (D10). The guest has 512 MiB of RAM (`common/tools/qemu`).
- QEMU runs under KVM wherever `/dev/kvm` is writable (`common/tools/qemu`, `common/tests/system`), which the sandbox now grants.

**On this machine** (read from `/sys/class/drm/card*/device/ip_discovery` on the host):

| | Radeon RX 9070 (Navi 48) | Ryzen 9700X iGPU (Granite Ridge) |
|---|---|---|
| PCI id, slot | 1002:7550, 03:00.0, IOMMU group 14 (its HDMI audio, 03:00.1, in group 15) | 1002:13c0, 0e:00.0, IOMMU group 25 |
| Role on the host | drives both monitors (HDMI-A-1, HDMI-A-2) | no display connected |
| Graphics (GC) | 12.0.1 (RDNA 4, gfx1201) | 10.3.6 (RDNA 2, 2 CUs) |
| Security processor, PSP (MP0) | 14.0.3 | 13.0.5 |
| Power/clock firmware, SMU (MP1) | 14.0.3 | 13.0.5 |
| Copy engine (SDMA) | 7.0.1 (×2), plus a light SDMA (LSDMA) 7.0.1 | 5.2.6 |
| Display (DMU/DCN) | 4.1.0 | 3.1.5 |
| Memory hub (MMHUB), interrupts (OSSSYS) | 4.1.0, 7.0.0 | 2.4.1, 5.2.1 |
| Memory | dedicated VRAM (UMC 8.14.0) | carve-out of system RAM (UMC 9.5.0) |

- The host IOMMU is on.
- The sandbox (dev-toolbox) has:
  - the userspace graphics stack: `mesa-vulkan-drivers` 26.2, `vulkan-loader`, `vulkan-tools`, the validation layers, and the shader tools `glslc`, `glslang` and `spirv-tools`;
  - the GPU firmware: `amd-gpu-firmware` (20261019), compressed in `/lib/firmware/amdgpu`;
  - QEMU 11.1.3 with `virtio-gpu-pci`, `virtio-vga` and `virtio-gpu-gl-pci` (properties `blob`, `venus`, `hostmem`, `drm_native_context`), and the displays `none`, `gtk` and `egl-headless`;
  - virglrenderer 1.3.0 with Venus's render server (`/usr/libexec/virgl_render_server`);
  - the host's render nodes (`/dev/dri/renderD128`, `renderD129`), but not `/dev/udmabuf`.
- Venus needs:
  - virglrenderer 1.0 or later;
  - a device configured like `-device virtio-gpu-gl,hostmem=…,blob=true,venus=true` with a GL-capable display ([Mesa Venus docs](https://docs.mesa3d.org/drivers/venus.html), [QEMU virtio-gpu docs](https://www.qemu.org/docs/master/system/devices/virtio/virtio-gpu.html)).
- One reported pitfall: mapping host-memory blobs needed a KVM fix for compound pages ([QEMU series](https://lore.kernel.org/all/20231219075320.165227-1-ray.huang@amd.com/T/)). It does not show on this host (kernel 7.3.4, V0 below).

**References**, all freely licensed or published by AMD:

- **ISA guides.** The RDNA 4 and RDNA 2 instruction-set guides ([RDNA 4 ISA](https://amd.com/content/dam/amd/en/documents/radeon-tech-docs/instruction-set-architectures/rdna4-instruction-set-architecture.pdf), [RDNA 2 ISA](https://www.amd.com/system/files/TechDocs/rdna2-shader-instruction-set-architecture.pdf)).
- **Machine-readable ISA.** AMD's ISA in XML, covering instructions, encodings and operands ([GPUOpen](https://gpuopen.com/machine-readable-isa/)).
- **The Linux driver.**
  - The amdgpu kernel driver, organised by IP block, with IP discovery from the table at the top of VRAM ([kernel docs](https://dri.freedesktop.org/docs/drm/gpu/amdgpu.html), [core design](https://docs.kernel.org/gpu/amdgpu/driver-core.html)).
  - Its MicroEngine Scheduler (MES) documentation ([MES](https://docs.kernel.org/gpu/amdgpu/gc/mes.html)).
  - Its register headers (`drivers/gpu/drm/amd/include/asic_reg/`) and packet headers (`nvd.h`, `soc15d.h`).
- **Mesa.**
  - Register and packet databases: `src/amd/registers/gfx12.json`, `pkt3.json` ([tree](https://fuchsia.googlesource.com/third_party/mesa/+/refs/heads/main/src/amd/registers)).
  - The ACO shader compiler ([README](https://android.googlesource.com/platform/external/mesa3d/+/b2fa2d99ae2/src/amd/compiler/README.md)) and the address library (`src/amd/addrlib`).
- **tinygrad's AM driver.** A userspace driver for RDNA 3 and RDNA 4 that brings the GPU up without amdgpu ([AM docs](https://docs.tinygrad.org/developer/am/)). It is the closest precedent for this plan:
  - one kernel page table (VMID 0);
  - one compute queue bound directly to the compute engine (MEC) and one SDMA queue, bypassing MES;
  - three handoff states (not initialized, initialized by amdgpu, initialized by AM), with a mode-1 reset for the second.
- **A bring-up order seen in practice:** IP discovery, interrupt handler (IH), memory controller (GMC), PSP with its secure OS (sOS) and trusted memory region (TMR), firmware load, SMU, RLC, command processor (CP), MES, GFX, SDMA ([mac-amdgpu](https://github.com/lemonade-sdk/mac-amdgpu)). It is one project's order, not an authority.

## 2. Goal and success criteria

**Virtual track.** The criteria:

- A managed virtio-gpu driver shows the console and test images in QEMU's window, with mode changes and damage-based flushes.
- The managed Vulkan front end runs compute samples and a presented triangle through its Venus backend under KVM.
- Those samples run unmodified through existing .NET Vulkan bindings.
- An opt-in test target runs them, and checks their output against stored reference images.

**Hardware track:**

- **A managed driver initialises a real AMD GPU from power-on or from a reset.** That covers IP discovery, interrupts, memory, firmware through the PSP, power management, and graphics, compute and copy queues. It is all IL in `host/`, with no Linux code running anywhere in the guest.
- **A managed shader compiler turns SPIR-V into RDNA machine code** for compute shaders first, then vertex and fragment shaders.
- **A managed Vulkan implementation runs unmodified Vulkan app code:**
  - compute dispatches;
  - an offscreen triangle that matches a reference image;
  - finally a swapchain presented on a monitor through the GPU's own display engine.
- **Measured progress per milestone (§5):** each milestone is demonstrable on the hardware, and the driver's host-independent logic is tested on stock .NET (OS-Plan principle 8).
- **Safety:**
  - a GPU hang or fault caused by an app is detected, and it ends that app's GPU work without taking down the host (OS-Plan P6 semantics);
  - the firmware keeps thermal and fan control throughout;
  - the driver never overrides voltages or clocks.

Not goals: Vulkan conformance certification, video decode (VCN), ray tracing, mesh shaders, colour compression (DCC), multi-GPU, and any UI toolkit or window system.

## 3. Options considered

### 3.0 Virtual first, or hardware first

- **Virtual first. Chosen.**
  - Iteration is a VM boot, not a passthrough reset that may need a host reboot.
  - It tests the front end, app binding, presentation and platform plumbing before the hardware-only parts exist.
  - It gives an early end-to-end result.
  - It produces a reference renderer that runs inside os.net.
  - **The cost:** the Venus protocol encoder, which only the virtual track needs.
- **Hardware first.** It reaches the goal's hard parts sooner, but every front-end bug would be debugged on top of an unproven driver.

### 3.1 First hardware target GPU

- **A. The RX 9070 (RDNA 4) through VFIO passthrough. Recommended.** The monitors move to the motherboard's outputs so the iGPU drives the host desktop.
  - **For:** it is the GPU worth driving; tinygrad's AM driver supports RDNA 4 as a working reference; and the RDNA 4 ISA guide is current.
  - **Against:** the desktop changes; reset after a VM stops is widely reported as unreliable on Navi 48, with host freezes and stuck D3 states ([reports](https://forum.proxmox.com/threads/amd-radeon-gpu-passthrough-infamous-reset-bug.186112/)). The working practice is unbinding and rebinding around VM runs, or a host reboot.
- **B. The iGPU (RDNA 2) through passthrough.**
  - **For:** the host desktop is untouched.
  - **Against:**
    - it is an APU with carve-out memory and quirks of its own;
    - passthrough needs the right firmware image (VBIOS) and graphics-driver ROM passed as `romfile`, and reset is unreliable there too ([reports](https://forum.proxmox.com/threads/solved-proxmox-8-3-5-kernel-6-11-11-1-unable-to-passthrough-amd-igpu-ryzen-7-9800x3d-granite-ridge-on-x870e-mobo.163873/latest));
    - no managed-style reference driver exists for it, and its graphics core (GC 10.3) differs a lot from GC 12, so little of the work carries over.
- **C. Bare metal, booting os.net from USB.**
  - **For:** no virtualisation quirks.
  - **Against:** every iteration reboots the workstation. Debugging is serial-only, or blind.
  - **Keep it as the later real-hardware path** (OS-Plan "Later").

### 3.2 Command submission

- **Kernel queues bound directly to hardware queue slots. Recommended first.** The driver writes the queue descriptor (MQD) into a hardware queue slot (HQD) on the compute engine (MEC) and the graphics pipe, exactly as AM does. It is simple and deterministic.
- **MES-managed queues:** the MES firmware maps and time-slices many queues. On GFX12 the graphics pipe has 8 queues: queue 0 for the kernel and 1–7 for MES ([patch](https://lists.freedesktop.org/archives/amd-gfx/2024-October/115841.html)). This is needed for many apps with their own queues; it comes later (milestone G10).

### 3.3 Display

- **Inherit the firmware's scanout.** Not viable as the final path. Once a native driver reinitialises the GPU, none of the firmware's display state survives, and modern links need training, so registers can't simply be restored ([amd-gfx thread](https://lists.freedesktop.org/archives/amd-gfx/2021-December/072430.html)). It may survive a bring-up that never resets the display block; a spike (G1) finds out.
- **Interim presentation: copy into a virtio-gpu 2D resource.** The passthrough VM keeps a virtio-gpu device beside the 9070. The AMD driver renders offscreen, the frame is copied into a virtio-gpu 2D resource, and the changed region is flushed to QEMU's window. The virtual track's driver (V1) does the displaying, so it unblocks swapchain work on hardware long before the display engine exists. The inherited firmware framebuffer is only the fallback. On the virtual track (V4) the swapchain's images are Venus memory exported as dma-buf blobs, which the scanout shows in place (SET_SCANOUT_BLOB); the copy into a 2D resource stays as the port's other path, the one G8 uses.
- **The display engine (DCN 4.1 with its DMUB firmware). Final:** mode setting, link training, scanout from VRAM, vertical-blank interrupts, page flips. It is the largest single block of driver logic, so it gets its own milestone (G9), late.

### 3.4 How apps reach Vulkan

- **The C ABI.** Existing .NET Vulkan bindings (Silk.NET, Vortice) P/Invoke `vulkan-1`. Those calls bind to managed entry points, the way BCL P/Invokes bind to `[AbiExport]` methods (D18).
  - **For:** unmodified Vulkan code.
  - **Against:** every call marshals through pointers and structure chains; the entry points become app ABI under D19's privilege rules.
- **A managed API contract,** the same object model exposed as interfaces in a contract assembly.
  - **For:** no marshalling, and it fits D34's sharing rules.
  - **Against:** it isn't "Vulkan" to existing code.
- **Recommendation:** the C ABI as the compatibility surface, implemented over an internal managed core that a managed contract can expose later. Since V3: bindings load `libvulkan.so.1` through NativeLibrary, which the host answers with managed entry points (OS-Plan D48).

### 3.5 Shader compiler

- **Port ACO's architecture to C#. Recommended.** It is proven on RDNA, MIT-licensed and documented:
  - SSA intermediate code with divergence analysis, so each value lands in a scalar register (SGPR) or a vector register (VGPR);
  - a logical control-flow graph plus a linear one that models how the hardware executes divergent code;
  - register allocation on SSA, with spilling to scratch memory;
  - insertion of the counter waits (`s_waitcnt`) and wait states the hardware needs.
- **The front end:** a SPIR-V reader with our own NIR-like intermediate code, much smaller than NIR.
- **Instruction encodings:** generated from AMD's machine-readable ISA XML.
- **Rejected: a hand-written RDNA assembler only.** It is fine for the first kernels (G4), but it does not scale.
- **Later: compile IL to SPIR-V,** for shaders written in C#. A separate project.

## 4. Key design decisions and constraints

### 4.0 One Vulkan front end, two backends

- **The front end owns everything an app sees:**
  - the API surface;
  - handles, object lifetimes and per-app ownership (P6);
  - argument validation in debug builds;
  - surfaces and swapchains;
  - the app binding.
- **Backends implement an internal interface below it.**
  - **The Venus backend** forwards objects and commands to the host.
  - **The AMD backend** implements the same interface with its own memory manager, command encoding and compiler.
- **Design the interface around what the AMD backend needs, not around Venus.** That means:
  - memory types and heaps;
  - command recording into backend command buffers;
  - submission on queues, signalled through fences;
  - pipeline creation from SPIR-V.

  Venus implements it at a higher level by forwarding. An interface shaped by Venus would hide what the native backend must control, and would have to be redone for G6.
- **Presentation is a separate port with two implementations:**
  - setting a virtio-gpu resource as the scanout and flushing it (virtual track, and interim on hardware);
  - display-engine page flips (G9).

  A swapchain sees only that port. Its seed is V1's `IDisplaySurface` (`3-system/common/OsNet.Abstractions`): one consumer draws rows, presents damaged rectangles, and applies the mode the display asks for.

  Since V4 the port is `IPresentationPort` (`3-system/common/OsNet.Abstractions`): an `IDisplaySurface` (rows to copy into, presents) that can also show a `ScanoutBuffer` in place (`Show`, which blocks until the device has taken it since GPU-Perf-Plan.md F1: a virtio-gpu blob now, a VRAM address for G9's page flips), with its refresh rate, the size the display asks for, and whether it was lost. The screen lease (`IScreenLease`) is one.

### 4.1 Firmware

The GPU does not run without AMD's firmware for the PSP, SMU, RLC, CP/MEC, MES, SDMA and DMUB. That firmware executes on the GPU's own microcontrollers, not on the CPU, so it is outside "all code is IL".

- **Licence:** binary-only redistribution with no modification ([Debian's classification](https://metadata.ftp-master.debian.org/changelogs/non-free/f/firmware-nonfree/stable_firmware-amd-graphics.copyright)). So it is never committed to the public repo.
- **The build takes it from `linux-firmware`,** fetched at a pinned commit from linux-firmware's own repository, uncompressed, into the image's `/system/amdgpu-firmware.tar` (OS-Plan D70). Since GPU-Device-Plan R6 this is built for the 780M (GPU-Device-Plan §4.2): the distribution's compressed copy (`amd-gpu-firmware`, §1) is not read, so the pin alone decides the bytes.
- **Integrity:** firmware is selected by IP version (§1 table) and checked against a manifest of hashes kept in the repo, by the build and again by the driver.

### 4.2 Where things run

- **The driver is host code**, in a new driver assembly next to `OsNet.Drivers`, built only on ports and capabilities (D21). The nucleus learns nothing about GPUs.
- **New capability features:**
  - large BAR mappings, bounds-checked (closes S28; done in V2);
  - write-combining and uncached caching modes, through the PAT (done in V2, with write-back for host memory a virtual device exposes);
  - large DMA allocations, plus a scatter list for memory the GPU reaches through its system-memory page table (GART);
  - several MSI-X vectors.
- **VM layout:** a big enough 64-bit PCI window in QEMU for a full-size VRAM BAR (resizable BAR), and several GiB of guest RAM. V2 found QEMU's default q35 window large enough for a 4 GiB BAR under SeaBIOS (placed at 0xfff00000000) and OVMF (0x380000000000); a 16 GiB VRAM BAR is G0's to check.

### 4.3 Per-generation code without copy-paste

- **IP discovery drives everything.** Each IP block (GMC, IH, PSP, SMU, GC, SDMA, DCN) is an interface with one implementation per hardware version.
- **The selection table is data,** read from the discovery table, as in amdgpu.
- **Registers, fields and packet layouts are generated into C# at build time** from the kernel's register headers or Mesa's JSON databases, both MIT. Hand-written register offsets are not allowed.
- **Porting from the Linux amdgpu driver is allowed with notices.** Its files under `drivers/gpu/drm/amd` carry a permissive MIT-style licence; confirm per file.

### 4.4 Memory and isolation

- **VRAM:** a buddy allocator. CPU-visible VRAM goes through the BAR, and system memory through the GART.
- **Page tables:** the kernel context uses VMID 0, as AM does.
- **Apps get their own GPU address spaces (VMIDs) from G10.** Until then, only trusted apps may use the GPU, because a command buffer can reach any memory mapped for VMID 0.
- **The GPU can write anywhere in guest memory it is given a mapping for.** The host IOMMU confines it to the guest, but inside the guest a driver bug can corrupt the nucleus. The mitigation is an allocation discipline: every GPU mapping is owned and revocable, and released memory is unmapped before it is reused.
- **App stop (P6):** stopping an app waits for or cancels its GPU work, then frees its GPU memory. A GPU fault or hang attributed to an app ends that app.

### 4.5 Synchronisation and errors

- **Fences** are memory writes at end-of-pipe (`RELEASE_MEM`) plus an interrupt. Waits block on interrupt lines (D20).
- **Hang detection:** a timeout per submission. Recovery escalates from resetting the queue, to a soft reset of the engine, to a mode-1 reset through the PSP/SMU.
- **A state flag in a scratch register** says the GPU is already initialised by us, so a guest reboot can skip the full bring-up (AM's third state).

### 4.5a Rules that keep later runtime-performance work transparent

The GPU work runs before Runtime-Perf-Plan.md. These rules let that plan land later without re-examining GPU code:

- **Device memory is pinned and owned by its driver; it never moves and outlives the device's use of it** (OS-Plan D72). Anything a GPU or virtio-gpu reads or writes is either DMA memory, memory the device brings (a BAR, the carve-out), or a pinned GC array its driver holds and gives the device once by its frames (`OsNetCap_PhysicalRuns`). That covers command rings, resources, staging, fences, blobs and the host-visible region. A compacting collector (Runtime-Perf-Plan S4) never moves a pinned object, and the GC heap's pages stay mapped to the same frames for the whole boot, so nothing moves under a device; the driver lets go only after the device stops using the memory, and keeps it for the rest of the boot when it cannot prove that. The AMD driver's system memory is such an array (GPU-Device-Plan §3.5); virtio-gpu still uses DMA buffers. *(Until 2026-12-02 the rule was "device-visible memory never lives on the GC heap"; the user replaced it, since per-allocation DMA memory and GART updates were the workarounds it forced.)*
- **No allocations per frame or per submission:**
  - command recording, submission, fence waits and presentation reuse pooled objects;
  - collection pauses then cost headroom, never stutter.
- **Ordinary code, not workarounds for the current JIT.** Use interfaces, generics and the default comparers where they fit; no manual devirtualisation. The JIT work (E13, the D40 tax) speeds this code up as written. Sealing classes is fine.
- **The GPU work has its own baselines:** submission overhead, fence round trip, frame pacing, and copy throughput, recorded from V5 on (`4-apps/graphics/tests/harness/gpu-baseline.json`, judged by every `dotnet build -t:VenusTest`; OS-Plan D54). Runtime-performance changes show up there without anyone reading the GPU code.
- **The shared parts' own performance work** (presenter, pacing, latency, damage, GPU timestamps) is [GPU-Perf-Plan.md](GPU-Perf-Plan.md), under these rules.

### 4.6 Vulkan scope

- **Vulkan 1.3**, with the features a compute-plus-raster engine needs. Declared non-conformant.
- **Images:** layouts and swizzle modes come from a port of AMD's address library (addrlib, MIT). The first images are linear or the simplest tiled mode.
- **Graphics pipelines** go through next-generation geometry (NGG) primitive shaders, which GFX12 requires. There is no legacy geometry path to fall back on.
- **Barriers** become cache flushes and invalidations through `ACQUIRE_MEM`/`RELEASE_MEM`.

## 5. Milestones

Each milestone is demonstrable and has its own decision record.

### 5.1 Virtual track (first)

| | Milestone | Shows | Gate |
|---|---|---|---|
| V0 | Environment | KVM; `virglrenderer` and the GL-capable virtio-gpu QEMU devices in the sandbox; Venus reachable from a Linux guest or virglrenderer's `vtest` to confirm the host side works | dev-toolbox packages; KVM grant |
| V1 | virtio-gpu 2D | managed driver over the existing virtio transport: display info, 2D resources, attaching guest memory, transfer and flush, scanout, cursor, fenced commands; the console and test images in QEMU's window, including mode changes on window resize | V0 |
| V2 | virtio-gpu 3D plumbing | 3D, context-init and blob features; list protocol capabilities and open a Venus context; blob resources; the host-visible memory region mapped as a large BAR (S28); fences per ring through interrupts | V1; write-combining |
| V3 | Front end + Venus compute | the front end and backend interface (§4.0); Venus encoder generated from `vk.xml` and venus-protocol; instance, device, memory, buffers, descriptor sets, compute pipelines from SPIR-V, command buffers, fences and barriers; compute samples through unmodified bindings | V2 |
| V4 | Venus graphics + presentation | images, render passes or dynamic rendering, graphics pipelines; swapchain over the presentation port with blob scanout; a presented, animated triangle | V3 |
| V5 | Harness | sample apps plus reference images; an opt-in test target needing KVM and a host GPU; performance baselines (submission overhead, frame pacing) | V4 |

The shader compiler (G5) can start on stock .NET during V3–V5, against recorded expectations and a managed RDNA wave interpreter (§7), since Venus doesn't need it.

**V0 result (done, 2026-11-27).** The host side of Venus works under KVM. `3-system/graphics/tools/venus-guest/venus-guest.sh` (a C# file-based program since Build-Plan M16, `venus-guest.cs`) boots a Fedora 45 Cloud guest with a NoCloud seed; the guest installs Mesa, runs `vulkaninfo --summary` and a host-visible memory check (`3-system/graphics/tools/venus-guest/hostvisible.c`), and powers off. Findings:

- **Devices.** The guest sees "Virtio-GPU Venus (AMD Radeon RX 9070 XT (RADV GFX1201))", the iGPU ("RADV RAPHAEL_MENDOCINO") and llvmpipe, all as driver `venus` with Vulkan 1.4.334. Its kernel reports `features: +virgl +edid +resource_blob +host_visible`.
- **Host-memory blobs.** A 4 MiB host-visible, coherent allocation maps and holds what `vkCmdFillBuffer` wrote: the KVM compound-page issue (§1) does not show.
- **The working command line** (headless; `--gtk` swaps the display for `gtk,gl=on`):

  ```
  qemu-system-x86_64 -machine q35,memory-backend=ram -accel kvm -cpu host -smp 4 -m 4G
      -object memory-backend-memfd,id=ram,size=4G -nodefaults -vga none -display egl-headless
      -device virtio-gpu-gl-pci,blob=true,venus=true,hostmem=1G …
  ```

  The memfd backend follows Mesa's Venus documentation (guest RAM the render server can share); `/dev/udmabuf` is not needed with virglrenderer.
- **Open.**
  - QEMU segfaults when the guest powers off after a Venus session (exit status 139, twice in two runs), after every result is in. The sandbox has no access to the core dumps, so it is not investigated.
  - `gtk,gl=on` is not tried yet: V0 ran headless.

**V1 result (done, 2026-11-27).** A managed virtio-gpu driver (`3-system/common/OsNet.Drivers/Virtio/VirtioGpu.cs`, device `gpu0`) runs over the existing transport, which gained a configuration-change interrupt and queues without a line. It drives virtio-gpu-pci and virtio-vga; `dotnet run --project common/tools/qemu -- --gpu=2d` boots with virtio-vga in a GTK window. Decision record: OS-Plan D46.

- **Commands.** Display information and EDID; 2D resources backed by DMA memory in runs of whole rows (2 MiB each, so no large contiguous run is needed); attach backing, transfer to the host, flush, set scanout, unreference. Every control command is fenced, and its response must echo the fence. The submitter blocks until the completion thread, on the control queue's MSI-X line, finishes the command. Cursor updates and moves go on the cursor queue, which is reclaimed lazily without interrupts.
- **Errors are reported, not hung on.** An error response throws `VirtioGpuException` naming it (`ERR_INVALID_RESOURCE_ID`, `ERR_OUT_OF_MEMORY`, `ERR_INVALID_SCANOUT_ID`, …) to the command's caller. A command not answered within 5 s throws too, and its slot is retired. The console's surface counts failures rather than failing the console's writers.
- **The console.** `TextScreen` draws on an `IDisplaySurface`: the scanout (`VirtioGpuScanout`) when there is a GPU, else the firmware framebuffer. A write presents the band of rows it changed: one transfer and one flush. The host claims the firmware framebuffer either way, so the nucleus log stays on serial (OS-Plan D22). When the host stops, the device reset hands virtio-vga back to its VGA side, where the recovery shell draws.
- **Mode changes.** A resized window raises a display event on the configuration interrupt. The driver rereads the display information and tells the scanout, which asks its consumer. The console then applies it under its own lock: a resource of the new size is drawn, set on the scanout at the next present, and the old one destroyed.
- **Shell.** `gpu` shows the device, the requested and EDID modes, and counters. `gpu pattern` shows colour bars in a resource of their own for a while; `gpu cursor [hide]` defines and moves an arrow cursor; `gpu wait-mode` waits for a mode change; `gpu bench` measures presents.
- **Tests.**
  - `host.virtio_gpu_*` in `dotnet build -t:Kernel` and `dotnet build -t:KernelUefi`, which now boot with virtio-vga: display information against EDID; presents and fences; four error responses reported within 1 ms, with the device still working afterwards; cursor commands consumed.
  - `dotnet build -t:GpuTest` (`system-test --gpu` (`common/tests/system`)):
    - the console and the colour bars, checked through QEMU's `screendump`;
    - the cursor;
    - a mode change from 1280×800 to 1152×720, asked for through QEMU's VNC server (`SetDesktopSize`, the same `dpy_set_ui_info` path a resized GTK window takes);
    - the recovery shell back on the VGA side, and a restarted host in the new mode;
    - `gpu bench`.
  - `DisplayTests` on stock .NET: the text screen on an in-memory surface (damage bands, scrolling, mode changes), and EDID parsing.
- **Baseline** (`gpu bench` in `dotnet build -t:GpuTest`: KVM, 4 CPUs, 1280×800, no display attached, so QEMU's flush only updates its own surface):

  | Measurement | Median | p90 | Allocated |
  |---|---|---|---|
  | Full-screen present (4000 KiB): transfer and flush | 0.105–0.106 ms (about 36 GiB/s) | 0.113 ms | 0 B |
  | One text row (16 lines, 80 KiB) | 0.044 ms | 0.046–0.061 ms | 0 B |
  | Drawing the full screen, then presenting it | 0.166–0.173 ms | 0.177–0.181 ms | 0 B |

  Two runs of `dotnet build -t:Check`.

  The present path allocates nothing; the check is part of `dotnet build -t:GpuTest`.
- **Write-combining is not needed for V1.** A 2D resource's backing is guest RAM, cacheable on both sides, and the host copies it on each transfer; the CPU never writes device memory. Write-combining matters once the CPU writes through a BAR: V2's host-visible region and G1's VRAM. It moved to V2's gate.
- **In `dotnet build -t:Check`.** virtio-gpu 2D is software in QEMU and needs no host GPU and no display, and `dotnet build -t:GpuTest` adds about 20 s under KVM. So the V1 tests are permanent; the Venus tests (V3 onwards) stay an open decision (§8).
- **Left open** ([Tech-Debt.md](../../common/Tech-Debt.md)):
  - a nucleus panic while the driver holds the scanout is on serial only (S35);
  - presents are synchronous, which is enough for the console; V4's swapchain needs awaitable completions.
  - one `dotnet build -t:Kernel` in seven panicked in the GC after an isolated app's teardown (C34): seen while V1 was tested, not obviously related to the GPU.

**V2 result (done, 2026-11-27).** The driver runs virtio-gpu's 3D side on `virtio-gpu-gl-pci` with blobs, Venus and a host-visible region; `dotnet run --project common/tools/qemu -- --gpu=venus [--hostmem=SIZE]` boots it with memfd guest RAM and a GTK window with GL, or egl-headless for tests. Decision record: OS-Plan D47.

- **Features and capsets.** VIRGL, EDID, RESOURCE_BLOB and CONTEXT_INIT are negotiated when offered; capsets are listed at start (GET_CAPSET_INFO) and read on demand (GET_CAPSET, with a DMA buffer for answers larger than a command slot). QEMU 11.1.3 with virglrenderer 1.3.0 offers virgl (version 1, 308 bytes), virgl2 (version 2, 1408 bytes) and venus (version 0, 160 bytes): wire format 1, vk.xml 1.4.334, VK_EXT_command_serialization 1, VK_MESA_venus_protocol 3, blob id 0, wait syncs and multiple timelines supported, no guest VRAM.
- **Contexts and submission** (`VirtioGpuContext`). CTX_CREATE names the capset (context-init); SUBMIT_3D takes up to 2016 bytes in the command's slot, or a caller's DMA buffer. Every submission is fenced on a ring (the ring-index flag), and each ring is a fence timeline (`VirtioGpuFenceTimeline`): QEMU answers a fenced command only once its fence retired, so the answer is the completion, and the completion thread advances the ring. Callers block (`SubmitAndWait`) or await (`SubmitAsync`: a pooled waiter, its continuation on the thread pool); neither allocates. A failed or unanswered submission (5 s) fails its ring for good, as device loss. Fences are taken under the enqueue's lock, since the device retires every fence up to the signalled one on a ring.
  - Venus retires ring 0's fences as soon as it consumed the submission; rings 1 and up need a VkQueue bound to them (V3). A fence on a ring without one ends the context in the render server: that fence retires, later ones never do (Tech-Debt S36).
- **Blobs** (`VirtioGpuBlob`). Guest blobs are DMA memory in runs of 2 MiB; host blobs are the context's (for Venus, blob id 0 with only the mappable flag is shared memory, the reply stream's kind). Mapping picks room in the host-visible region (first fit, 4 KiB aligned; the guest chooses the offset), RESOURCE_MAP_BLOB, and points into a view of the whole region mapped once per caching mode the map info asks for (Venus's shared memory: cached, so write-back). Unmapping frees the room. A context owns its blobs; disposing it waits for its rings, destroys them, then the context. When the host stops, the device reset releases everything in the host and the driver frees what it holds in the guest (Tech-Debt S37 for per-app ownership).
- **Capability API.** The nucleus sizes every BAR at enumeration (the write-ones probe, decoding off) and maps a BAR's memory uncached, write-combining or write-back (`OsNetCap_PciMapBar`), with 2 MiB pages, refusing any range outside the BAR; `OsNetCap_PciBar` reports a BAR's place, size and kind. The host's `PciFunction.MapMemory` returns a `DeviceMemory` that may exceed 4 GiB. Tech-Debt S28 is closed.
- **Layout.** QEMU puts the region in BAR 4, 64-bit and prefetchable. Its default q35 window holds a 4 GiB region under SeaBIOS (at 0xfff00000000) and OVMF (at 0x380000000000); 512 MiB of guest RAM is enough, so the default machine is unchanged.
- **The Venus round trip** (`VenusProbe`; layouts from venus-protocol's `VK_EXT_command_serialization.xml` and `VK_MESA_venus_protocol.xml` and its generator's rules for output pointers, checked against virglrenderer's `vkr_transport.c` and `vkr_context.c`): a host shared-memory blob is mapped as the reply stream; `vkSetReplyCommandStreamMESA`, `vkSeekReplyCommandStreamMESA` and `vkEnumerateInstanceVersion` with the reply flag go in one submission on ring 0, and the reply (`VK_SUCCESS`, version 1.4.350, the host's version capped by virglrenderer) is read through the mapping. Then the same command is written into the blob through the mapping and run by `vkExecuteCommandStreamsMESA`, so the renderer reads what the guest wrote and the guest reads what the renderer wrote. It is the smallest exchange that needs a reply: `vkEnumerateInstanceVersion` needs no instance, and Mesa's Venus driver sends it first, once its command ring exists (`vn_instance.c`).
- **Shell.** `gpu` shows the 3D features, the region and its BAR, live contexts and blobs; `gpu caps` lists the capsets with the Venus fields; `gpu venus` runs the round trip; `gpu blob` writes 4 MiB through a mapping, unmaps it and reads it back mapped elsewhere; `gpu bench3d` measures.
- **Tests.**
  - `VirtioGpuTests` on stock .NET: the region allocator, the Venus encodings byte for byte, the capset parser, fence timelines (order, failure, cancellation, blocking), and that awaiting a fence allocates nothing.
  - `host.virtio_gpu_*` self-tests when the device has 3D: capsets (every capset read at its size, the Venus fields, the region in a 64-bit prefetchable BAR); two contexts with blocking and awaited fences, none left after disposal; the Venus round trip both ways; a blob written, unmapped, mapped elsewhere and read back, a guest blob attached and detached, the region and every blob free afterwards; 64 submissions from four threads on one ring among commands on the device's own timeline, completed in order; errors reported promptly (a blob in a context of an unknown capset: ERR_UNSPEC; mapping an unknown resource: ERR_INVALID_RESOURCE_ID; mapping past the region: ERR_INVALID_PARAMETER; a command buffer too large for a slot) or by timeout (a fence on a context the render server ended, after 5 s), and Venus working afterwards. V1's error test is skipped there: virgl answers those 2D mistakes differently.
  - `dotnet build -t:VenusTest`: the in-kernel suites with these self-tests, then `system-test --venus` (`common/tests/system`): the shell commands, `gpu bench3d` with 0 B allocated, and a host restart that finds no context or blob left and Venus working again.
- **Baseline** (`gpu bench3d` in `dotnet build -t:VenusTest`: KVM, 4 CPUs, egl-headless, RX 9070 XT behind RADV):

  | Measurement (ring 0 of a Venus context) | Median | p90 | Allocated |
  |---|---|---|---|
  | Submit and fence, blocking (16-byte command, no reply) | 0.083–0.094 ms | 0.113 ms | 0 B |
  | Submit and fence, awaitable polled on one thread | 0.079–0.080 ms | 0.100–0.134 ms | 0 B |
  | Submit and fence, awaited (continuation on the pool) | 0.099 ms | 0.126–0.135 ms | 24–33 KiB over 1000, all threads |
  | Venus command and reply (`vkEnumerateInstanceVersion`, reply read through the mapping) | 0.090–0.100 ms | 0.112–0.131 ms | 0 B |
  | Blob map and unmap (64 KiB) | 0.108–0.130 ms | 0.134–0.149 ms | 0 B |

  Two runs of `dotnet build -t:VenusTest`.

  The awaited line counts every thread's allocations, imprecisely (whole allocation contexts); the polled line takes the same pooled-waiter path on one thread and counts exactly, and the thread hop is checked on stock .NET.
- **In `dotnet build -t:Check`? Recommendation: not yet.** The Venus run needs KVM, a host GPU's render node and a GL display, takes about 3 minutes, and QEMU crashes at exit whenever the device was reset during the run (host Mesa's GL driver destroying virgl's context; Tech-Debt T14), which the tests tolerate only by reading the guest's verdict. Keep it opt-in until the crash is fixed upstream and the V3 samples exist; `dotnet build -t:Check` keeps V1's 2D test, which already covers the driver's shared paths on virtio-vga.
- **Left open:** a lost Venus context is seen only as timeouts, and each unanswered fence holds a command slot until a reset (S36); contexts and blobs are not owned by an app's scope yet (S37); QEMU's exit crash (T14).

**V3 result (done, 2026-11-27).** Unmodified .NET Vulkan code computes on the host's RX 9070 XT through a managed Vulkan front end and its Venus backend (`3-system/graphics/OsNet.Vulkan`). Decision records: OS-Plan D48 (front end, loader, backend interface, ownership), D49 (generated encoder), D50 (Venus backend).

- **How apps reach Vulkan (§3.4).** The samples use Vortice.Vulkan 3.4.0 from NuGet, unmodified, from `/disk/shared`. It loads `libvulkan.so.1` with `NativeLibrary.TryLoad`, takes `vkGetInstanceProcAddr` with `NativeLibrary.GetExport`, and calls everything through `delegate* unmanaged` pointers. The host answers the BCL's `SystemNative_LoadLibrary` and `SystemNative_GetProcAddress` from a registry of IL libraries (`OsNet.Platform.NativeLibraries`); the Vulkan library's exports and proc addresses are static methods with the C signatures (`OsNet.Vulkan.Abi.VulkanAbi`), which is a valid C entry point here because the managed convention is SysV and unmanaged calls need no GC transition (D18's reasoning). Silk.NET loads the same way. `[DllImport("vulkan-1")]` bindings are not served (the binder indexes only `OsNet.Platform`'s exports).
- **Front end (§4.0).** It owns the API: checked handles (kind, generation, slot), lifetimes, the validation the front end needs to protect itself and the host (arguments that index or size things, object ownership by device, command-buffer state, descriptor writes against their layout, members a descriptor type ignores cleared before forwarding), enumeration semantics, and per-app ownership. It reports Vulkan 1.3, no layers and no extensions. Covered: instance, physical devices (properties, features, memory, queue families, formats, with the 1.1–1.3 and driver structures in pNext chains), devices and queues, memory (host-visible mapped, device-local), buffers, descriptor set layouts, pools and sets (buffer descriptors), pipeline layouts, shader modules from SPIR-V, compute pipelines, command pools and buffers, bind, push constants, dispatch, pipeline barriers (memory and buffer), copy, fill and update of buffers, fences, queue submission and waits. Not yet: semaphores, events, queries, images and samplers, pipeline caches, secondary command buffers, allocation callbacks (accepted, unused).
- **Backend interface.** Shaped for the AMD backend: memory types and allocations it maps, command buffers it records into, submission on queues signalling fences, pipelines from SPIR-V; objects come with the front end's handle, which Venus uses as its object id so structures that name objects pass through unchanged, and a native backend finds its objects through `IGpuObjects`. Venus implements it by forwarding (`OsNet.Vulkan.Venus`).
- **Venus backend.** One Venus context per VkInstance, with a 256 KiB reply blob. Calls that need an answer go on ring 0 after a seek of the reply stream and block for one round trip; destructions, updates and recording join the stream. Each queue gets a ring bound with `VkDeviceQueueTimelineInfoMESA`; vkQueueSubmit goes inline in a command fenced on that ring, so a VkFence is that ring fence and waiting asks nothing of the host (virglrenderer retires it behind an empty submission, which signals only once the queue drained). Host-visible memory is a blob of the context named by the memory's id, mapped in the host-visible region; the mapping is cached the way the host asks.
- **Encoder (§8: coverage).** Generated by `3-system/graphics/tools/gen-venus/gen-venus.py` from venus-protocol's own analysis (vendored unmodified with vk.xml 1.4.357 in `3-system/graphics/tools/venus-protocol`), checked in, staleness checked by `dotnet build -t:HostTest` (against the hashes of the generator's inputs and outputs that `dotnet build -t:VenusProtocol` records; Build-Plan M5). Coverage is the manifest `3-system/graphics/tools/gen-venus/venus-subset.txt` (61 commands, 8 pNext structures, everything they reach: about 4,900 lines of encoder and 3,700 of types). Byte-for-byte equality with venus-protocol's C encoder (the one Mesa's driver uses) is tested on 23 streams from `3-system/graphics/tools/venus-vectors`. Reply decoding is checked only live, against the renderer (Tech-Debt T16).
- **Ownership (Tech-Debt S37, closed).** An instance belongs to the app that made it; its children to the instance. When the app's scope ends, the app manager releases its instances (`IAppResources`, after its descriptors): handles stop working, threads waiting on its fences wake with VK_ERROR_DEVICE_LOST, and the context goes with every host object and blob in it, work in flight included.
- **Device loss (Tech-Debt S36, narrowed).** A failed or unanswered submission, or a reply the renderer never wrote (it drops a context's stream after a malformed command), loses the context: its rings fail, waiters wake, and every later call returns VK_ERROR_DEVICE_LOST. Only rings bound to queues are used.
- **Samples** (`4-apps/graphics/compute/VulkanCompute`, `vkcompute [all|info|add|reduce|mandelbrot|bench N|loop]`), each checked against the CPU:
  - vector add of 1,048,576 floats: every result bit-identical;
  - a two-pass reduction of 1,048,576 uints with a pipeline barrier between the dispatches: the same sum;
  - a Mandelbrot image (640×480, 256 iterations) in Q4.28 fixed point with exact 64-bit products, so the CPU reproduces every pixel: all 307,200 match.
  Shaders are GLSL in the repo, compiled by glslc at build time into uint arrays in the app's IL (`common/build/shaders.targets`).
- **On screen.** `run mandelbrot [SECONDS] [--check]` (`4-apps/graphics/compute/Mandelbrot`) zooms into the seahorse valley, each 1280×800 frame computed by the GPU and copied into the screen the host lends an app (`IScreen`, `OsNet.Host.ScreenService`: a 2D resource set on the scanout in the console's place, shown again when the lease ends or the app stops). Frame times go to the console every 2 s; `--check` compares the last frame with the CPU's, since QEMU's screendump cannot read a GL scanout. `Apps.Start=mandelbrot+0` on the kernel command line (new: apps to start at boot) runs it until `stop mandelbrot`.
- **3D text.** `run text3d [SECONDS] [--check]` (`4-apps/graphics/compute/Text3D`) shows "OS.Net" swaying over a reflective floor at 1280×800 and 60 fps, with compute only (no images or graphics pipelines yet): the shader ray marches a signed distance field of the word, glyphs from 2D arcs, segments and a disc extruded with rounded edges, with soft shadows, ambient occlusion, a mirrored floor and 2×2 supersampling. `--check` finds the first frame's "O" (its ring is text, its hole is not; the top byte of each pixel, which the B8G8R8X8 scanout ignores, says what the ray hit). The app is safe code over `Gpu.cs`'s helpers and allocates nothing per frame.
- **Tests.**
  - `VenusEncoderTests` and `VulkanFrontEndTests` on stock .NET: the streams against the C encoder; handles, enumeration, the loader's levels and library names, device validation, mapping rules, descriptor writes cleared and refused, the recording state machine and one-time submission, fences, and an app's instances released with their sessions aborted, over a fake backend.
  - Host self-tests in `dotnet build -t:VenusTest`: `host.vulkan_compute_samples`; `host.vulkan_app_stop_releases` (`vkcompute loop` keeps long dispatches in flight and ignores the stop: its context, blob and every front-end object are released, the host-visible region is whole again, the app gets VK_ERROR_DEVICE_LOST and unloads); `host.vulkan_malformed_stream_is_device_loss` and `host.vulkan_ended_context_is_device_loss` (both report VK_ERROR_DEVICE_LOST to vkCreateFence, vkQueueSubmit and vkWaitForFences within the driver's 5 s timeout, then the instance is destroyed cleanly).
  - `system-test --venus` (`common/tests/system`): `run vkcompute all`, `run vkcompute bench 1000` (0 B allocated), `run mandelbrot 3 --check`, `run text3d 3 --check` (0 B allocated after the first 2 s of warm-up), and `gpu` showing no context, blob or Vulkan object left.
- **Baselines** (`vkcompute bench 1000` in `dotnet build -t:VenusTest`: KVM, 4 CPUs, egl-headless, RX 9070 XT behind RADV; allocations counted on the app's thread, which runs the front end):

  | Measurement | Median | p90 | Allocated |
  |---|---|---|---|
  | vkQueueSubmit + vkWaitForFences + vkResetFences, empty command buffer | 0.106–0.109 ms | 0.122–0.123 ms | 0 B over 1000 |
  | Record (bind, descriptor sets, push constants, dispatch, barrier) + submit + wait | 0.112–0.113 ms | 0.122–0.133 ms | 0 B over 1000 |
  | Mandelbrot frame 1280×800: compute (submit to fence), copy, present | 1.7–1.9 ms, 0.25 ms, 2.7–2.8 ms | | 60 fps cap |
  | 3D text frame 1280×800, 2×2 samples: compute (submit to fence), copy, present | 2.0 ms, 0.3 ms, 2.5 ms | | 60 fps cap, 0 B |

  A submission costs about one virtio-gpu round trip (V2: 0.08–0.09 ms) plus the front end and the host's queue. Copying the frame out of host-visible memory takes 0.25 ms from a cached memory type and 24 ms from an uncached one: the sample asks for HOST_CACHED.
- **Left open** ([Tech-Debt.md](../../common/Tech-Debt.md)): the subset above (S38); synchronous creation, one round trip each, and one blob per host-visible allocation (S39); `[DllImport("vulkan-1")]` bindings (S40); a never-answered fence still holds its command slot until a device reset, and loss is detected by the 5 s timeout when the renderer stops answering (S36); reply decoding has no reference vectors (T16); QEMU's exit crash (T14). A heap-exhaustion panic hit `dotnet build -t:Check` twice in four runs during V3, once before the image grew (T15).
- **In `dotnet build -t:Check`?** Still opt-in, for V2's reasons (KVM, a host GPU, T14); the stock tests of the encoder and the front end are in `dotnet build -t:HostTest`.

**V4 result (done, 2026-11-28).** Unmodified .NET Vulkan code draws with graphics pipelines and presents through a swapchain whose images QEMU's display shows in place: `run triangle` turns an RGB triangle at 60 fps in QEMU's window under `dotnet run --project common/tools/qemu -- --gpu=venus`. Decision records: OS-Plan D51 (graphics), D52 (window system, presentation port, blob scanout).

- **Graphics (D51).** Images (any format the host offers; linear or optimal), image views, layout transitions with `vkCmdPipelineBarrier` and synchronization2's `vkCmdPipelineBarrier2`, colour clears, copies between images and buffers, graphics pipelines (vertex input, the fixed-function state, dynamic viewport and scissor, specialisation), vertex and index buffers, draws, and binary semaphores. **Dynamic rendering, not render passes:** it is Vulkan 1.3 core, Vortice.Vulkan's own samples use it (with synchronization2), and a native backend begins and ends rendering directly, so the backend interface has no render pass or framebuffer. The front end checks handles, keeps copies and subresource ranges inside their images and buffers, refuses draws outside rendering or without a graphics pipeline, clears what a pipeline ignores before Venus follows the pointers, and tracks each binary semaphore so no wait reaches the host without a signal before it (a refused submission changes none). Submissions reach the backend as batches with their waits and signals (`GpuSubmission`), still without allocating. The encoder manifest grew by 24 commands; the generator learned default-tag unions (`VkClearValue`) and writes codecs only for structures a command can carry; reference streams from venus-protocol's C encoder cover every new command (44 streams).
- **Window system (D52).** In the front end, as Mesa's Venus driver keeps it in a guest: `VK_KHR_surface` + `VK_KHR_display` (one display, "os.net screen", the screen the host lends; one mode, the size it asks for, 60 Hz; one plane) and `VK_KHR_swapchain`, FIFO, B8G8R8A8 (UNORM, SRGB), 3 images by default. The instance and device extensions are the front end's and are not forwarded.
- **Blob scanout, checked against the sources and the device.** QEMU 11.1.3's virgl device takes the fd virglrenderer reports for a context blob as the resource's dma-buf (`virgl_cmd_resource_create_blob`), and `SET_SCANOUT_BLOB` imports it with an implicit modifier from offset 0 (`virtio_gpu_create_dmabuf`; the guest's offset is ignored). virglrenderer 1.3.0 always exports host-visible Venus memory, as a dma-buf when the host driver can (`vkr_dispatch_vkAllocateMemory`, `vkr_device_memory_export_blob`); RADV can. So each swapchain image is a linear image bound at offset 0 of its own host-visible memory (device-local too where offered), its row pitch from `vkGetImageSubresourceLayout`, and the port shows the memory's blob with `SET_SCANOUT_BLOB` and a flush, sent without waiting and completed through a display timeline. `dotnet build -t:VenusTest` reads the screen back through QEMU's VNC server (egl-headless reads every flushed scanout back into the console's surface): the triangle's centre has exactly its corners' mix (109, 73, 73) and the corners its background, and after the app the console is back. The GTK window (`dotnet run --project common/tools/qemu -- --gpu=venus`) imports the same dma-buf with no error.
- **Presenting and acquiring.** A present submits an empty batch on the queue that consumes the present's semaphores in the host and signals the image's fence; a presenter loop per swapchain awaits that fence, then the display's next refresh (a pacing thread's sleep: virtio-gpu reports no vertical blank), then the device's acknowledgement of the scanout, all through pooled awaitables (`VirtioGpuFenceTimeline.WaitAsync`, a reusable signal), and the shown image frees the one before it. Acquiring hands out only images neither queued nor shown: the image is free at once, so the semaphore is marked signalled without touching the host (the wait on it is dropped from the batch that waits) and the fence is signalled at once; it blocks when every image is busy, which paces the app. Presenting and acquiring allocate nothing on the app's thread (0 B over 600 frames).
- **Lease, stop and modes.** The surface takes the screen's lease at its first swapchain and keeps it until destroyed; another app's lease is `VK_ERROR_NATIVE_WINDOW_IN_USE_KHR`. A resized window makes acquire and present `VK_SUBOPTIMAL_KHR`; a swapchain replaced through `oldSwapchain` is `VK_ERROR_OUT_OF_DATE_KHR`; an ended lease is `VK_ERROR_SURFACE_LOST_KHR`. Destroying a swapchain whose image is shown puts the lease's own surface back first. When an app stops with a live swapchain, its presenters stop and the console gets the screen back before the session's context takes the images' blobs with it.
- **The port's other path.** Without scan-out (or with `gpu present copy`) the images sit in host-cached memory and the presenter copies each frame into the lease's 2D resource and presents it, V3's way, off the app's thread.
- **Demo.** `4-apps/graphics/raster/Triangle` (`triangle [SECONDS] [--check] [--offscreen] [--hold]`): GLSL vertex and fragment shaders compiled by glslc at build time, Vortice.Vulkan unmodified, the Vulkan glue in `Graphics.cs` and the app safe code. Frame times and pacing go to the console every 2 s; `--check` reads the first frame back (from the swapchain image, or off screen) and checks it without comparing exactly; `--hold` ignores the stop request. Under `dotnet run --project common/tools/qemu -- --gpu=venus`: `run triangle` (30 s), or `start triangle 0` and `stop triangle`.
- **Tests.**
  - `VulkanFrontEndTests` on stock .NET: images and copies kept inside them, present layouts rewritten, pipelines with ignored state cleared, draws refused outside rendering, semaphore waits needing a signal and acquired ones dropped, the display, a swapchain showing its images in place at the port's pace, mode changes and retired swapchains, a screen in use, and an app stopped with a live swapchain, over a fake backend and port. `VenusEncoderTests`: 21 new streams.
  - Host self-test `host.vulkan_swapchain_app_stop` in `dotnet build -t:VenusTest`: `triangle 0 --hold` is stopped under its live swapchain; the screen goes back to the console and every context, blob and object is released; the app unloads.
  - `system-test --venus` (`common/tests/system`): `run triangle 3 --check` (its first frame, 0 B allocated per frame, the screen read through VNC), the console back, off screen, the copy path, and a window resized to 1152×720 while the triangle runs (a swapchain of the new size), then back.
- **Baselines** (`dotnet build -t:VenusTest`: KVM, 4 CPUs, egl-headless, RX 9070 XT behind RADV, 1280×800, host GPU otherwise idle; V3's empty submission measured 0.117 ms in the same run):

  | Measurement | Blob scanout | Copy (the V3 way) |
  |---|---|---|
  | App thread per frame: record, submit, present call | 0.014–0.061, 0.015, 0.042 ms | 0.014, 0.016, 0.044 ms |
  | Waiting in vkAcquireNextImageKHR (the FIFO's pace) | 16.3 ms | 16.3 ms |
  | Interval between frames shown: mean, sd (min–max) | 16.66 ms, 0.49 ms (15.75–17.38) | 16.64 ms, 0.60 ms (11.99–18.08) |
  | Present to shown (two frames queued, FIFO) | 33.0 ms | 33.0 ms |
  | Guest CPU to show a frame | none (two commands) | 0.24 ms copying rows, then a 4 MiB transfer and flush |
  | Show, until the device answers | 1.9 ms (egl-headless reads every frame back for VNC); 0.8 ms in the GTK window | 2.9 ms |
  | Allocated per frame on the app thread | 0 B | 0 B |

  V3's demos spend 0.22–0.30 ms copying and 2.5 ms presenting on the app's thread per frame (same run); a swapchain's app thread spends about 0.1 ms in all, and with blob scanout the guest copies nothing and QEMU transfers nothing. In the GTK window (a 640×480 window): interval 16.68 ms (sd 2.1), show 0.8 ms. Mandelbrot and the 3D text stay on `IScreen`: moving them would only repeat this comparison. While another workload kept the host GPU 57–73% busy, every Vulkan number moved with it (an empty submission 11–17 ms, 7 ms natively on the host) but the swapchain still held 60 fps (interval sd up to 2.4 ms).
- **Corrections to the plan.** The swapchain needs no CPU copy on the virtual track, so §3.3's interim copy is now G8's alone. Reading a 1280×800 frame back into host-cached memory costs the GPU about 12 ms (also natively), so only checked frames are read back.
- **Left open** ([Tech-Debt.md](../../common/Tech-Debt.md)): what the front end still lacks (S38, narrowed); presentation's limits: FIFO at a timer's 60 Hz, two frames of latency, QEMU's GTK display stalling the whole control queue while its window does not draw (S41); QEMU's exit crash (T14).
- **In `dotnet build -t:Check`?** Still opt-in, for V2's reasons.

**V5 result (done, 2026-11-28). The virtual track is closed.** An opt-in harness runs every sample under KVM through Venus, compares each scene with a reference image rendered by the host's own driver, and judges the GPU baselines (§4.5a) against a file in the repository. Decision records: OS-Plan D53 (harness, references, comparison), D54 (baselines).

- **Samples.** Five, all unmodified Vortice.Vulkan, sharing their Vulkan glue as source (`4-apps/common/Vulkan`: device and buffers, compute kernels, graphics pipelines, a swapchain presenter over VK_KHR_display, an off-screen target, and one run loop with frame times, pacing and the options):
  - `vkcompute`: vector add, reduction and a Mandelbrot image against the CPU, and the benchmarks;
  - `triangle` (graphics), and the new `cubes`: four turning cubes in one indexed, instanced draw against a depth attachment, under a translucent band blended by a second pipeline. These are Vulkan 1.3 paths the front end had but no sample used; the subset did not grow (S38 unchanged);
  - `mandelbrot` and `text3d` (compute), now on the swapchain like the triangle.

  Each scene records into any B8G8R8A8 image (a compute scene dispatches into a storage buffer and copies it into the image), so every sample runs on the screen or off it with the same code: `APP [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]`. `--frame` shows one frame's scene still, `--dump` writes the first frame read back as a PPM.
- **Mandelbrot and the 3D text on the swapchain.** Their checks stay (the Mandelbrot's first frame, rather than its last, equal to the CPU's pixel for pixel; the 3D text's "O"). Per frame on the app's thread they went from a 0.22–0.30 ms copy plus a 2.5–2.8 ms present to about 0.1 ms in all (record 0.03–0.05, submit 0.016, present 0.04 ms), and the guest copies nothing: the scanout shows the image in place. They hold 60 fps, 0 B per frame.
- **References** (`4-apps/graphics/tests/reference`, 205 KiB for four scenes): `dotnet build -t:GpuReference` runs the same app assemblies on stock .NET with the host's Vulkan loader, so RADV renders each scene natively from the same SPIR-V, off screen, at its still frame and the harness's 640×400, and writes PNGs with a manifest (the command, the renderer and driver, a digest of the pixels). Nothing else writes them; regenerating is a reviewed change.
- **Captures.** Each scene is captured three ways in the guest: read back off screen, read back from its swapchain image (both written by the app to the data disk and copied out of the disk image with mtools, which works while QEMU holds it: the FAT driver writes through), and the scanout as QEMU's display shows it (VNC over egl-headless). The harness sets the screen to 640×400 itself before an on-screen scene, so `ONLY="run cubes"` works alone.
- **Comparison.** A pixel differs when a channel is more than a threshold (2) away; a differing pixel is excused when within one pixel the reference has a match for it and the image has a match for the reference's, which allows an edge moved by rasterisation rules or precision but not a one-pixel feature that vanished; at most 0.05% of the pixels may differ unexcused. The fixed-point Mandelbrot must match exactly. On a mismatch the image, the reference and a difference map (excused pixels yellow, others red) go to `build/gpu-harness`. On this host all twelve captures are identical to the references, bit for bit: Venus on RADV renders as RADV does natively, and the blob scanout shows what was rendered. `dotnet build -t:Unit` checks the comparison and the PNG codec on synthetic images (an edge moved by one pixel passes, by three fails, a missing one-pixel line fails), as xunit tests in `4-apps/graphics/tests/unit` since Build-Plan M13.
- **Target.** `dotnet build -t:VenusTest` stays the gpu tier's name (OS-Plan §7, VS Code's picker). It skips with exit status 0 and says why when there is no writable `/dev/kvm`, no render node, no Venus property on QEMU's virtio-gpu-gl-pci or no egl-headless, before building anything; the guest's capsets are checked after boot, and a device without Venus skips the rest. Then the system test runs (shell steps, samples, scenes, baselines) and the in-kernel suites with the host's self-tests; `ONLY=` keeps to matching shell steps.
- **Baselines** (`4-apps/graphics/tests/harness/gpu-baseline.json`, judged by every run, recorded by `dotnet build -t:GpuBaseline`; KVM, 4 CPUs, egl-headless, RX 9070 XT behind RADV (Mesa 26.2.6), QEMU 11.1.3, virglrenderer 1.3.0, host GPU 4–5% busy):

  | Metric | Baseline | Regresses beyond | Native RADV (same samples on the host) |
  |---|---|---|---|
  | virtio-gpu ring 0: submit and fence | 0.079 ms | 1.5× + 0.03 ms | |
  | Venus command and reply | 0.080 ms | 1.5× + 0.03 ms | |
  | vkQueueSubmit call (submission overhead) | 0.011 ms | 1.5× + 0.02 ms | 0.003 ms |
  | Empty submission and its fence (fence round trip) | 0.110 ms | 1.5× + 0.03 ms | 0.025 ms |
  | Record, submit and wait for one dispatch | 0.126 ms | 1.5× + 0.03 ms | 0.026 ms |
  | Copy 64 MiB within VRAM | 146 GiB/s | ÷ 1.5 | 178 GiB/s |
  | Copy 16 MiB from VRAM to host memory | 17.2 GiB/s | ÷ 1.5 | 18.8 GiB/s |
  | App thread per frame (record, submit, present) | 0.102 ms | 1.5× + 0.05 ms | |
  | FIFO interval, mean | 16.66 ms | + 0.6 ms | |
  | FIFO interval, sd | 0.46 ms | 2× + 0.5 ms | |
  | Present to shown (two frames queued) | 32.99 ms | + 3 ms | |
  | Showing a frame (until the device answers) | 1.88 ms | 2× + 0.5 ms | |
  | Copy path: rows into the screen's resource | 0.24 ms | 2× + 0.2 ms | |

  Allocations are asserted by the steps on every run: 0 B per frame for every scene on the swapchain and per benchmark iteration. A timing is judged only when what it depends on was quiet in the second before its step, the guest idle at the prompt (the host's CPUs at most 50% busy; for anything touching the GPU, the GPU at most 10%; the two virtio-gpu round trips touch only virglrenderer's CPU side), and only against a baseline of the same GPU, driver, QEMU and virglrenderer; otherwise it is reported as not judged and the run passes. Each benchmark stops after 10 s. A second quiet run judged all thirteen within bounds, each within 8% of the first (fence round trip 0.110 ms, a dispatch 0.116, copy 149.9 GiB/s, interval 16.67 ms with sd 0.47, present to shown 32.99 ms).
- **Under host load.** With a native compute loop (`vkcompute loop` on the host's RADV) keeping the RX 9070 94–100% busy: an empty submission and its fence took 113 ms, copies 114 ms each (0.5 and 0.1 GiB/s), the triangle ran at 11 fps with 147 ms from present to shown (the copy path 18 fps); the virtio-gpu round trips did not move (0.079, 0.080 ms). Allocations stayed 0 B. The time budget kept the benchmark to 53 s. The first loaded runs found two things now fixed: a benchmark's lazily initialised static allocated inside its first measurement, and FIFO pacing, which V4 saw hold at 57–73%, does not hold at saturation, so it is judged on a quiet host only like every timing. Once, the triangle then blocked for good in vkAcquireNextImageKHR with no thread-pool worker left to run its presenter's continuation (Tech-Debt T13); the next loaded run passed.
- **Runs.** Two full `dotnet build -t:VenusTest` runs on a quiet host (3.5 min each once built) and `dotnet build -t:Check` (4 min) passed; three loaded runs found the problems above.
- **Closing the virtual track (§2).** A managed virtio-gpu driver shows the console and test images with mode changes and damage flushes (V1); the managed front end runs compute samples and a presented, animated triangle through Venus under KVM (V3, V4); the samples run unmodified through Vortice.Vulkan (V3); an opt-in target runs them and checks their output against stored reference images (V5). What carries into the hardware track: virtio-gpu 2D as the interim display, the front end and its backend interface (§4.0), the presentation port with its copy path for G8, the samples, the harness and its tolerance for G7/G8's comparisons, and Venus as the reference renderer.
- **What G0 needs from the user** (§5.2 gates; nothing here can be done from the sandbox):
  - the open decisions G0 rests on (§8): the first target (the RX 9070, recommended), firmware as the one non-IL input, and where G0–G10 sit in OS-Plan;
  - the monitors moved to the motherboard's outputs, so the iGPU drives the desktop and the RX 9070 (03:00.0, IOMMU group 14, alone in it; its HDMI audio 03:00.1 is group 15 and need not be passed) can be unbound from amdgpu and bound to vfio-pci on the host, with a way to give it back (§6, reset);
  - sandbox grants by dev-toolbox's rules (a reason in the quadlet, a check in `tests/verify-sandbox.sh`): `/dev/vfio/vfio` and the group's node (`/dev/vfio/14` today), and a locked-memory limit as large as the guest's RAM (it is 8 MiB now);
  - acceptance that resets may need host reboots during G0–G3 (§6);
  - nothing for firmware: `amd-gpu-firmware` 20261019 is in the sandbox.
- **Left open** ([Tech-Debt.md](../../common/Tech-Debt.md)): latencies go unjudged on a host that is never quiet (T17); a test host restarted by `ee.host_shell_scripted` logs failures of self-tests stopped under it, not counted (T18, since V4); QEMU's exit crash (T14), still in every full run; the scanout is checked through egl-headless only, not GTK (S41).
- **In `dotnet build -t:Check`?** Not recommended (§8).

### 5.2 Hardware track (second)

**Retargeted (the user, 2026-12-02):** the first hardware target is the Ryzen 7 255 mini PC's Radeon 780M (GFX11) on bare metal, in [GPU-Device-Plan.md](GPU-Device-Plan.md) (stages R0–R13). The table below stays as the RX 9070's outline, now the second target; none of it was started.

| | Milestone | Shows | Gate |
|---|---|---|---|
| G0 | Environment | the GPU passed through; firmware in the image; serial bring-up log | V5; firmware package; host VFIO setup; the sandbox's VFIO and locked-memory grants |
| G1 | Probe | BARs mapped; discovery table parsed; IP versions match §1; spike: does the firmware framebuffer survive register reads? | S28, write-combining |
| G2 | Interrupts and memory | interrupt handler ring + MSI-X; GMC, GART and VMID 0 page tables; VRAM allocator; CPU access through the BAR | G1 |
| G3 | Firmware and power | PSP bootloader → secure OS (sOS), PSP ring, trusted memory region (TMR); SMU handshake and firmware feature enable; RLC, CP and SDMA microcode through the PSP | G2 |
| G4 | First work | compute queue in a hardware slot, doorbell, `WRITE_DATA` and fence round trip; hand-assembled compute shader dispatch; SDMA copy | G3 |
| G5 | Compiler v1 | SPIR-V compute subset → RDNA 4; results match G4's hand kernels and a CPU reference | G4 |
| G6 | Vulkan compute | instance, device, queues, memory, buffers, descriptor sets, compute pipelines, command buffers, fences, barriers; compute samples through unmodified bindings | G5 |
| G7 | Images and graphics | addrlib port; images, views, samplers; vertex and fragment shaders (NGG); colour and depth targets; offscreen triangle matching a reference image | G6 |
| G8 | Interim presentation | swapchain over the presentation port: copy into a virtio-gpu 2D resource (V1) and flush; the same sample apps as V4 on the AMD backend; images compared with the Venus backend's output | G7 |
| G9 | Display engine | DCN 4.1 with DMUB firmware: mode set, link training, scanout, vertical-blank interrupts, page flips; direct swapchain presentation | G7 |
| G10 | Many apps, robustness | per-app VMIDs; MES user queues; fault and hang attribution and recovery; GPU memory accounting per app; the iGPU as a second target if wanted | G6 |

G8 and G9 can run in parallel with G10. G6 and G7 reuse V3–V4's front end unchanged; only a backend is added.

## 6. Risks and failure modes

- **Firmware handshakes are undocumented.** The PSP and SMU protocols are known only from driver source. The mitigation is to follow amdgpu and AM step by step, log every mailbox exchange, and stop at the first unexpected response rather than guess.
- **Passthrough reset.** A failed reset can freeze the host or leave the card stuck until a host reboot. Mitigations:
  - try amdgpu's own reset path (mode 1 through the PSP/SMU) from inside the guest before the VM exits;
  - keep the GPU initialised across guest reboots (§4.5);
  - script binding the card back to amdgpu on the host;
  - budget for host reboots during G0–G3.
- **The host desktop moves to the iGPU (option A).** Lower desktop performance for as long as the 9070 is passed through.
- **Thermal and power.** If the SMU firmware is not running, fan control may be wrong. Mitigation: G3 brings the SMU up before any sustained load, the driver reads temperatures and stops work above a threshold, and it never writes voltage, clock or fan overrides.
- **DMA corruption.** A wrong page-table entry or GART mapping makes the GPU overwrite guest memory, including the nucleus. Mitigations:
  - map only memory owned by GPU allocations;
  - poison freed GPU memory in debug builds;
  - run the bring-up tests in a fresh guest each time.
- **Scale.** amdgpu, RADV, ACO and addrlib are millions of lines, mostly generated register headers and the display engine. The plan stays tractable only by supporting one GPU generation first, generating everything that is table data, and cutting features (§2 non-goals).
- **GFX12 specifics.** NGG is the only geometry path, there are new cache and memory-model rules, and new swizzle modes; RDNA 4 is newer than most public material. Mitigations: the RDNA 4 ISA guide, the current amdgpu and Mesa sources, and checking against RADV's output on the host.
- **Conformance.** The Vulkan CTS is native C++, so it can't run in os.net. Correctness rests on our own tests (§7) and selected CTS cases ported to C#.
- **TCG** cannot run any of this. KVM is a hard prerequisite.
- **The virtual track's own risks:**
  - **QEMU and virglrenderer versions and build options:** Venus support and the GL-capable devices must exist in the Fedora packages. Checked in V0: they do (§1, §5.1).
  - **The KVM blob-mapping issue** reported for host-memory blobs (§1).
  - **GTK with `gl=on` under Wayland inside the sandbox:** it needs `/dev/dri`, which is granted. It works since V2 (`dotnet run --project common/tools/qemu -- --gpu=venus`).
  - **QEMU crashes at exit once its virtio-gpu-gl device was reset** (host Mesa's GL driver tearing down virgl's context; Tech-Debt T14). Every host restart resets the device, so the Venus test runs judge by the guest's verdict.
- **Venus is optional for the goal.** If the encoder turns out larger than expected, the virtual track can stop after V2. V1 is still needed as the interim display, and the front end would then first run on hardware at G6.
- **Sandbox grants for the hardware track:**
  - VFIO device nodes for the 9070's IOMMU group (`/dev/vfio/vfio`, `/dev/vfio/14` as read on 2026-11-28; group numbers can change with the firmware or kernel, so G0 reads them again);
  - a locked-memory limit as large as guest RAM, since VFIO pins it.

  Each grant follows dev-toolbox's rules: a reason comment in the quadlet, and a check in `tests/verify-sandbox.sh`.

## 7. Test intentions

**On stock .NET (part of `dotnet build -t:Check`):**

- **IP discovery parser:** checked against discovery tables captured from both GPUs on this host.
- **Generated registers and packets:** spot-checked against the kernel headers and Mesa's JSON.
- **PM4 encoding:** packet streams for known commands match recorded streams that RADV produces for the same Vulkan calls, captured on the host.
- **Shader compiler:** SPIR-V inputs produce disassembly checked against expectations. A managed interpreter of RDNA compute waves runs compute kernels without hardware, which tinygrad's mock GPU shows is practical.
- **addrlib port:** surface layouts match tables produced by the native addrlib on the host at development time.

**Virtual track:**

- virtio-gpu 2D (in `dotnet build -t:Check` since V1; it needs neither KVM nor a host GPU):
  - mode changes, damage flushes and the cursor;
  - out-of-memory and invalid-resource errors are reported, not hung.
- Venus (opt-in; needs KVM and a host GPU):
  - every sample app's output matches its reference image (since V5: off screen, from the swapchain and from the scanout, against references the host's driver renders; OS-Plan D53);
  - stopping an app with work in flight releases its Venus objects and blob resources (P6 semantics);
  - a lost context is reported to the app as device loss, not as a host panic.

**On hardware (opt-in, e.g. a `gpu-check` target that needs the passed-through GPU):**

- the same sample apps as the virtual track, on the AMD backend, with images compared against the Venus backend's output;
- each bring-up stage logs and verifies its handshake;
- a fence round trip, compute kernels against CPU results, and SDMA copies;
- rendered images match reference images rendered by RADV on the host from the same SPIR-V and scene, within a tolerance;
- an invalid command buffer is detected as a hang and recovered without rebooting the guest;
- an app crash with GPU work in flight frees its GPU memory and queues (P6 semantics);
- temperatures stay in range under a sustained compute load.

## 8. Open decisions

- ~~**First target:** RX 9070 with the monitors moved to the iGPU (recommended), or the iGPU, or bare metal.~~ Decided (the user, 2026-12-02): the mini PC's Radeon 780M on bare metal ([GPU-Device-Plan.md](GPU-Device-Plan.md)); the RX 9070 second.
- ~~**Firmware:** confirm that GPU firmware is acceptable as the one non-IL input, loaded from `linux-firmware` at build time and never committed.~~ Decided (the user, 2026-12-02): yes, on those terms (§4.1; [GPU-Device-Plan.md](GPU-Device-Plan.md) §4.2).
- **App surface:** the C ABI only, or the C ABI plus a managed contract, and when. Since V3 the C ABI is served through NativeLibrary (D48); a managed contract is still open.
- **Queues:** when to move from fixed hardware queue slots to MES user queues.
- **Copy path for interim presentation:** copying from the 9070 into the virtio-gpu resource either by CPU through the BAR, or by SDMA into guest memory that backs the virtio-gpu resource. Decide by measuring. V4 gives the port both paths (show in place, copy rows), so either fits behind it; on the virtual track the copy is not needed.
- **Compiler intermediate code:** our own design or a closer port of ACO's; and whether IL→SPIR-V joins the plan.
- **OS-Plan placement:** the decision records, and whether G0–G10 become phases (P10 onwards, alongside Runtime-Perf-Plan.md) or a parallel track.
- **Venus encoder coverage:** decided in V3 (OS-Plan D49): a generator for the whole protocol, emitting a manifest's subset that grows with the front end.
- **Virtual track in `dotnet build -t:Check`:** V1's virtio-gpu 2D tests are permanent (`dotnet build -t:GpuTest`: no host GPU needed). Open for the Venus tests, which need KVM and a host GPU: permanent, or opt-in like the hardware track. Since V2 they exist as `dotnet build -t:VenusTest`, opt-in; V2 recommends keeping them out of `dotnet build -t:Check` until QEMU's exit crash after a device reset (Tech-Debt T14) is fixed and V3's samples exist (§5.1, V2 result). V4 keeps them opt-in: they now include the presented triangle, read back through QEMU's VNC server. **V5 recommends keeping them out of `dotnet build -t:Check`, as the gpu tier that host, driver, front-end and sample changes and every milestone close run (OS-Plan §7).** For: they now skip cleanly where they cannot run, their images are deterministic (twelve captures bit-identical to the references in every run), and a busy host no longer fails them. Against, and deciding: a full run takes about 3.5 min once built (the system test, then the in-kernel suites) on top of `dotnet build -t:Check`'s 4 min under KVM, nearly doubling the gate, and longer when the host's GPU is busy; it shares the user's display GPU with the desktop and other workloads, so `dotnet build -t:Check` would stop being a host-independent gate; and it still passes only by tolerating QEMU's crash at exit (T14). Revisit when T14 is fixed upstream, or when G0's passthrough makes the RX 9070 a test device rather than the desktop's.

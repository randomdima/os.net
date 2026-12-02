# GPU device plan: the Radeon 780M on the mini PC

[GPU-Plan.md](GPU-Plan.md)'s hardware track, retargeted to the integrated GPU of the device in [Hardware-Plan.md](../../common/Hardware-Plan.md), the Ryzen 7 255 mini PC. The goal is unmodified Vulkan apps, then Blazor Native's `uidemo` and the desktop, on the device's own display. Like GPU-Plan, it is all IL on the CPU side: no Mesa, no LLVM, no native libraries. The GPU's firmware, which runs on the GPU's own microcontrollers, is the one exception (§4.2).

**The user's decisions (2026-12-02).**

- **The first hardware target is this device's 780M on bare metal.** This settles GPU-Plan §8's "first target" and Hardware-Plan §8's matching decision. The RX 9070 through passthrough becomes a second target, later (§3.1).
- **Graphics (Hardware-Plan H9) is the next goal on the device.** It comes before storage (H7) and the platform services (H8), once the work under way is done: Remote-Diagnostics-Plan A6, the 512 MiB code-heap panic, and Tech-Debt S97.
- **The plan is iterated on the live device.** It starts with spikes, and each stage runs in a new context, as before.

This plan's stages are R0–R13. GPU-Plan's G0–G10 stay as the RX 9070's outline; none of them was started.

## 1. Starting point

### 1.1 The device's GPU

Facts come from Hardware-Plan §1 (Windows inventory, 2026-12-01) and the device's own `devices` listing (2026-12-02).

| | |
|---|---|
| Device | Radeon 780M, `1002:1900` rev `BA`, at PCI 64:00.0. Same function block: HD Audio `1002:1640` (64:00.1) and the platform security processor's crypto function `1022:15c7` (64:00.2) |
| Interrupts | INTx, MSI (4 vectors, 64-bit), MSI-X (4 vectors; table at BAR 5 + `0x42000`, PBA at `0x43000`); MSI and MSI-X off as the firmware leaves them (R1) |
| BARs (R1) | BAR 0: 256 MiB, 64-bit prefetchable, the carve-out's first half (the GOP framebuffer at its offset 0); BAR 2: 2 MiB, 64-bit prefetchable (doorbells); BAR 4: I/O; BAR 5: 512 KiB, the registers. No resizable-BAR capability, so BAR 0 stays 256 MiB |
| Memory | 512 MiB carved out of the 24 GiB of LPDDR5X (`RCC_CONFIG_MEMSIZE` 512); Windows reports it as the adapter's RAM. No dedicated VRAM. The GPU sees it at `0x8000000000`–`0x801fffffff` (MMHUB's `FB_LOCATION`), the CPU at physical `0x640000000` (`FB_OFFSET`), the top 512 MiB of DRAM, inside a reserved entry of the UEFI memory map; its top 64 KiB, where the discovery table lives, read as all-ones through the CPU and are read through `MM_INDEX`/`MM_DATA` (R1) |
| Display | The firmware (GOP) drives one monitor at 2560×1440, 60 Hz: DCN's pipe 0 scans out carve-out offset 0 (GPU `0x8000000000`, BAR 0 + 0), linear ARGB8888 with a 2560-pixel pitch, on timing generator 0 (2720×1481 total, 59.99 Hz); pipes 1–3 blank. The console draws on that framebuffer through BAR 0, and the scanout survives a reload (R1). The firmware also started the display microcontroller (DMCUB), with windows in the carve-out's top 2 MiB. Writing pipe 0's surface address flips to another buffer in the carve-out at the vertical update, which latches at line 25 of 1481 (R4) |
| Video BIOS | `113-PHXGENERIC`, in ACPI's VFCT |
| IP versions | **Read on the device (R1, 2026-12-02):** GC 11.0.1 (gfx1103, Phoenix1: 1 SE, 2 SAs, 6 WGPs, 4 RBs), SDMA 6.0.1 (one instance), MMHUB 3.0.1, NBIO 7.7.0, OSSSYS 6.0.1, HDP 5.2.1, MP0 13.0.4, MP1 13.0.4, SMUIO 13.0.7, DCN 3.1.4, VCN 4.0.2 (variant 2), ATHUB 3.0.1, nothing harvested. One instance each but CLKA (7) and UMC (2). The table is test data, and the driver's model's (`3-system/common/OsNet.Drivers.Amd/Ip/Discovery/780m-ip-discovery.bin`; under `3-system/graphics/tests/unit` until R6) |

**What being an APU changes from GPU-Plan's RDNA 4 discrete-GPU assumptions:**

- **No VRAM BAR.** Instead there is the carve-out plus system memory through the GPU's page tables, so GPU-Plan §4.4 changes.
- **The SMU's firmware comes with the system BIOS.** It is always running and keeps thermal and fan control whatever the driver does. The driver only sends it messages.
- **The PSP is the platform's own security processor,** already running before os.net starts. The driver talks to it through the GPU's MP0 registers to load the graphics microcode.
- **The reset method differs.** amdgpu uses mode-2 resets on SOC21 APUs: one SMU message, for MP1 13.0.4 and 13.0.11 alike (R2, [GPU-Device-Bringup.md](GPU-Device-Bringup.md) §4). A mode-1 reset, AM's tool for discrete GPUs, does not apply here.
- **The display engine (DCN) is already running,** set up by the firmware. Nothing has to be reset or passed through to get a picture.

### 1.2 What exists

- **The Vulkan front end and its backend interface** (`3-system/graphics/OsNet.Vulkan`, OS-Plan D48–D52). The interface is shaped for a native backend: memory types, command recording, queue submission with fences, pipelines from SPIR-V, and dynamic rendering. It has one backend today, Venus.
- **The presentation port** (`IPresentationPort`) with its two paths: show a buffer in place, or copy rows into a surface.
- **Swapchains through `VK_KHR_display`,** over the screen the host lends.
- **The samples** (`vkcompute`, `triangle`, `cubes`, `mandelbrot`, `text3d`, `textures`) and the reference images. The harness compares captures against those images with a tolerance meant for a second GPU or driver (D53).
- **The UI engine (Blazor Native) and `desktop`.** On QEMU they draw through the same front end.
- **The capability API.** It covers BAR mapping with a chosen caching mode (D47), DMA memory and MSI-X. Several vectors per device is GPU-Plan §4.2's open item.
- **On the device:**
  - the admin service, `osnet-remote` and in-place reload with a trial that falls back to the stick;
  - an unattended device test tier (`dotnet build -t:DeviceTest`);
  - after Remote-Diagnostics-Plan A6, a watchdog and a crash record that survives a reset.
- **Screen capture since R0.** The admin service's `GET /screen` returns what the display shows as a PNG, read from the memory scanned out, and `osnet-remote screen` saves it (§10). Before R0 nothing could see the device's screen from the development machine.

### 1.3 References

GPU-Plan §1 holds the general list: the ISA guides, the machine-readable ISA, amdgpu, Mesa, and tinygrad's AM. For this target, add:

- **The RDNA 3 ISA guide** (GFX11), and the RDNA 3 entries of AMD's machine-readable ISA XML.
- **amdgpu's code for this target:**
  - the SOC21 path, `gfx_v11_0`, `gmc_v11_0` with `mmhub_v3_0_1` (MMHUB 3.0.1, R1), `sdma_v6_0` and `ih_v6_0` (OSSSYS 6.0.1);
  - `psp_v13_0_4` (MP0 13.0.4, R1) and `smu_v13_0_4_ppt` (MP1 13.0.4);
  - the DCN 3.1.x display code, for flips and the vertical blank only.
- **Mesa:**
  - the register database `src/amd/registers/gfx11.json`;
  - ACO's GFX11 support and addrlib's GFX11 swizzle modes;
  - the amdgpu drm-shim (`src/amd/drm-shim`), under which RADV compiles for a GPU that isn't present (R3). It replaced the forced-family null winsys, which Mesa removed.
- **tinygrad's AM.** It supports GFX11 discrete parts. Its order of steps and its use of kernel queues still apply, but its PSP and reset paths are for discrete GPUs.

## 2. Goal and success criteria

- **Vulkan compute on the device.** `vkcompute all` runs on the device through the AMD backend, with results equal to the CPU's, and the benchmarks are recorded.
- **Vulkan graphics on the device's monitor.** `triangle`, `cubes`, `textures`, `mandelbrot` and `text3d` show on the monitor through a swapchain. Captures read back on the device match the references within D53's tolerance.
- **The UI.** `uidemo` and `desktop` run on the device's display, driven by its USB mouse and keyboard.
- **Remote verification.** Every stage is checked from the development machine through the admin service: the log, `/screen`, and captures fetched with `osnet-remote get`. Bring-up handshakes are logged one exchange at a time.
- **Safety.**
  - A GPU hang or fault from an app ends that app's GPU work without taking down the host.
  - A wedged machine comes back on its own (A6's watchdog and the trial reset).
  - The driver never writes voltages, clocks or fan settings.
- **Tests run without the device too.** Host-independent logic is tested on stock .NET: discovery parsing, generated registers, packet encoding, the compiler, and addrlib. QEMU tiers stay green: the driver is absent there and every GPU suite skips.

Not goals here: GPU-Plan §2's non-goals, plus display mode setting, hotplug and more than the one monitor the firmware lit (later, §3.4).

## 3. Options considered

### 3.1 The first target

- **The device's 780M on bare metal. Chosen (the user, 2026-12-02).**
  - **For:**
    - no passthrough and none of its reset problems;
    - the device already has the remote loop: reload, trial, admin page and device tier;
    - the display is already lit;
    - thermal safety is in firmware.
  - **Against:**
    - GFX11 instead of GFX12;
    - APU memory and PSP paths that AM doesn't cover;
    - a GPU hang can wedge the whole SoC. A6's hardware watchdog and the stick answer that (§5).
- **The RX 9070 through passthrough (GPU-Plan §3.1 A).** Second target. GPU-Plan §4.3's per-generation interfaces keep the way open; nothing here may assume GFX11 outside its own IP-block implementations.

### 3.2 Bring-up reference

- **Follow amdgpu's SOC21 APU path step by step. Recommended.** It is the only complete implementation for this hardware. Its files are MIT-style licensed (confirm per file, GPU-Plan §4.3). R2 turns it into a written sequence with citations.
- **Follow AM.** Simpler and closer in spirit: one page table, kernel queues, no MES. But it does not cover APUs: there are no PSP-on-platform or mode-2 paths. Use it for the queue setup (R7), not for bring-up.

### 3.3 The shader compiler route

This is the plan's largest open choice, and R3 measures it before anyone chooses.

- **A. The managed compiler of GPU-Plan §3.5,** an ACO-style port to C# targeting GFX11 first.
  - **For:** it is the goal; shaders compiled on the device work, including apps built there with `csc`; no build-time tool.
  - **Against:** it sits on the critical path. Vulkan compute waits for compiler v1, and graphics waits for NGG vertex and fragment shaders, so bring-up bugs and compiler bugs get debugged together.
- **B. Interim: shader binaries compiled on the development machine at build time,** the way glslc produces SPIR-V today. The host's RADV in its forced-family, null-winsys mode compiles each pipeline of the image's apps for gfx1103. The AMD backend then uses RADV's shader ABI (user SGPRs, descriptor memory layout, push constants, vertex input) and loads the binaries keyed by SPIR-V and pipeline state. Compiler A then replaces them and is checked against them instruction for instruction.
  - **For:**
    - Vulkan on the device months earlier;
    - driver and compiler bugs separated;
    - a reference for A's output;
    - like firmware, it is GPU code, not CPU code, so "everything in the image is IL" still holds for the CPU.
  - **Against:**
    - only shaders known at build time run. Every pipeline variant an app makes must be enumerated, and RADV's prologs and epilogs keyed by dynamic state multiply them;
    - RADV's ABI is tied to one Mesa version, which must be pinned;
    - a native tool joins `prerequisites.targets`;
    - it is temporary work that A removes.
- **C. A mechanical translation of ACO to C#.** ACO is roughly 100k lines of C++ built around NIR, which would have to come too. It is the size of A without A's design freedom. Not recommended.

**Recommendation (R3, §10): B is the interim, and A follows from R8 against it, compute before graphics.**

- **R3 found the image's pipelines few and enumerable:** 21 pipelines and 37 shaders, every state static, so there are no prologs or epilogs.
- **The host's RADV compiles them for gfx1103 without the GPU.** It does this through Mesa's drm-shim: the forced-family null winsys named above was removed from Mesa.
- **A adopts RADV's shader ABI,** so B's binaries stay its oracle.
- **The backend keeps that ABI explicit in one place,** so switching between A and B touches neither the driver nor the front end.
- **The user decides (§9).**

### 3.4 Display

- **Inherit the firmware's scanout, and flip by writing its surface address. Recommended.**
  - The display engine keeps the mode the firmware set: no mode setting, no link training, no DMUB firmware.
  - A swapchain image in the carve-out is shown by writing the display pipe's surface-address registers under its update lock, as amdgpu's DC does for a flip.
  - Pacing comes from the timing generator's vertical blank, polled at first and then by interrupt through the IH.
  - R4 showed that it works on the device (§10): a second buffer in the carve-out shown and the console's back, at the vertical update, by the address alone. Whether it survives the GPU's bring-up is R4's re-run after R5 and R6.
- **Copy each frame into the firmware framebuffer.** The GPU copies with SDMA or a compute blit, which needs no display registers at all. This is the fallback if R4 fails, and R11's first step either way. It is the port's copy path, as on V3.
- **Full DCN 3.1.x with DMUB:** mode setting, hotplug, the other outputs. Later, own stage; not needed for the goal.

### 3.5 GPU memory

- **System memory through the GPU's page tables for app allocations; the carve-out for what must sit there. Recommended.**
  - The carve-out holds the PSP's trusted memory region, firmware, scanout buffers and the firmware framebuffer.
  - On an APU both are the same DRAM, and 512 MiB is small next to 24 GiB, which is why amdgpu also puts most APU allocations in system memory.
  - Vulkan's memory types then report a small device-local heap (the carve-out) and a large host-visible one. Snooped or uncached mappings per type are an implementation decision.
  - **System memory is one pinned block (OS-Plan D72, user, 2026-12-02).** The driver takes one pinned GC array at start (`SystemMemoryHeap`, 512 MiB by default, the GART's size; `Gpu.Amd.SystemMemoryMiB` on the command line), has the nucleus name its frames once (`OsNetCap_PhysicalRuns`), writes them into VMID 0's GART once with one TLB flush, and sub-allocates it with `RangeAllocator`. An allocation is a slice of the array: managed memory (`GpuMemory.Memory`), a GPU address, and a stable pointer for `vkMapMemory`; it touches neither the nucleus nor the GART. The block's last page is the dummy page faulting accesses land in. The driver is its one owner and lets it go last (`AmdGpu.Dispose`: the GPU's use stopped, the GART unmapped while the hub is on, the registers put back), and keeps it for the rest of the boot when any of that did not finish or an allocation is still live. R5 had DMA memory and a GART update per allocation (14 ms each, §10).
  - **The carve-out keeps what the hardware or firmware needs there:** the GART's table, the system aperture's default page, R4's scanout buffers, the PSP's ring, fence, command buffer and TMR, the SMU's driver table. Its allocations have the same managed surface (`GpuMemory.Memory` over the write-combining mapping); the CPU reads it at 126 MiB/s (§10), so it is written, not read back.
- **Everything in the carve-out.** Simpler page tables, but 512 MiB caps every app and the desktop together.

### 3.6 Queues

- **Kernel queues bound to hardware queue slots,** as GPU-Plan §3.2 recommends and AM does: one compute queue on the MEC, one graphics queue, one SDMA queue. MES and per-app queues come later (§7).

## 4. Key design decisions and constraints

### 4.1 Code layout and generation

- **Code layout follows GPU-Plan §4.2–§4.3.**
  - A driver assembly beside `OsNet.Drivers`, built only on ports and capabilities.
  - IP discovery selects one implementation per IP block and version.
  - Registers and packets are generated: registers from the kernel's `asic_reg` headers, PM4 packets from Mesa's packet tables, SDMA packets and MQDs from the kernel (R2's recommendation, §9). Hand-written offsets are not allowed.
  - The generator is `3-system/graphics/tools/AmdGen` (R5, §10): upstream files pinned by commit and SHA-256, never committed; a checked-in list of the names the driver uses; one register class per IP block, built once from its discovery entry, so driver code reads a field and never switches on a version.
  - The nucleus learns nothing about GPUs.
- **The AMD backend implements the existing backend interface.** The front end, swapchains and samples stay unchanged. Where the interface turns out Venus-shaped, it is fixed in the interface, not worked around in the backend (GPU-Plan §4.0). The host picks the backend by the device present: Venus with virtio-gpu-gl, AMD with the 780M.
- **GPU-Plan §4.5a holds.** Device-visible memory never lives on the GC heap, and nothing is allocated per frame or per submission. The baselines get device entries.

### 4.2 Firmware

- **Firmware is GPU-Plan §4.1's: taken from `linux-firmware` at build time,** selected by R1's IP versions, checked against a hash manifest in the repo, and never committed (OS-Plan D70). Built in R6's desk part (§10):
  - **The pin** is in `3-system/layer.targets`: a linux-firmware tag and commit, and an `AmdFirmware` item per file with the IP version it serves and its SHA-256. The files come from linux-firmware's own repository at that commit, never from the development machine's `/lib/firmware`, so the pin alone decides the bytes.
  - **The selection** is `AmdFirmwareDevice`, a list of discovery blocks and versions (`GC 11.0.1;MP0 13.0.4;SDMA0 6.0.1`): the device's, since R5 narrowed it to R1's versions (§10).
  - **The fetch** (`AmdFirmware`, which `DeviceIso` runs) keeps the files in `build/deps/linux-firmware-<commit>/` and checks every one against its hash each time it is used, not only when downloaded.
- **Only the device images carry it** (`dotnet build -t:DeviceIso`), as one ustar archive, `/system/amdgpu-firmware.tar`, laid out as linux-firmware is: `amdgpu/*.bin`, `LICENSE.amdgpu`, `WHENCE` holding its amdgpu entry reduced to the files carried, and `SHA256SUMS`. One archive, not a directory of files, because every ramdisk file is a boot module and Limine runs out of memory-map entries with 14 more modules than the images had (§10). QEMU images don't carry it. `dotnet build -t:DeviceReloadImage` makes the reload image that carries it (`build/reload/device`), since `build/reload/run` is the QEMU image's.
- **The driver loads only what the manifest lists, with its bytes** (`OsNet.Drivers.Amd/Firmware`): it finds a file by IP version as amdgpu names it, checks its SHA-256 against the archive's `SHA256SUMS`, and reads only the container headers amdgpu reads, for the images the PSP is sent.
- **The device stick holds firmware that is redistributable but not open source.** The image is local and never published.

### 4.3 The device

- **Hard stops come back on their own.** Before any stage that starts GPU engines (R6 on), A6's hardware watchdog must be in place: a GPU that wedges the memory fabric stops the CPU too, and only a hardware watchdog brings that back. Until then, every risky run uses `reload --trial`, and the user is told that a power cycle may be needed.
  - **State (2026-12-02): built, not yet met.** The FCH watchdog's driver exists and runs on every reloaded boot on trial, for its whole run, fed by the software watchdog (Remote-Diagnostics-Plan.md §9, "A6 on the device"), so a `reload --trial` bring-up is covered with no switch of its own. On the device it has armed, counted and been handed over across reloads (R1's session, §10), so the firmware leaves it usable; whether a deliberate total hang (`hang=all`) comes back unattended is still Tech-Debt S98's. R6 waits for that verification. The session that was to give it (2026-12-02, afternoon; Remote-Diagnostics-Plan.md §9, "A6 on the device: step 1") stopped after its first step: a plain `exec reboot` did not bring the device back, so a reset itself is not yet known to come back unattended on this machine, which comes before the watchdog's. Not met. There is no power control (the user, 2026-12-02), so Remote-Diagnostics-Plan.md A7–A9 come first: every device boot guarded and every reset backed by the FCH watchdog (A7), a golden stick (A8), then the lost reboot and `hang=all` (A9), which is where this prerequisite is met.
- **One agent drives the device at a time.** Device runs take a host-side lock, as the QEMU tiers do (`.tmp/qemu-tiers.lock`). The lock's name is an implementation decision recorded in Engineering-Notes.
- **Bring-up is logged exchange by exchange.** That covers each register handshake, each PSP command and its status, and each SMU message and its response. A step stops at the first unexpected answer instead of guessing (GPU-Plan §6). The log reaches the development machine through the admin service, and across a reset through A6's crash record.
- **The GPU's state at start is known.** A driver that finds the GPU initialised (after an in-place reload) resets it, with the APU's reset method from R2, or knows it is safe to reuse. A marker says "initialised by os.net" (GPU-Plan §4.5); not in a GC scratch register, which cannot be read before the graphics core is powered up, but in os.net's reload hand-off or crash record (R2). R6 proves the cycle start → reload → start, and the trial reset back to the stick.
  - **R5's blocks leave nothing to mark (§10):** stopping the driver, by the shell or by the host's stop before a reload, writes back every register it changed, so the next start finds the firmware's state. The marker is needed from R6 on, once a PSP ring and a TMR exist that cannot be put back by a register write.
  - **R6's marker (§10, "R6, the engines"):** a reload stops the driver first (the host's first reload participant, `IReloadParticipant`) and hands its outcome to the new boot on the command line, `Gpu.Amd.Previous=stopped|unclean`; the PSP's own `C2PMSG_71` (a ring registered) backs it up. No word means the firmware's state: every way a boot ends without the host's stop (a panic, the watchdog, a trial's expiry, a reboot) resets the platform, whose firmware boot carries no reload words. A start that finds either marker destroys the PSP's rings, resets the core (mode 2) and runs the whole sequence. Not in the boot record, which is 1-boot's and was being changed by Remote-Diagnostics-Plan A7: the reload's command line is the hand-off that exists, and a reset clears what the record would have carried. Written and tested at the desk; the device run proves it (Tech-Debt S114).
- **GFXOFF and power gating.** On an APU the RLC may power the graphics core down when idle, and registers then read garbage. The driver tells the SMU to keep it on before touching the graphics core. Re-enabling it is a later power stage.

### 4.4 Isolation

- **GPU-Plan §4.4's isolation rules hold.** VMID 0 only, so only trusted apps use the GPU until per-app address spaces exist. Every GPU mapping is owned and revocable, and released memory is unmapped before reuse.
- **The IOMMU stays as the firmware leaves it** (Hardware-Plan H8 decides the rest). The RTL8125's DMA already works under that setting.

## 5. Stages

"Spike" stages answer a question and record the answer. They build only what the answer needs, and what they build stays only if a later stage uses it. Each stage ends with its results in §10, Tech-Debt items for what it leaves, and a commit.

| ID | Kind | Stage | Shows | Needs |
|---|---|---|---|---|
| R0 | build | Remote eyes | the admin service serves the screen (`/screen`, the scanned-out buffer as PNG) and `osnet-remote screen` saves it; S95's screen half checked remotely | the current work done |
| R1 | spike, device | Probe | BARs with sizes and kinds, MSI-X vectors, the IP discovery table read from the carve-out and parsed, the IP versions, the carve-out's place in the GPU's and the CPU's address spaces, the firmware's scanout (surface address, pitch, format, timing) read from DCN; reads only; recorded in Hardware-Plan §1, the discovery table kept as test data | R0 |
| R2 | spike, desk | Bring-up sequence | for R1's versions, from amdgpu: the ordered sequence with citations (NBIO, GMC, IH, PSP ring and TMR, firmware loads and their order, SMU messages, RLC, CP, SDMA); which firmware files, and whether PSP or RLC loads each; GFXOFF; the reset method and how amdgpu recovers a used GPU; register sources (headers or `gfx11.json`) and each file's licence; the firmware manifest | R1's versions (can start on the candidates) |
| R3 | spike, host | Shader census and compiler route | every SPIR-V module and pipeline the image's Vulkan apps make (samples, the UI engine, `desktop`): capabilities, instructions, Vulkan features, pipeline variants; the host's RADV compiling them for gfx1103 with no GPU present; the work in a managed compiler for that set; a recommendation for §3.3 | none |
| R4 | spike, device | Display flip and vertical blank | a second buffer in the carve-out shown by writing the surface address, and the firmware's buffer back; the vertical blank seen through the timing generator; tested again after R5 and R6 | R1 |
| R5 | build | Driver, interrupts and memory | the driver assembly, discovery-driven IP selection, generated registers; GFXOFF held off; the IH ring on MSI-X; GMC: VMID 0 page tables over carve-out and system memory, allocators for both; `gpu` in the shell and the admin service's status show it | R2 |
| R6 | build | Firmware and engines | firmware in the device image with its manifest; PSP ring and TMR; microcode loaded; RLC, CP (PFP, ME, MEC) and SDMA running; SMU messages and temperatures; reset and re-initialisation across `reload` and the trial reset | R5; A6's watchdog |
| R7 | build | First work | an SDMA ring (fill, copy, fence, trap interrupt); a compute queue in a hardware slot with its doorbell; end-of-pipe fences and their interrupt; a hand-assembled kernel (an assembler generated from the ISA XML) checked against the CPU; a deliberately hung queue detected and recovered | R6 |
| R8 | build | Shader compiler v1 | §3.3's route B (D71): every census pipeline compiled at build time by RADV and converted into os.net's own format ([GPU-Pipeline-Format.md](GPU-Pipeline-Format.md)), which every image carries in `/system`; the compute shaders loaded and run, results equal to the CPU | R3's decision; R7 |
| R9 | build | Vulkan compute | the AMD backend under the unchanged front end: memory, buffers, descriptors, compute pipelines, command buffers, fences, barriers; `vkcompute all` on the device; benchmarks against Venus's; an app stopped with work in flight releases everything | R8 |
| R10 | build | Graphics | the graphics queue; NGG vertex and fragment shaders; images (linear first, then addrlib's tiled modes), views, samplers, blending, depth; `triangle`, `cubes` and `textures` off screen, captures fetched and compared with the references | R9 |
| R11 | build | Presentation | a presentation port on the inherited scanout: copy into the firmware framebuffer first, then R4's flips paced by the vertical blank; every scene on the monitor; `/screen` captures compared | R4, R10 |
| R12 | build | The UI | `uidemo` and `desktop` on the device with its USB mouse and keyboard (Tech-Debt S88 first); what R3 found the engine needs beyond R10; frame times against QEMU's | R11 |
| R13 | build | Robustness | hang and fault attribution and recovery, app stop with GPU work in flight, GPU memory per app, temperatures under sustained load; GPU suites in `dotnet build -t:DeviceTest` | R9 |

- **R5 is done in two parts.** Its desk part, the definitions generator, is done (2026-12-02, §10): registers, PM4 and SDMA packets and MQDs for every candidate IP version, and R1's probe on them. Its driver part (IP selection, GFXOFF, IH, GMC, `gpu amd`) is done and ran on the device (2026-12-02, §10).
- **R8 is done in two parts.** Its desk part, the format and the build-time compiler with every census pipeline in the bundle, is done (2026-12-02, §10). Its device part, the compute shaders dispatched and their results checked against the CPU, needs R7's compute queue.
- **R6 is done in three parts.** Its desk part, the firmware in the device image with its manifest and the loader, is done (2026-12-02, §10). The engines' code (PSP ring and TMR, the loads, the SMU, RLC, CP and SDMA, the stop, resets, `gpu amd start --engines` and a dry run against a model) is written and tested at the desk (2026-12-02, §10, "R6, the engines"). Its device run follows Remote-Diagnostics-Plan A9's proof that the FCH watchdog brings a hung machine back (§4.3), with Tech-Debt S114's checklist.
- **What can run in parallel.**
  - R0 and R3 need nothing from each other.
  - R2 can start on the candidate versions while R1 runs.
  - R4 runs beside R2.
  - R13 can start once R9 is in, beside R10–R12.
  - Device stages take turns (§4.3).
- **Later (§7):** full display, MES and per-app VMIDs, GFX12.

## 6. Risks and failure modes

- **Undocumented handshakes.** PSP and SMU behaviour is known only from amdgpu's source. Mitigation: R2's written sequence, exchange-by-exchange logs (§4.3), and stopping at the first unexpected answer.
- **The PSP is the platform's.** A malformed command reaches the security processor that also serves the CPU's firmware. Mitigation:
  - only commands amdgpu sends for this APU, in its order;
  - firmware only from the hash manifest;
  - never a TA or command outside R2's list.
- **A wedged SoC.** A bad page-table entry or a hung engine can stall the memory fabric, and with it the CPU, and the log is lost.
  - Mitigation: A6's hardware watchdog before R6, with the crash record carrying the log tail across the reset; the trial reload until then.
  - If neither catches it, a person power-cycles the machine. Budget for a few during R5–R7.
- **The display goes dark.** Touching GMC, power gating or a reset may stop the inherited scanout, and with it the only local view. R4 runs again after R5 and R6 to catch that early. The admin service and `/screen` remain the remote view. If the scanout does not survive, R11's copy path and an earlier display stage are the answer, and the plan is reordered.
- **DMA corruption.** As in GPU-Plan §6: map only owned memory, poison freed GPU memory in debug builds, and run each bring-up from a fresh boot.
- **GFX11 versus the RDNA 4 material.** GPU-Plan's notes are RDNA 4's. GFX11 differs in counters and wait states, encodings, and cache rules. Mitigation: the RDNA 3 ISA guide, Mesa's GFX11 paths, and the host RADV's output for gfx1103 (R3) as the reference.
- **The compiler is the long pole (§3.3).** R3 sizes it before the plan commits to a route.
- **The UI needs more than the samples.** R3's census includes the UI engine, so R10's scope is known before R12.
- **A wrong IP version guess.** Nothing past R1 assumes a version until R1 has read the table.

## 7. Later

- **Full display:** DCN with DMUB, mode setting, hotplug, more monitors; display audio stays out.
- **Many apps:**
  - per-app VMIDs and page tables;
  - MES-managed user queues;
  - GPU memory accounting and limits per app;
  - lifting the "trusted apps only" rule (GPU-Plan G10).
- **Power:** GFXOFF and clock gating re-enabled, so the iGPU idles.
- **The RX 9070 (GFX12)** as the second target, through passthrough on the development machine, reusing everything above the IP blocks.
- **Video decode** stays a non-goal.

## 8. Test intentions

- **Stock .NET** (`dotnet build -t:Unit` or `HostTest`):
  - the discovery parser on the device's captured table;
  - generated registers spot-checked against the headers;
  - PM4 and SDMA packet encodings against streams captured from the host's RADV;
  - the bring-up sequence replayed against a recorded transcript of the device's exchanges, so a refactor that reorders a handshake fails without the device;
  - the compiler (A) against RADV's gfx1103 output and the managed wave interpreter (GPU-Plan §7);
  - addrlib layouts against the native addrlib's tables;
  - the backend over a fake device.
- **QEMU tiers:** unchanged and green. The AMD driver finds no device and every GPU suite says it skipped.
- **On the device** (`dotnet build -t:DeviceTest`, its GPU suites skipping without the 780M):
  - each bring-up step's handshake;
  - fence round trip, SDMA throughput, dispatch results against the CPU;
  - every sample's capture against its reference, within D53's tolerance;
  - `/screen` against the frame the app drew;
  - a hung queue recovered without a reboot;
  - an app stopped with work in flight releases its memory and queues;
  - temperatures in range under a sustained load;
  - `reload` and the trial reset leaving a GPU the next boot brings up.
- **Baselines:** device entries beside Venus's in `gpu-baseline.json`: submission overhead, fence round trip, copy throughput, frame pacing.

## 9. Open decisions

- ~~**Firmware as the one non-IL input** (GPU-Plan §8).~~ Decided by the user on 2026-12-02 (OS-Plan D70): yes. AMD's GPU firmware runs on the GPU's own microcontrollers; it is taken from `linux-firmware` at build time, checked against the hash manifest, carried only in device images, and never committed (§4.2). Built in R6's desk part (§10).
- ~~**The compiler route** (§3.3).~~ Decided by the user on 2026-12-02 (OS-Plan D71), as R3 recommended (§10): B as the interim, A after it, with RADV's ABI. R8 compiles the samples' shaders on the development machine at build time with RADV (through the drm-shim, Engineering-Notes) and converts its output to os.net's own format there, so the image never parses Mesa's internal structures; the managed compiler (route A) replaces that step later, behind the same format.
- ~~**Register source:** the kernel's headers or Mesa's `gfx11.json`. R2 recommends.~~ R2 recommends a split ([GPU-Device-Bringup.md](GPU-Device-Bringup.md) §6): registers from the kernel's `asic_reg` headers, chosen per block by the discovery version and emitted as offset and base index; PM4 packets from Mesa's `cp_pm4_table_data_gfx11.json` plus the four KIQ packets from the kernel's `nvd.h`; SDMA packets from `sdma_v6_0_0_pkt_open.h`; MQDs from `v11_structs.h`; the PSP, discovery and SMU interfaces ported by hand. All MIT. `gfx11.json` covers only the GC registers a user-mode driver writes, so it is a cross-check, not a source. R5 built the generator on this (§10), without the KIQ packets: kernel queues are bound directly (Bringup step 39), so nothing sends them.
- ~~**How R1 reads the discovery table** (R1 on the device, §10).~~ Decided on 2026-12-02 by the orchestrating agent, under the user's instruction to proceed with its recommendations: **amdgpu's route, `MM_INDEX`/`MM_INDEX_HI`/`MM_DATA`** (Bringup step 3, `amdgpu_device_mm_access()`). Reads alone cannot reach the table: the CPU reads its 64 KiB at the carve-out's top as all-ones, and BAR 0 covers only the carve-out's first 256 MiB and cannot be resized. The probe saves both index registers, reads, and puts them back; those writes select an address and change no engine's state, and they are R2's Bringup step 3 anyway. Nothing else is written: no other GPU register, no PSP or SMU message. The window is serialised, one user at a time (`MmIndexWindow`, its own lock), since R5's driver will share it. The alternative, Linux on the device (Hardware-Plan H0's owed Linux part), shows versions and bases under `/sys/class/drm/card0/device/ip_discovery`, but not the binary the unit tests want.
- **ASD and MES** (R2's open questions): whether the PSP needs the ASD trusted application loaded, and whether the RLC and CP run without MES firmware. R6 tries without both first; each joins the firmware manifest only if the device needs it.
- ~~**Device-local versus host-visible heaps and their caching** (§3.5). R5 decides by measurement.~~ Decided for the CPU's side by R5's measurements (§10): two memory types, device-local and host-visible write-combining in the carve-out, and host-visible cached in system memory, snooped through the GART. The GPU's side (snooping's cost) is measured by R7's SDMA and revisited in R9. Where system memory comes from was decided by the user on 2026-12-02 (OS-Plan D72): one pinned GC array the driver owns, mapped into the GART once (§3.5), not DMA memory per allocation.
- **The device lock's form,** and whether GPU suites join `DeviceTest` or form a tier of their own.
- **Where the hand assembler lives,** and whether the managed compiler's encoder later replaces it.
- **OS-Plan decision records** for each stage, as GPU-Plan's milestones had.

## 10. Results

**R0 result (build, 2026-12-02).** The admin service serves what the display shows as a PNG (`GET /screen`), and `osnet-remote screen [--scale=N] [LOCAL]` saves it (Engineering-Notes, "The admin service").

- **The pixels are the memory being scanned out, read in place.** Nothing keeps a second copy of the screen that could differ from it. What is read is what the presentation layer shows now:
  - an app's lease of the virtio-gpu scanout, while one is shown: the lease's 2D resource as the app last drew it, which is what its presents transfer;
  - otherwise the console's surface: the firmware framebuffer itself, which the display engine scans out (the device and the device-like machine), or the virtio-gpu console resource (QEMU's normal machine).

  A frame a port shows in place from GPU memory (a Venus swapchain's blob) is not readable yet and answers 409 (Tech-Debt S100). R11's port on the 780M must offer capture of the frames it flips to, since there every frame is shown in place.
- **The read reaches the app through a host contract, as OS-Plan §3.14 asks.** `IScreenCapture` is a new L3 contract (`OsNet.Abstractions`): `Capture(Span<uint>)` copies the screen as 0x00RRGGBB, or says the size it needs, or that nothing readable is shown. The host serves it (`ScreenCapture` over `ScreenService` and `TerminalService`) among the app-facing services every app's container gets, as it serves `IShell` and `ILogHistory`. The admin app (an os.net system app) asks for it and encodes the PNG itself, in portable code.
- **Whole frames, without holding the console up.** The framebuffer is read without the console's lock: `TextScreen` counts its draws (odd while drawing, with interlocked increments that also drain the write-combining buffers), and a copy counts only if no draw began or ended meanwhile; after four tries it copies under the lock. GPU resources, which a mode change frees, are always read under their lock (a memory copy of a few ms). The tier checks the frame pixel for pixel against QEMU's own screendump.
- **Write-combined memory is read with streaming loads.** Every ordinary load from a write-combining mapping is an uncached read of its own; `MOVNTDQA` (`Avx2.LoadAlignedVector256NonTemporal`) fetches a line at a time. Measured below.
- **Format: PNG, 8-bit RGB.** Each row is Sub-filtered, which turns the console's runs of one colour into zeros, and deflated by System.IO.Compression, which is os.net's own deflate in IL (greedy matches, fixed Huffman codes). `?scale=N` (2 to 8) makes each N×N block one pixel, their rounded mean: a quarter of the bytes at 2, for a look rather than a reading.
- **Memory.** One 14 MiB frame buffer at 2560×1440, rented from the shared array pool (kept by the pool between requests rather than allocated each time); the PNG, 60–200 KiB for a console, in a memory stream. Each capture logs `admin: screen: …` with its read and encoding times, so the machine's own screen shows that it was read.

| Machine | Screen | Read | PNG encode | PNG size |
|---|---|---|---|---|
| Device-like, QEMU (KVM), the tier | 2560×1440 firmware framebuffer, the console | 15–16 ms | 43 ms whole; 16–59 ms at `scale=2` | 161 KiB whole; 64–75 KiB at `scale=2` |
| Normal QEMU, virtio-vga, by hand | 1280×800 virtio-gpu console resource | 0.4–1.9 ms | 7–60 ms (the first one compiles the encoder) | 24–26 KiB |
| Normal QEMU, `inputecho` leasing the screen | 1280×800, the app's 2D resource | 0.5 ms | 7 ms | 20 KiB |

The device's own numbers came with R1's session (below, "R1 on the device"): its framebuffer sits in the carve-out, mapped write-combining by the nucleus, where QEMU's is guest RAM, and the probe times plain, copying and streaming loads there.

- **Tests.**
  - Stock .NET: the encoder read back by stock zlib with every chunk's CRC checked, at 1×1, odd sizes and 2560×1440 across several IDAT chunks, the top byte dropped; scaling's rounded means and partial blocks; the route's two-step capture into a rented buffer and its refusals (`4-apps/web/tests/unit/ScreenRouteTests.cs`). The console's capture, with and without the lock, a draw begun during an unlocked copy making it start again, a buffer too small; streaming copies at unaligned starts and odd lengths; other pixel layouts (`3-system/graphics/tests/unit/DisplayTests.cs`).
  - `dotnet build -t:KernelDevice`: `AdminCheck` compares `/screen` and `/screen?scale=2` with QEMU's screendump of the same moment, pixel for pixel, reads the PNG's text with the console font (the previous capture's `admin: screen:` line must be on it), and checks that `scale=9` is refused; `RemoteCheck` runs `osnet-remote screen --scale=2`. The first run matched on the first try each time.
  - By hand in QEMU's normal machine with virtio-vga: the console resource and an app's lease, each equal to QEMU's screendump.
  - Not done: a cross-check against the GPU tier's VNC capture under Venus, since the frames there are blobs (S100).
- **On the device: run on 2026-12-02 in R1's session, on six reloaded boots** (the stick's image predates R0, so never on the stick's own boot). `osnet-remote screen` returned the reloaded console every time, its new boot's lines and the admin service's own `admin: screen:` lines included. Its times, below, are R1's results: the frame itself reads in 9 to 18 ms with streaming loads, but the capture as a whole took 1.6 to 1.8 s on most calls (Tech-Debt S104), until R1's completion staged the streaming loads through a small buffer: since then a capture reads in 14.5 to 34 ms ("R1 completed", below).
- **What `/screen` can and cannot say about S95.** It shows what the console drew into the framebuffer the reload handed on, at the address and mode the firmware gave. It cannot show whether the display engine still scans that memory out, which is what the monitor shows: a reload that stopped the scanout would still capture correctly. R1's reading of the display pipe (surface address, timing generator enabled) closes that gap remotely, and did on two reloaded boots ("R1 completed", below).

**R1 (spike, device; 2026-12-02): the probe is built; on the device it stopped at the discovery table** ("R1 on the device", below), **and was completed through `MM_INDEX`** ("R1 completed on the device", below). The device stopped answering at about 03:55 (every port refused) and needs a person to power-cycle it, so this is R1's desk half: the probe, the discovery parser and the capabilities they need, checked in QEMU and on stock .NET. None of R1's readings exist yet (Tech-Debt S102).

- **Where the probe lives:** `gpu probe [--gc] [--save=PATH]` in the shell, so `osnet-remote exec` drives it on any boot of this image; its code is the AMD driver assembly R5 grows from, `3-system/common/OsNet.Drivers.Amd`, beside `OsNet.Drivers` (GPU-Plan §4.2), built only on `OsNet.Drivers`' capabilities.
  - `Discovery/`: the IP discovery table, parsed and checked as amdgpu does (binary header v0–v2, IP list v1–v4 with v3's variant and sub-revision and v4's 64-bit bases, the GC, harvest and VCN tables, every checksum). R5 selects its IP blocks from it.
  - `Registers/`: `Register` (offset and base index, resolved against the table's bases as `SOC15_REG_OFFSET` does) and `RegisterReader`, which only reads. The probe's fifty-odd offsets are copied by hand from the kernel's headers, each cited to its line, in one file: the generator is R5's, and a spike should not decide its form (Tech-Debt S101). R5's generator has since replaced them, and `Register` is now a resolved address (below).
  - `Probe/`: `AmdGpuProbe`, the readings below, and `SmnWindow`.
  - Why not an in-image test: the readings are a record, not a verdict, and later stages (R4–R6) want the same view of a running GPU from the development machine.
- **Reads only.** Nothing is written to the GPU:
  - its command register is never written, and **`OsNetCap_PciClose` now clears bus mastering only if the driver wrote the command register**. Before, closing any function cleared it, which on the GPU could stop the firmware's scanout. Every DMA driver writes it (`EnableMemory`), so nothing changes for them; R5's driver needs the same rule, since its display DMA is the firmware's;
  - the discovery table is read through BAR 0 when it reaches the carve-out's top, else through the CPU at the framebuffer's physical address taken as the carve-out's start, never through `MM_INDEX`/`MM_DATA` (amdgpu's route before GMC, a write). Since §9's decision and R1's completion: through BAR 0, else through `MM_INDEX`/`MM_DATA` with both index registers put back;
  - the PMFW's flags word is on the SMN, which amdgpu reaches through the GPU's PCIe index register; the probe uses the root complex's index/data pair at 00:00.0 instead (configuration offsets 0x60/0x64, as Linux's `amd_smn_read()`), putting the index back after the read. That is the one write, and not to the GPU;
  - the graphics core is read only with `--gc`: nothing outside GC says whether it is powered (APUs of this generation have no `SMUIO_GFX_MISC_CNTL` GFXOFF status, amdgpu's only such check, `vangogh_get_gfxoff_status()`), and amdgpu reads none of it before the RLC's autoload.
  - Each register set runs only for the version it was copied for (MMHUB 3.3, MP0 13.0.4 or 13.0.11, MP1 the same, DCN 3.1.4), and says so when it skips; a register beyond BAR 5 is skipped, not reached through an index.
- **What it reads:**
  - PCI: command and status, each BAR's place, size and kind, the capability lists, MSI and MSI-X (vectors, table and PBA), resizable BAR's sizes;
  - early: `MP0_SMN_C2PMSG_33` bit 31, `RCC_CONFIG_MEMSIZE`, `IP_DISCOVERY_VERSION`, `DRIVER_SCRATCH_0..2`;
  - the discovery table: every block with version, instance and bases, the GC table's shape, harvesting, VCN fuses; `--save` writes it to `/disk` for `osnet-remote get`;
  - MMHUB: the frame-buffer window (`FB_LOCATION_BASE/TOP`, `FB_OFFSET`), AGP, the system aperture, L1 TLB, L2 and VMID 0 control, as the firmware set them; the table read again through the CPU at `FB_OFFSET`, which shows whether the CPU reaches the carve-out directly;
  - the memory map around the carve-out (a new capability, `OsNetCap_MemoryMap`: Limine's map from UEFI's, or the reload's handover, which keeps the firmware's entries), and whether any of it is RAM;
  - the PSP: `C2PMSG_81` (sOS alive), `C2PMSG_64` (ready), `C2PMSG_71` (a ring exists), `C2PMSG_33`; the SMU: the mailbox's last message, argument and response, and `FIRMWARE_FLAGS`;
  - DCN: its view of the frame-buffer window; each OTG's enable, totals, blanking, position and frame counter, read twice 500 ms apart for the refresh rate; each powered pipe's HUBP (power domain checked first): surface address, pitch, pixel format, tiling, viewport, blank and the OTG it follows. The surface's carve-out offset and CPU address are compared with where the console draws;
  - R0's measurement: a whole frame read with plain dword loads, `Span.CopyTo` and streaming loads, through the console's address and through the carve-out's other address (BAR 0 or `FB_OFFSET`), write-combining.
- **New capabilities, kept for R5:** `OsNetCap_PciMapReserved` maps memory the firmware set aside for a function outside its BARs (the carve-out at `FB_OFFSET`, which Bringup §2.2 says the CPU uses directly), refused where the memory map says RAM, since the direct map holds RAM write-back; `OsNetCap_MemoryMap`; the framebuffer's physical address (`FirmwareFramebuffer.PhysicalAddress`).
- **Corrections to Bringup found on the way:**
  - the PMFW flags' SMN address is `0x03B10028` (`MP1_Public` `0x03b00000` OR `smnMP1_V13_0_4_FIRMWARE_FLAGS` `0x3010028`), not `0x3010028`;
  - the PSP's mailbox has base index 1 in `mp_13_0_4` and 0 in `mp_13_0_2` (13.0.11), with the same offsets; the SMU's likewise (1 for 13.0.4 in `smu_v13_0_4_ppt.c`, 0 for 13.0.11 in `smu_v13_0.c`). The generator must choose the header by version, as Bringup §6 says, for the base index as well.
- **Tests:** stock .NET, the parser on a table built in the test (versions, variants, bases, the checks amdgpu refuses on) and registers resolved against its bases (`3-system/graphics/tests/unit/AmdDiscoveryTests.cs`); the in-image `caps.refuse_what_is_taken` checks that closing a function only read leaves its command register; `dotnet build -t:Check`, `KernelDevice` and `ReloadTest` pass. The device's table joins the tests once read.
- **Owed on the device** (S102, and R0's S93/S95): the readings above; R0's `/screen` with its timings after putting this build's `admin.dll` on the stick's `/disk`; and S95's screen half, which the probe answers on a reloaded boot from the OTG's frame counter and the HUBP's surface address.

**R1 on the device (2026-12-02): the PCI side and the carve-out's place read; the discovery table out of reach of reads.** The device answered after a power cycle, on a stick written from a build before Remote-Diagnostics-Plan A6 (no boot record, no `fch:` lines, no `gpu probe`; S97's 256 MiB data disk, so about `513c96f`). Master's image (`baf7634` plus this stage's probe changes) ran on six reloaded boots, each `reload --trial=600 --no-confirm`, after `admin.dll` was put on `/disk`; the last trial's expiry returned the device to the stick.

- **What the probe read** (`gpu probe` on 64:00.0, rev `0xBA`):
  - PCI: command `0x0006` (memory and bus mastering on, as the firmware left them) before the probe and after it closed the function, so the probe's `PciClose` rule holds on the device; the BARs, MSI and MSI-X as in §1.1; capabilities vendor-specific, power management, PCI Express (port type 1), MSI, MSI-X; extended ones vendor-specific, secondary PCI Express, ACS, ATS, PRI, PASID, 16 GT/s and lane margining, and no resizable BAR.
  - Early registers: `MP0_SMN_C2PMSG_33` `0x80000000` (the firmware's init done), `RCC_CONFIG_MEMSIZE` 512, `IP_DISCOVERY_VERSION` 2, `DRIVER_SCRATCH_0..2` zero (so amdgpu's fallback has no table address either).
  - The PMFW's `FIRMWARE_FLAGS` on the SMN: `0x00000001`, interrupts enabled, so the SMU firmware is up. The probe now reads it without the table, since its SMN address needs no base.
- **The carve-out in the CPU's address space: `0x640000000`–`0x660000000`, the top 512 MiB of DRAM.** The UEFI map marks `0x63f340000`–`0x660000000` reserved; above it, a second reserved entry to `0x680200000` reads as all-ones and is no DRAM. The probe found the start without MMHUB: BAR 0's first 64 KiB, the console's framebuffer, are the same bytes at `0x640000000` (the console was still drawing, so this is checked again up to three times). So BAR 0 maps the carve-out from offset 0 and the GOP framebuffer is at offset 0, as Bringup step 11 expects. Its place in the GPU's address space (`FB_LOCATION`) needs MMHUB's base, so it is still unknown.
- **The discovery table is beyond reads.** It sits at offset `0x1fff0000`, the carve-out's top 64 KiB:
  - BAR 0 ends at 256 MiB, and the function has no resizable BAR, so BAR 0 never reaches it;
  - through the CPU, at `0x65fff0000`, those 64 KiB read as all-ones, and the memory just below holds data. The probe walks down in 4 KiB steps, and the all-ones region is exactly the 64 KiB `DISCOVERY_TMR_OFFSET` reserves. The firmware protects it from the CPU (*inference*: amdgpu never reads it through the CPU, only through `MM_INDEX`, so nothing in its source says);
  - so amdgpu's route, writing `MM_INDEX`, is the only one left. It is a write to the GPU, which R1 does not make without the user (§9).

  Everything the generated registers resolve against the table's bases waits for it: the IP versions and instance counts, MMHUB's frame-buffer window, the PSP's and the SMU's mailboxes, and DCN's scanout (surface address, pitch, format, timing, the timing generator and its frame counter). So does the unit test of the real table.
- **The graphics core was not read (`--gc` not used).** Nothing outside GC says whether it is powered: the PMFW's flags say only that the SMU runs, the SMU's mailbox needs MP1's base, and these APUs have no GFXOFF status outside GC (above). Since power-on no driver has sent `EnableGfxImu`, so the core is most likely off (*inference*, Bringup §3), and a read of a powered-down core may hang the fabric. Without the table the probe has no GC bases anyway.
- **R0's frame-read times** (2560×1440, 14,400 KiB, write-combining mappings, the probe from the shell; every boot within a few ms of these):

  | Path | Plain loads | `Span.CopyTo` | Streaming loads |
  |---|---|---|---|
  | BAR 0 + 0, the console's address | 3,418 ms | 858–1,068 ms | 11.5–18.6 ms |
  | `0x640000000`, the carve-out through the CPU | 450 ms | 135 ms | 1.5 ms |
  | The console's own mapping (BAR 0), what `/screen` reads | | | 8.6–18.4 ms; `ReadRow` with the colour conversion 11.7–23 ms |

  - **Streaming loads are what make the read work:** 200 to 300 times faster than plain loads on both paths.
  - **The carve-out's own address is 7 to 8 times faster than BAR 0 for every kind of load,** which is why amdgpu maps it at `FB_OFFSET` on an x86-64 APU (Bringup §2). The console draws, and `/screen` reads, through BAR 0 because that is the address the GOP gave. R11's port and a later capture read the scanout through the carve-out's address.
  - **`/screen` itself was slower than its read.** `osnet-remote screen` reported the machine's read at 9.5 to 36 ms on the first call of a boot, and at 1,630 to 1,840 ms on most later calls, through the same mapping. Encoding takes 43 to 142 ms whole (PNG 232–236 KiB), 10 to 23 ms at `scale=2` and 4 (100–105 and 52–56 KiB). The probe's own whole-frame read into a new 14 MiB array varied the same way (11.7 ms, or 346 to 374 ms), while filling such an array takes 0.5 ms, and copying the frame into a page-aligned array at eleven offsets took 9 to 18 ms each. The cause was not found then (Tech-Debt S104); R1's completion found and fixed it (below).
- **S95's screen half, in part:** after each reload `/screen` showed the new boot's console, so the reloaded console draws into the framebuffer handed on. Whether the display engine still scans it out is DCN's to say, which waits for the table, and nobody looked at the monitor.
- **Free data points:**
  - **A6's FCH watchdog** (Tech-Debt S98): the first reloaded boot, from the stick, found `WDTx00 0x8` with `PMx00[7]` clear, then armed it (`fch: hardware watchdog armed: 30 s without a feed resets the machine (WDTx00 0x1, WDTx04 30 s left)`). The later reloaded boots whose logs were read (three of five) found it running with 59 or 60 s left, the hand-over's 60 s. So the firmware leaves it usable once its decoding is on, it counts, and the hand-over works. The trial's expiry reset through `Machine.Reboot`, which stops it, and the stick booted normally.
  - **S103 did not recur:** `/status` answered on all six reloaded boots, the first one from the stick's older image.
- **Probe changes kept** (`AmdGpuProbe`; the first two were removed when R1 completed, since `FB_OFFSET` gives the carve-out's address):
  - the carve-out's start from the memory map, when BAR 0 is smaller than the carve-out and the console draws through BAR 0, accepted only if its first 64 KiB are BAR 0's or its table offset holds the signature, and only above 4 GiB, where no chipset registers sit;
  - the length of the all-ones top;
  - the PMFW's flags without the table;
  - the frame read through the carve-out's CPU address and through the console's own mapping (`FramebufferPlacement.Console`).

**R1 completed on the device (2026-12-02): the discovery table read through `MM_INDEX`/`MM_DATA`, and the rest of R1's list.** Under §9's decision the probe reads the table through the GPU's own window. It ran on two reloaded boots of this stage's build (`reload --trial=600 --no-confirm` from the stick's boot, `reload.boot` 1 and 2, with this build's `admin.dll` put on `/disk` first); the second trial was left to expire, which returns the device to the stick.

- **The window** (`OsNet.Drivers.Amd/Registers/MmIndexWindow.cs`), as `amdgpu_device_mm_access()`: per dword, `MM_INDEX` takes the offset with bit 31 set (memory, not a register), `MM_INDEX_HI` the offset's bits from 31 up when they change, and `MM_DATA` is read. Both index registers are saved before and put back after, and each read holds the window's lock from the first index write to the last data read, as amdgpu's `mmio_idx_lock`. It is one object per GPU, which R5's driver will share; nothing else may write `MM_INDEX`. On the device the index registers held `MM_INDEX` `0x9fe087fc` and `MM_INDEX_HI` 0 before the read (the firmware's last use: a memory index, offset `0x1fe087fc`) and the same after it, on both boots.
- **The table:** binary header v1.1, 1,212 bytes, IP list v3, both checksums good; the same bytes on both boots. Through the CPU at `FB_OFFSET` + `0x1fff0000` the same 64 KiB read all-ones, as R1's first session found. Nothing in it identifies the unit: the IP list's `id` (`0x637E1687`) reads as Unix time 2022-11-23 12:48:07 UTC, the firmware's build stamp, and the GC and harvest tables hold the configuration only; there is no VCN, MALL or NPS table. It is kept unchanged as `3-system/graphics/tests/unit/780m-ip-discovery.bin` (in the driver's `Ip/Discovery` since R6), and `Amd780mDiscoveryTests` checks its versions, instance counts and GC configuration through the parser, and the addresses `AmdRegisters.From` resolves on its bases (amdgpu's fixed `MP0_SMN_C2PMSG_33` and `RCC_CONFIG_MEMSIZE` come out of MP0's and NBIO's bases plus the headers' offsets, as they should).
- **The versions** (one instance each unless said): GC 11.0.1 (gfx1103, Phoenix1: 1 shader engine, 2 shader arrays, 3 WGPs each, 4 render backends, wave size 32 in the GC table), SDMA0 6.0.1 (no SDMA1), LSDMA 6.0.1, MMHUB 3.0.1, ATHUB 3.0.1, NBIF 7.7.0, PCIE 6.0.0 (2), OSSSYS 6.0.1, HDP 5.2.1, MP0, MP1 and MP2 13.0.4, SMUIO 13.0.7, THM 13.0.3, FUSE 13.0.3, CLKA 13.0.3 (7), DMU (DCN) 3.1.4, VCN 4.0.2 variant 2, ACP 6.3.0, ISP 3.0.1, DF 4.0.0, UMC 11.5.0 (2), IOHC 7.0.1, FCH 8.1.0, DBGUIO 2.0.2 (3), SATA and XGBE 0.0.0 with no bases, and two IDs os.net has no name for (282, 13.0.1, and 286, 4.0.1). Nothing is harvested. 39 entries in all.
- **What they decide** ([GPU-Device-Bringup.md](GPU-Device-Bringup.md) is updated for them):
  - GC 11.0.1 takes the `gc_11_0_1_*` firmware, the `psp_13_0_4` TOC and `sdma_6_0_1`, as Bringup §5's first candidate;
  - the PSP is `psp_v13_0_4.c` (`mp_13_0_4`, mailbox base index 1) and the SMU's mailbox is `smu_v13_0_4_ppt.c`'s, so the usual pairing holds and `psp_v13_0.c`, with its SPI-ROM and USB-C functions, is not this device's;
  - the IH is `ih_v6_0.c`, and NBIO 7.7.0 means Bringup step 7's strap write applies;
  - **MMHUB is 3.0.1, which Bringup did not expect:** amdgpu drives it with `mmhub_v3_0_1.c` and its own header (`gmc_v11_0.c` `gmc_v11_0_set_mmhub_funcs()`), not `mmhub_v3_3.c`, which is Phoenix2's and Hawk Point2's. The generator had no definitions for it; `upstream.txt` now has a 3.0.1 layout from `mmhub_3_0_1_offset.h`/`_sh_mask.h`, cited to that function. Every selected register exists there with the same fields, 0x100 dwords below 3.3's window registers, and none of 3.3's hand-defined `DAGB*` registers is needed.
- **MMHUB 3.0.1, as the firmware set it:** the frame buffer at GPU `0x8000000000`–`0x801fffffff` (512 MiB) and `FB_OFFSET` `0x640000000`, the CPU address R1's first session found from the memory map. AGP empty (`0`–`0xffffff`, base 0). The system aperture's low end is `0x8000000000`; its high end reads as `0x200000ffffff` in the 256 KiB units `mmhub_v3_0_1_init_system_aperture_regs()` writes, far past the frame buffer. `MX_L1_TLB_CNTL` `0x501` (L1 TLB on), `VM_L2_CNTL` `0x00080602` (L2 cache off), `VM_CONTEXT0_CNTL` `0x01fffe00` (VMID 0 off): the firmware leaves translation off, and the display reads the carve-out through the system aperture. The UEFI map's reserved entry `0x63f340000`–`0x660000000` covers the carve-out; none of it is RAM.
- **PSP (MP0 13.0.4):** `C2PMSG_81` `0x0015dc35`, then `0x001666a1` on the next boot (non-zero, so the sOS is alive; it moves, so it is not a fixed flag), `C2PMSG_64` `0x80c00000` (bit 31: ready), `C2PMSG_71` 0 (no ring), `C2PMSG_33` `0x80000000`. So R6 starts from a PSP with no ring and no TMR from os.net.
- **SMU (MP1 13.0.4):** message register 0, argument 0, response 1. No driver has written a message since power-on (amdgpu's first is `TestMessage`, 1), and the mailbox is ready. `FIRMWARE_FLAGS` `0x1`, as before.
- **The display (DCN 3.1.4):** DCN's own copy of the frame-buffer window equals MMHUB's (`0x8000000000`–`0x801fffffff`, offset `0x640000000`).
  - Timing generator 0 runs (`OTG_CONTROL` `0x00010201`): 2720×1481 total, horizontal blank 2672 to 112 and vertical 1478 to 38, so 2560×1440 active; 59.98 and 59.99 frames/s measured over 500 ms, about 241.7 MHz of pixel clock (CVT reduced blanking's 241.5). Its frame counter read 28,212 on the first reloaded boot and 40,627 on the second: it never stopped across the reload. OTG1–3 are off.
  - Pipe 0 (HUBP0) is powered, not blanked, follows OTG0, and scans out GPU `0x8000000000`: carve-out offset 0, CPU `0x640000000`, BAR 0 + 0, the console's own framebuffer. Linear (`SW_MODE` 0), format 8 (ARGB8888), viewport 2560×1440 at 0,0, `PITCH` 2559: DC writes the pitch less one (`dcn20_hubp.c` `hubp2_program_size()`), so 2560 pixels, the GOP's 10,240-byte pitch. Pipes 1–3 are powered but blanked, with no surface.
  - The probe now prints the pitch plus one, beside the register's value.
- **S95's screen half is answered:** on both reloaded boots the display engine scans out the very memory the reloaded console draws into, with its timing generator running and its frame counter moving, so the monitor shows the reloaded console. Only the keyboard half is left.
- **The graphics core was not read (`--gc` not used), now for what the readings say rather than for want of bases.** Every non-GC reading says nothing has powered the core. The SMU's mailbox has never carried a message, and `EnableGfxImu` is the message that powers it (Bringup step 30). The PSP has no ring, so no RLC firmware was staged, and the RLC autoload that amdgpu waits for before any GC access never ran. Nothing outside GC reports GFXOFF (Bringup §3). A read would most likely return all-ones or zero and say nothing new, and a read of an unpowered core may hang the fabric, while the hardware watchdog's recovery from a total hang is still unverified (Tech-Debt S98). R6 reads GC after `EnableGfxImu`.
- **R0's frame reads again, now through `FB_OFFSET`:** through the carve-out's CPU address plain loads 449 ms, `Span.CopyTo` 135 ms, streaming loads 2.0 ms; through BAR 0, 3,420 ms, 1,068 ms and 17.4 to 21 ms. These are R1's first session's numbers.
- **Tech-Debt S104 found and fixed.** The probe read the frame straight into three fresh 14 MiB arrays, at different addresses, through `ReadRow`. Each took 352 to 379 ms: fresh, read again, and after `Array.Clear`. Through one row's buffer and a copy into the same arrays it took 12.4 to 13.1 ms. So the address was not the cause. The streaming loads from write-combining memory run 30 times slower when stores to a destination that is not in the cache come between them. `ScanoutRead.CopyStreaming` now loads 4 KiB at a time into a stack buffer and copies that out. On the next boot the whole-frame read took 14.0 to 16.5 ms. `/screen`'s read took 14.5 to 34 ms over four captures, against 1,662 to 1,826 ms over four on the boot before the fix; the PNG encode took 45 to 83 ms, and a capture 119 to 156 ms in all. Why `/screen` had been 4 to 5 times slower than the probe's 370 ms is an *inference*: the console's capture copies without its lock and starts again if a draw happened meanwhile, and the admin service logs a line per request, so a 370 ms copy was nearly always overlapped and retried up to four times before the locked copy.
- **Probe changes:** the window replaces the CPU fallbacks. The memory-map search for the carve-out, its comparison with BAR 0 and the walk over the all-ones top are gone: `FB_OFFSET` gives the carve-out's CPU address, and the CPU's view of the table is checked there (all-ones). The S104 measurement was run once and not kept.
- **Tests:** `AmdMmIndexWindowTests` checks the window over a model of the three registers: the writes in amdgpu's order with both index registers put back, a read across 2 GiB that moves `MM_INDEX_HI`, unaligned reads refused, and eight threads reading at once without interleaving. `Amd780mDiscoveryTests` covers the real table, `AmdDefinitionTests` MMHUB 3.0.1's offsets, and `DisplayTests` a streaming copy past one staging chunk. `dotnet build -t:Unit`, `-t:CheckFast` and `-t:KernelDevice` pass.

**R2 result (spike, 2026-12-02).** amdgpu's bring-up of this APU, read from Linux v7.3 for both candidate versions (GC 11.0.1 and 11.0.4), is written out with a citation per step in [GPU-Device-Bringup.md](GPU-Device-Bringup.md). Nothing in it has run on the device.

- **The sequence** (Bringup §2):
  1. Discovery: wait for `MP0_SMN_C2PMSG_33` bit 31; the table is the carve-out's top 64 KiB (10 KiB used), read through the `MM_INDEX`/`MM_DATA` window; every register is a discovery base plus an offset.
  2. NBIO: init registers, HDP remap, doorbell aperture. HDP flushes are skipped on an x86-64 APU: the CPU maps the carve-out at its physical address (`MMMC_VM_FB_OFFSET`), write-combined, not through BAR 0.
  3. GMC: read the frame-buffer window the firmware set, never write it; reserve the firmware framebuffer at offset 0 and the firmware region at the top; program MMHUB only (system aperture over the carve-out, VMID 0, TLB and L2).
  4. IH: one 256 KiB ring in the carve-out.
  5. PSP: no secure OS to load (the platform's is running); KM ring through `C2PMSG_64/67/69/70/71`; `LOAD_TOC` returns the TMR size; `SETUP_TMR` in the carve-out; `LOAD_IP_FW` for SDMA, CP PFP/ME/MEC, IMU, then RLC; `AUTOLOAD_RLC`.
  6. SMU: firmware-flags check, version check, then **`EnableGfxImu`**, which powers the graphics core up through the IMU; a driver table for temperatures.
  7. GFX: wait for the RLC's bootload status, then the GC hub, golden registers, clear-state buffer, doorbell ranges, CP unhalt, queues.
  8. SDMA 6.0: direct ring registers.

  Skipped: MES, display (DCN init and DMCUB), VCN, JPEG, every trusted application (ASD, HDCP, DTM), and late init's gating and GFXOFF.
- **What differs between the candidates:** the PSP's code file (`psp_v13_0_4.c` or `psp_v13_0.c`) and register header, the SMU mailbox's register definitions, and the `gc_11_0_x` firmware. The ring protocol, messages, golden settings, reset method and the CP's firmware architecture are the same.
- **The CP firmware is F32, not RS64,** on both candidates (v1.0 headers). AM's RS64 MEC path does not apply.
- **GFXOFF** (Bringup §3): the core is powered only after `EnableGfxImu`, and amdgpu touches no GC register, not even the GC hub, before the RLC autoload completes. amdgpu sends no `DisallowGfxOff` at init: GFXOFF stays disallowed until late init allows it. os.net never allows it until the power stage, and sends `DisallowGfxOff` after a reload.
- **Reset** (Bringup §4): mode 2, the SMU message `GfxDeviceDriverReset` with argument 2; there is no PSP mode-1 reset for these versions. On an APU amdgpu never resets at init and relies on the previous instance's clean shutdown (`amdgpu_pci_shutdown()`). After a crash, os.net destroys a live PSP ring, resets mode 2 and runs the whole sequence. Whether the display survives a mode-2 reset is not in the source; R4 measures it after R6.
- **Firmware** (Bringup §5): six files either way, about 1.1 MB: the PSP TOC, PFP, ME, MEC, RLC, IMU, and `sdma_6_0_1`. Sizes and SHA-256 are recorded for the R6 manifest. The PSP TOC/TA and IMU files are the same bytes for both candidates. There is no SMU file: the PMFW comes with the system BIOS. `LICENSE.amdgpu` allows binary redistribution with the notice, and forbids reverse engineering and disassembly. os.net reads only the container headers amdgpu parses.
- **Register source:** a split, §9.
- **Risks** (Bringup §8):
  - the PSP gets only a closed list of commands;
  - `psp_v13_0.c`'s SPI-ROM, USB-C firmware, memory-training and boot-config functions are never ported;
  - the TMR is never reused;
  - the scanout stays up only while the system aperture keeps covering the carve-out, and no DMCUB, Z-state or unload message is ever sent.
- **For R1** (Bringup §9): all IP versions and instance counts; `RCC_CONFIG_MEMSIZE`; the FB location and offset against the UEFI memory map; the PSP's sOS-alive, ready and ring-size registers; the SMU's firmware flags; whether GC answers at boot; whether the scanout surface sits at the carve-out's offset 0; BAR sizes.
- **For R6:** whether the RLC and CP run without MES firmware; whether ASD is needed; `SETUP_TMR` after a crash.

**R3 result (spike, 2026-12-02).** The image's shaders are few, small and static, and the host's RADV compiles every one of them for gfx1103 with no such GPU present. The tables are in [GPU-Shader-Census.md](GPU-Shader-Census.md).

- **Census.**
  - **19 SPIR-V modules:** 5 compute, 7 vertex, 7 fragment; 13 from the samples, 6 from Blazor Native's renderer. `desktop`, `uidemo` and the other UI apps add none: they all draw through `UiRenderer`, which creates no compute pipelines.
  - **Language:** 68 distinct opcodes and 23 `GLSL.std.450` functions in all; vkcompute needs 31 opcodes. Only the `Shader` capability, 32-bit types only, no calls (glslc's `-O` inlines). No atomics, subgroups, uniform buffers, derivatives other than implicit-LOD sampling, MSAA, geometry or tessellation.
  - **21 pipelines, 37 shaders:**
    - 5 compute: vector_add, reduce, mandelbrot (shared by `vkcompute` and `mandelbrot`), text3d, textures' pattern;
    - 16 graphics: triangle, cubes ×2, textures, and the UI's 12, which are 3 kinds × 4 values of one specialisation constant.
  - **State:**
    - one colour format (`B8G8R8A8_UNORM`), one depth format (D32_SFLOAT, cubes only), one sample;
    - static vertex input; triangle lists;
    - viewport and scissor the only dynamic state.
  - **The UI engine beyond the samples** (none of it new hardware): vertex pulling from storage buffers in both stages, two descriptor sets, a specialisation constant, `discard`, premultiplied blending, an R8 2D-array atlas read with `texelFetch`, timestamps.
  - **The UI's 12 pipelines are made lazily.** The 34 reference pages make 10 of them; no page draws a glyph or an image under both a rounded clip and a transform.
- **Route B works, through Mesa's drm-shim, not the null winsys §3.3 names.**
  - **The null winsys is gone.** Mesa removed the forced-family null winsys: 26.2.6 answers `AMD_FORCE_FAMILY=<family> has been removed. Please use AMDGPU drm-shim now.`
  - **The drm-shim replaces it.** It is an `LD_PRELOAD` library that fakes the amdgpu kernel driver with ioctls that do nothing. Its device table has `phoenix`, which is CHIP_PHOENIX and gfx1103. Mesa's `ac_gpu_info.c` maps Hawk Point, the device's `1002:1900`, to the same chip.
  - **Fedora does not package the shim,** and meson is not on the host. It was built by hand from the release tarball of the host's Mesa (Engineering-Notes has the recipe).
  - **What worked:**
    - `LD_PRELOAD=libamdgpu_noop_drm_shim.so AMDGPU_GPU_ID=phoenix VK_DRIVER_FILES=/usr/share/vulkan/icd.d/radeon_icd.x86_64.json vulkaninfo --summary` lists one device, `RADV PHOENIX`.
    - With `RADV_DEBUG=shaders,shaderstats,prologs,epilogs,metashaders,nocache` added, the samples' own assemblies ran unmodified on stock .NET, as the reference renderer runs them: `dotnet triangle.dll 1 --offscreen --frame 40 --size 640x400 --dump F`, and the same for cubes, textures, mandelbrot, text3d and `vkcompute all`.
    - The same worked for `htmlview` over all 34 reference pages.
    - The runs printed every shader's NIR, ACO IR, disassembly with encodings, and statistics.
    - Nothing executes. Frames come back blank and `vkcompute` reports a mismatch, so the host can compile but cannot check results.
  - **A C# probe** (Vortice, like the samples) re-created the UI's 12 pipelines with `UiRenderer`'s exact state. RADV's pipeline hashes matched those the pages produced. Through it:
    - `VK_KHR_pipeline_executable_properties` gave statistics and NIR, ACO IR and assembly text per stage;
    - `VK_KHR_pipeline_binary` gave one blob per shader: about 790 B of RADV's `radv_shader_binary` header (`ac_shader_config`, `radv_shader_info`), then the code.
  - **What comes out:**
    - all shaders wave64;
    - no spills, no scratch; at most 80 VGPRs (text3d), 48 in the UI;
    - code size about 30 KB for the samples (26.5 KB of it text3d) and 86 KB for the UI (quad's fragment shaders 16–18 KB each, 3200–3650 instructions, about 125 branches);
    - every vertex shader an NGG shader;
    - zero prologs and epilogs, because nothing makes vertex input or colour state dynamic;
    - about 150 KB in pipeline-binary form for the whole image.
  - **RADV's own meta shaders** were also compiled, for clears by drawing, buffer-to-image copies by drawing, the read-back and a metadata fill: 6 shaders, 2.2 KB.
- **What RADV's ABI couples a backend to** (census §5).
  - **User SGPRs:** one 32-bit descriptor-set pointer per set used, and push constants inlined as user SGPRs (every census pipeline). The high address half is fixed at `0xFFFF8000`, so descriptor sets and vertex-buffer tables must live in RADV's 4 GiB window.
  - **Descriptor sizes and layout:** buffer 16 B, image 32 B, sampler 16 B, combined 64 B (R8 found the sampler at its byte 48, and bindings placed in two passes by alignment rather than in binding order).
  - **Vertex fetch inside the vertex shader,** from one buffer descriptor per binding.
  - **GFX11's attribute ring,** reached through RADV's ring table at the vertex shader's `s[0:1]`.
  - **The register state** that RADV derives from `ac_shader_config` and `radv_shader_info`. Both are C structs serialised raw, so their layout is that of one Mesa version.
- **Variants for route B:** 21 pipelines, 37 shader binaries.
  - **The key** is each pipeline's SPIR-V, specialisation data and state. It must be computed the same way on the device and in the capture.
  - **Capture.** The dependable capture records what the apps actually create. The front end would record create-infos during the Venus test runs, and a host tool would replay them on the shim and extract binaries with `VK_KHR_pipeline_binary`. On top of that goes an explicit list for the variants no run reaches (today glyph and image with both tests).
  - **RADV's meta shaders are not needed.** The backend's copies and clears are its own: SDMA, CP DMA and colour-block clears, which route A needs too.
- **Route A's size** (file sizes from Mesa 26.2.6).
  - **Compute (vkcompute, then text3d and pattern): 59, then 109, distinct ISA opcodes.** It needs:
    - a SPIR-V front end for 54 opcodes (Mesa's `spirv/spirv_to_nir.c`, `vtn_variables.c`, `vtn_cfg.c`, `vtn_alu.c`, `vtn_glsl450.c`: 14.6k lines for the whole language);
    - divergence analysis (`nir_divergence_analysis.c`, 1.7k);
    - instruction selection for that subset (`instruction_selection/aco_select_nir_alu.cpp` 4.0k, `aco_select_nir_intrinsics.cpp` 5.1k, `aco_select_nir.cpp` 1.7k, setup and helpers 2.6k);
    - the IR (`aco_ir.h`/`.cpp` 4.6k);
    - liveness and register allocation (`aco_live_var_analysis.cpp` 0.7k, `aco_register_allocation.cpp` 4.3k); no spilling (`aco_spill.cpp`, 2.0k, not needed);
    - lowering: phis, CSSA, exec masks and branches (`aco_lower_phis`, `aco_lower_to_cssa`, `aco_insert_exec_mask`, `aco_lower_branches`: 2.6k), `aco_lower_to_hw_instr.cpp` 3.0k;
    - counter waits and hazards (`aco_insert_waitcnt.cpp` 1.2k, the GFX11 part of `aco_insert_NOPs.cpp` 2.1k);
    - the encoder, generated from the ISA XML (`aco_assembler.cpp` 1.9k).

    The optimiser and schedulers (`aco_optimizer*.cpp` 7.1k, `aco_scheduler*.cpp` 2.5k), `s_delay_alu` (a scheduling hint, `aco_insert_delay_alu.cpp`) and clauses can wait. Estimate: 10–14k lines of C#.
  - **Samples' graphics: +22 opcodes.** It adds:
    - NGG lowering for a vertex shader without culling or streamout: position and primitive exports, outputs stored to the attribute ring (`ac_nir_lower_ngg.c` 1.9k, `ac_nir_prerast_utils.c` 1.4k);
    - fragment input interpolation with `lds_param_load`/`v_interp_*`, colour export with format packing, `discard` (`ac_nir_lower_ps_early.c`/`late.c` 1.3k);
    - whole-quad mode for implicit-LOD sampling;
    - image sample, load and store descriptors (`ac_nir_lower_tex_coords.c` 0.6k);
    - our own ABI lowering in place of RADV's (`radv_nir_lower_abi.c`, `radv_nir_lower_vs_inputs.c`, `radv_nir_lower_descriptors.c`: 1.8k; `radv_shader_args.c` 1.1k).

    Estimate: +5–8k lines.
  - **The UI: +22 opcodes, no new class.** Its shaders are mostly the same operations in volume: 3.6k-instruction shaders that test the quality and compile time of register allocation, but need no spilling.
  - **Total to the UI: 15–22k lines,** against ACO's 57.6k lines of C++ plus the NIR and `ac_nir` code it stands on (17.7k for `ac_nir`).
- **The managed wave interpreter (GPU-Plan §7) for the compute subset.** About 2–3k lines. It needs:
  - a decoder for SOP1/SOP2/SOPC/SOPK/SOPP, SMEM, VOP1/VOP2/VOP3/VOPC, DS and MUBUF (MIMG store for pattern) in wave64;
  - the state: SGPRs, VGPRs, EXEC, VCC, SCC, M0 and the float mode;
  - LDS and `s_barrier` across the four waves of a 256-invocation workgroup (reduce);
  - buffer descriptors decoded for SMEM and MUBUF (base, stride, records, `offen`/`idxen`);
  - the scheduling words as no-ops;
  - the transcendentals within a tolerance, since the hardware's are approximate too.

  Graphics stages are outside it: they need the fixed-function rasteriser.
- **Recommendation for §3.3: B as the interim, A after it, compute first.**
  - **Why B first:**
    - the set is small and closed: 21 pipelines, about 116 KB of code, every state static, no prologs or epilogs;
    - the host compiles it for gfx1103 today without the GPU;
    - it takes the compiler, 15–22k lines to the UI, off the critical path of R8–R12;
    - bring-up bugs and compiler bugs are debugged apart;
    - A gets an instruction-for-instruction oracle, with statistics, NIR and ACO IR beside it.
  - **Conditions:**
    - **Mesa is pinned.** The host's `mesa-vulkan-drivers` follows Fedora's updates. The capture step checks the version and fails clearly on a mismatch; otherwise the shim and RADV are built from the pinned Mesa source as a prerequisite.
    - **The drm-shim joins `prerequisites.targets`.**
    - **Capture comes from recorded runs plus an explicit list.** A key missing at run time fails the app's pipeline creation with a clear error, never with a wrong shader.
    - **A adopts RADV's ABI** (user SGPRs, descriptor layout, address window, ring table), so B's binaries stay its oracle and the backend does not change at the switch.
  - **Cost of each route to "vkcompute on the device"** (after R7):
    - **B:**
      - the shim prerequisite;
      - a pipeline recorder in the front end;
      - a replay and extraction tool with a parser for `ac_shader_config` and the user-SGPR locations: about 1k lines of C#;
      - the backend's compute ABI: descriptor sets as RADV lays them out, the address window, `COMPUTE_USER_DATA` from the user-SGPR locations, `RSRC1/2/3`: about 1k lines.

      One stage.
    - **A:** compiler v1 (10–14k lines) and the interpreter (2–3k), plus the same compute ABI. Several stages, and the long pole.
  - **Cost to "uidemo on the device":**
    - **B adds** the graphics ABI: the NGG vertex-shader and fragment-shader registers that RADV derives in `radv_pipeline_graphics.c` and `radv_cmd_buffer.c`, the attribute ring and ring table, vertex-buffer tables, the 64-byte combined descriptor. That is 2–3k lines, which A needs as well.
    - **A adds** a further 5–8k lines of compiler on top of that.
  - **What switching from B to A touches:**
    - the backend's shader source, behind one interface: a lookup by key becomes a compile;
    - the build loses the shim, the Mesa pin, the capture step and the binaries in the image;
    - the front end's recorder stays, as the compiler's test corpus.

    With RADV's ABI kept, the driver, the descriptor writer, the register emission and the front end are untouched. A later, simpler ABI of our own changes the backend's ABI module only.
- **Built and kept:** nothing. The shim, the census programs and the probe were throwaway, in `.tmp/`. The route awaits the user's decision (§9).

**R4 (spike, device; 2026-12-02): the inherited scanout flips by its surface address, and the vertical blank is seen through the timing generator.** `gpu flip` (`3-system/common/OsNet.Drivers.Amd/Probe/FlipProbe.cs`) ran once on the device, on a reloaded boot of this stage's build (`reload --trial=600 --no-confirm` from the stick, `admin.dll` put first), whose trial then expired into the stick. A second session (the hold with captures, a reload during a hold, and the refresh rate against the development machine's clock) waited for the device lock behind A6's run, which left the device down (an `exec reboot` that never came back, about 12:15); it needs a person to power-cycle it, and those three checks are owed (below, and Tech-Debt S109, S110). Writes: only pipe 0's `DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH`, `DCSURF_PRIMARY_SURFACE_ADDRESS` and `DCSURF_FLIP_CONTROL.SURFACE_FLIP_TYPE`, through the generated definitions, plus the `MM_INDEX` pair as in R1 (put back). No PSP or SMU message, no GC access, no mode or timing change.

- **The firmware's flip settings** (HUBP0, before and after every run): `DCSURF_FLIP_CONTROL` `0x04100000`: flips at the vertical update (`SURFACE_FLIP_TYPE` 0), no surface update lock, no VUPDATE skip, no stereo, `SURFACE_FLIP_PENDING_DELAY` 65; `DCSURF_FLIP_CONTROL2` `0x40` (no triple buffering, no GSL); `SURFACE_CONTROL` 0 (no TMZ, no DCC); VMID 0. OTG0's master update lock is not held, `VSTARTUP_START` 13, `VUPDATE_PARAM` offset 680 width 320, no keep-out. All three vertical interrupts are off (`OTG_VERTICAL_INTERRUPTn_CONTROL` `0x1000`: enable bit 8 clear, the status bit 12 set) with position 0.
- **The carve-out (512 MiB), by DCN's registers:**

  | Carve-out offset | Size | What |
  |---|---|---|
  | `0x0`–`0xe10000` | 14,400 KiB | the firmware framebuffer, pipe 0's surface (the console) |
  | `0x1000000`–`0x1e10000` | 14,400 KiB | R4's second buffer, 2 MiB-aligned above the framebuffer; used only while `gpu flip` runs |
  | `0x1fe00000`–`0x1fe70000` | 448 KiB | the display microcontroller's (DMCUB) windows: `DMCUB_CNTL` `0x001900c6`, enabled by the firmware; `REGION4` (inbox, 64 KiB at `0x1fe00000`), `CW3` (128 KiB at `0x1fe20000`), `CW4`, `CW5`, `CW6` (64 KiB each at `0x1fe40000`, `0x1fe50000`, `0x1fe60000`); `CW0`/`CW1` (code and stack) are off, so the firmware's code is not in the carve-out |
  | `0x1fe70000`–`0x1fff0000` | 1.5 MiB | nothing in DCN's registers names it (Tech-Debt S111) |
  | `0x1fff0000`–`0x20000000` | 64 KiB | the discovery table's reservation (all-ones to the CPU, R1) |

  - **Free: 16 MiB to `0x1fe00000`, 494 MiB.** The CPU reads data in every 64 KiB of the carve-out, free or not (DRAM nobody cleared), so the content says nothing about use; the registers decide. The video BIOS's own figure for the firmware's use is not read (S111), so R5's allocator reserves the whole top 2 MiB (`0x1fe00000` up), not 64 KiB as Bringup step 11 had it.
  - **The TMR (R6) fits with room to spare.** amdgpu's default is 4 MiB (`PSP_TMR_SIZE`), replaced by the size `LOAD_TOC` returns, aligned to 1 MiB and preferably to its own size (`psp_tmr_init()`): a 4 MiB TMR naturally aligned just below the top reservation sits at `0x1f800000`. With it, the IH ring, the PSP's buffers and three swapchain images of 14,400 KiB each (R11), well over 400 MiB stay free.
- **Filling the second buffer:** 14,400 KiB written through the carve-out's CPU address (write-combining) in 23 ms, read back with streaming loads in 11 ms, every pixel right; 80 sampled pixels read through the GPU's own window (`MM_INDEX` at carve-out offset 16 MiB) equal what the CPU wrote, so the CPU's `FB_OFFSET + offset` and the GPU's `FB_LOCATION + offset` are the same bytes past the framebuffer too.
- **Flips at the vertical update (the firmware's type): no tear, at most one frame.** 20 flips (10 to the second buffer, 10 back), each written at another line of the frame (0, 148, 296, … 1332): every one latched at **line 25**, inside the blank (1478 to 38), in the same frame when written before line 25 and in the next otherwise, never two frames on. The pending bit cleared and the pipe's fetched address (`DCSURF_SURFACE_EARLIEST_INUSE`) changed together, within one poll (3–4 µs). Write to latch: 0.28 ms when written at line 0 (25 lines of 11.24 µs), 15.27 ms when written at line 148, mean 7.78 ms, max 15.27 ms: the time to the next line 25, so the latency is one frame at most and set by where in the frame the flip is written. Two frames later the pipe still fetched the new surface every time.
  - **Line 25 is the vertical update.** `VSTARTUP_START` is 13 and the blank ends at line 38, so VSTARTUP and, with `VUPDATE_PARAM`'s offset of 680 pixels (a quarter line), VUPDATE fall at line 25 (*inference* from the registers and the latch line; DC's `dcn10_get_vupdate_offset_from_vsync()` places VUPDATE at the blank's end less `vstartup_start`, plus one, counted from its own origin). The new surface's first fetched line is the frame's first active line, 13 lines (146 µs) later. A presenter that writes the next address before line 25 shows it in that frame.
  - `OTG_STATUS.OTG_V_UPDATE` was never seen set while polling: it is a pulse shorter than the 2–3 µs between polls, or not a level. The latch itself is the evidence.
- **Immediate flips tear, as they should.** 20 more with `SURFACE_FLIP_TYPE` 1: each took 2–3 µs (21 µs once) and latched at the very line it was written on (0 to 1332), 18 of 20 outside the blank, so the monitor showed the old buffer above that line and the new one below for one frame. R11 has no use for them; they are measured so the flip type is known to matter, and the firmware's type (vertical update) is put back after.
- **The vertical blank, polled through OTG0** (300 frames, 1.64 register reads per µs, the shell's thread on one CPU):
  - frame to frame 16.6490 ms, sd 0.7 µs, min 16.6474, max 16.6508; blank start to start the same (sd 0.8 µs). No poll was late by a frame: no preemption showed in 5 s.
  - **The frame counter steps at line 0** (every one of 300), 3 lines after the blank begins at line 1478; `OTG_V_BLANK` lasts 0.461 ms (sd 0.6 µs), 41 lines, as `V_BLANK_START_END` says. So "the next vertical blank" is the next counter step, and the counter is a frame number the port can key presents to.
  - **The rate, 60.064 frames/s by the machine's `Stopwatch`,** is 0.19 % above what the timing implies: 2720 × 1481 at CVT reduced blanking's 241.5 MHz is 59.951 Hz, and R1 measured 59.98–59.99 over 500 ms with a sleep. Either the pixel clock is 241.96 MHz or os.net's `Stopwatch` runs 0.19 % slow (its TSC calibration). `gpu flip status` was added to settle it against the development machine's clock (two readings minutes apart); it is owed with the second session. R11's `NextRefresh` measures the period on the frame counter in its own clock, so it is right either way; a 0.19 % clock error would matter elsewhere (timeouts, the profiler), so it gets its own check.
- **Why no update lock.** amdgpu's DC writes the address's high half, then the low half, which latches both (`hubp3_program_surface_flip_and_addr()`), and takes OTG's master update lock only to group a plane's other registers with it (`dcn20_pipe_control_lock()`). An inherited mode changes nothing else, so `DcnScanout` writes the two halves and nothing more: no lock that a crash could leave held and freeze the pipe's updates. The device bears it out: every fetched address read back was one of the two whole surface addresses, never a mix of halves, and the pending bit and the fetched address changed together, within the 3–4 µs between two polls.
- **The API R11 keeps** (`3-system/common/OsNet.Drivers.Amd/Ip/Display/DcnScanout.cs`; IP discovery moved to `Ip/Discovery` beside it, where R5's IP blocks join them): `DcnScanout.Inherit(registers, dcn)` finds the pipe the firmware lit (powered, unblanked, on a running timing generator) and reads its mode once: `Width`, `Height`, `PitchPixels`, `PixelFormat`, `SurfaceBytes`, the vertical total and blank, `FirmwareSurface`, `FirmwareFlipImmediate`.
  - `Show(address, immediate = false)` writes the surface address (high, then low; the flip type only when it differs). `WaitForFlip(timeout)` waits until the pending bit is clear and the pipe fetches the new address (`hubp2_is_flip_pending()`'s test). Together they are `IPresentationPort.Show`'s contract: return once the frame shown before is free again.
  - `FrameCount`, `Line`, `InVerticalBlank` and `WaitForVerticalBlank(frame, timeout)` give `NextRefresh` its phase: the frame counter steps at a fixed line, so one reading and the measured period place every later refresh.
  - `ShowFirmwareSurface(timeout)` puts the console's framebuffer and the firmware's flip type back.
  - The waits poll, yielding between register reads (0.6 µs each on the device, allocation-free): a flip or a blank is at most one frame away. When R5 routes OTG's vertical interrupt through the IH they block on it, with the same signatures.
  - Why this shape: it is what a port that shows frames in place needs and no more. No mode setting, no plane configuration and no second pipe (§3.4); addresses rather than buffers, since R5's carve-out allocator owns memory; one object per pipe with its own lock, so two presenters cannot interleave an address's halves.
- **What the vertical interrupt would take (R5, not built).** DC's vblank interrupt on DCN 3.1.4 is not the vertical interrupts above but the timing generator's VSTARTUP event: enabled by `OTG_GLOBAL_SYNC_STATUS.VSTARTUP_INT_EN`, acknowledged by its `VSTARTUP_EVENT_CLEAR`, IH source `DC_D1_OTG_VSTARTUP` for OTG0 (`irq_service_dcn314.c` `vblank_int_entry`). The flip's own completion has one too: `HUBPREQ0_DCSURF_SURFACE_FLIP_INTERRUPT` (`SURFACE_FLIP_INT_MASK`, `SURFACE_FLIP_CLEAR`; source `HUBP0_FLIP_INTERRUPT`), and so has the vertical update (`OTG_GLOBAL_SYNC_STATUS.VUPDATE_NO_LOCK_INT_EN`). amdgpu takes every DCN source from the IH ring as client `SOC15_IH_CLIENTID_DCE` (`amdgpu_dm_irq.c`); vertical interrupt 0 serves only its secure-display build. So R5 needs its IH ring on an MSI-X vector, the DCE client's entries decoded, and per interrupt one enable write and a clear on each; those registers join the selection then. With VSTARTUP at line 25 (above), the interrupt would come at the same moment a flip latches: the right time to show the next frame is before it, so R11 still predicts from the frame counter's phase and uses the interrupt only to wake.
- **The console comes back whatever happens.** The probe shows the console's framebuffer again at its end, on an exception (`finally`), and when the host stops: a `reload` or `reboot` asked for during a hold signals `ApplicationStopping`, whose callback shows the console under the same lock as every flip, so no flip can follow it. That path is unit-reasoned and code-reviewed but **never run on the device** (the second session's reload during a 200 s hold was to check it; Tech-Debt S110). A reset (a trial's expiry, the watchdog, a panic on trial) re-runs the firmware, which lights the console's framebuffer again: this session's trial expired into the stick, whose boot A6's run then used. What is not covered: a panic or halt without a reset while a buffer is held leaves the pipe on it, and a later boot of this image sees it (`gpu flip` refuses to measure and says so; `gpu flip restore` shows the console). Neither happened (Tech-Debt S110), and R11's port, which flips continuously, needs the nucleus's panic path to put the console back.
- **What `/screen` proves: the console's framebuffer, not the scanout.** `/screen` reads the console's surface (R0), which the console keeps drawing while the pipe shows the second buffer, so a capture during a hold shows the console, not the bars. The evidence of which buffer is on the monitor is the pipe's own: `RequestedSurface` and `ScanningSurface` (the `EARLIEST_INUSE` address) with the frame counter moving, which `gpu flip status` and the hold's once-a-second lines print. The capture during a hold was planned for the second session to show exactly this, and is owed. R11's port must let `/screen` read the frame it flipped to (Tech-Debt S100).
- **Owed on the device (the second session):** `gpu flip --hold=20` with `osnet-remote screen` during the hold (the console expected, while the hold's lines show the pipe fetching the second buffer); a `reload` during `gpu flip --hold=200`, then `gpu flip status` on the new boot (the console's framebuffer expected); `gpu flip status` twice minutes apart, timed on the development machine too, for the refresh rate against both clocks; and a person at the monitor once (S109).
- **For R5 and R6:** R4 runs again after each (§5), now `gpu flip` with its census, which also shows whether GMC's reprogramming and the mode-2 reset left the scanout, the DMCUB windows and the frame counter as they were.
- **Tests:** `AmdDcnScanoutTests` (stock .NET) drives `DcnScanout` over a model of DCN 3.1.4's registers at the 780M's own addresses (from its discovery table): the pipe the firmware lit is found and a stopped timing generator refused; a flip writes the high half, then the low, and nothing else; an immediate flip sets only the flip type and the firmware's comes back with its other bits; restoring what is shown writes nothing; the waits return when the model latches or counts, and time out when it does not; unaligned and out-of-range addresses are refused. `dotnet build -t:Unit`, `-t:CheckFast` and `-t:KernelDevice` pass.
- **Kept:** `DcnScanout` (R11's), `gpu flip` (R4's re-runs after R5 and R6), the DCN registers it reads in the selection (`EARLIEST_INUSE`, `FLIP_CONTROL2`, `VMID_SETTINGS_0`, OTG's `VSTARTUP`/`VUPDATE`/keep-out/global control and vertical interrupts, DMCUB's control and windows).

**R5, the generator (build, desk part; 2026-12-02).** The driver's registers, PM4 and SDMA packets and queue descriptors are generated for every candidate IP version, and R1's probe reads only generated definitions (its hand-copied `ProbeRegisters.cs` is gone, Tech-Debt S101 closed). Nothing ran on the device; R5's driver part waits for R1's run.

- **Inputs** (`3-system/graphics/tools/AmdGen/upstream.txt`). 24 files of Linux v7.3 (`c03c1a14507d`, as R2 read) and Mesa 26.2.6's `cp_pm4_table_data_gfx11.json` (`8e87a503ebd9`, the Mesa R3 used), each pinned by SHA-256.
  - **Fetched, not committed.** They are 35 MB (NBIO's mask header alone 16.7 MB, DCN's 8 MB) of which the driver names a few hundred definitions. `dotnet build -t:AmdDefinitions` fetches them once into `build/deps/amd` from git.kernel.org and Mesa's GitLab at the pinned commits, and the generator refuses any file whose bytes differ.
  - **Licence checked per file.** Every file must carry the MIT permission notice before its first preprocessor line (Mesa's JSON: its SPDX MIT tag), and naming the GPL fails it. All 25 pass. Each generated file names its sources with their copyright lines; THIRD_PARTY_NOTICES.md has the notices.
- **Selection** (`AmdGen/selection.txt`): a checked-in list of names per class, grouped and commented by Bringup's steps. `NAME` emits the offset, `NAME *` or `NAME F G` the fields too, `PREFIX#SUFFIX` a family of numbered units.
  - **Why a list.** The headers define about 26,000 registers for these blocks (GC 5,494, DCN 6,515, NBIO 12,903), and emitting them all would put megabytes of metadata in every image for a driver that names a few hundred.
  - **Why not derived from amdgpu's sources.** The registers amdgpu's files name would be an automatic rule, but it pulls in their debug dumps, RAS and performance counters (460 in GC's files alone), and ties the image to code os.net does not port.
  - **What it holds.** The list was seeded from the registers the functions Bringup cites use (extracted from those functions, then curated), plus R1's probe. A register joins when driver code first needs it.
  - **What the generator refuses.** A name no version defines, a field missing or different between versions or between a family's units, and an entry beyond 24 bits.
- **Output shape** (`3-system/common/OsNet.Drivers.Amd/Generated`, namespace `OsNet.Drivers.Amd.Registers`). One sealed class per IP block: `GcRegisters`, `MmhubRegisters`, `NbioRegisters`, `OsssysRegisters`, `Mp0Registers`, `Mp1Registers`, `DcnRegisters`.
  - **Members.** A `Register` field per register, holding the resolved dword address (its block's discovery base plus the offset). A family is a method over a private array (`OTG_OTG_CONTROL(int)`, `..._Count`), since unit strides are not always even (DCN's power domains run 0–3, then 16–19). Fields are constants by the kernel's names (`OTG_OTG_CONTROL__OTG_MASTER_EN_MASK`, `__SHIFT`), with `Field.Get`/`Set` as `REG_GET_FIELD`/`REG_SET_FIELD`.
  - **Built once per block.** `XRegisters.For(IpBlock)` maps the block's version to a layout, a table of `base index << 24 | offset` entries per version, through one generated switch, and resolves every entry against the block's bases. It returns null for a version without definitions. `AmdRegisters.From(table)` does this for every block.
  - **Why this shape.** Driver code holds the instance and reads a field: no version switch, and no per-access cost beyond a field load (a family adds a bounds check). Fixed per-version classes behind an interface would cost a call per access. Generic specialisation over static abstract members would put every IP-block implementation's code under type parameters, on features os.net's JIT path has not been tested with.
  - **Absent registers.** A register a version lacks, or whose base index the table does not give, is `Register.Absent` (`IsPresent` false), never a wrong address. `RegisterReader` says why it cannot read one.
  - **Constants.** `FixedRegisters` holds the offsets amdgpu reads before any base is known (`amdgpu_discovery.c`), and `SmnAddresses` the SMN windows and the PMFW flags (`smu_v13_0.h`). Each constant is cited to its line.
  - **Packets** (namespace `OsNet.Drivers.Amd.Packets`). `Pm4.Opcode` holds all 120 type-3 opcodes and `Pm4.RegisterWindow` the `SET_*_REG` windows (`nvd.h`). `Pm4.Pfp`, `Pm4.Me` and `Pm4.Mec` hold each engine's type-3 header and the 26 selected packets: every field as `X_Dword`, `X_Shift`, `X_Mask` (in place), and its enumerated values. `Sdma.Op` and `Sdma.SubOp` hold the opcodes, and 11 SDMA packets follow the same form.
  - **Queue descriptors** (namespace `OsNet.Drivers.Amd.Queues`). `V11GfxMqd`, `V11SdmaMqd` and `V11ComputeMqd` are sequential structs of one `uint` per dword, each checked against the offset its comment states. They are laid over DMA memory, never the GC heap (since OS-Plan D72: over the driver's GPU memory, which may be its pinned block, through `GpuMemory`'s pointer).
- **IP versions with definitions:**

  | Block (discovery ID) | Versions | From |
  |---|---|---|
  | GC, with SDMA 6's registers (`Gc`) | 11.0.1, 11.0.4 | `gc_11_0_0`, with `gfx_v11_0.c`'s `_gc_11_0_1` overrides and its two registers the header lacks |
  | MMHUB (`Mmhub`) | 3.0.1 (the 780M's, added after R1 read it); 3.3.0, 3.3.1, 3.3.2, 3.4.0, 3.4.2 | `mmhub_3_0_1`; `mmhub_3_3_0` |
  | NBIO (`Nbif`) | 7.7.0, 7.7.1 | `nbio_7_7_0` |
  | OSSSYS, the IH (`Osssys`) | 6.0.0–6.0.2; 6.1.0, 6.1.1 | `osssys_6_0_0`; `osssys_6_1_0` (`IH_RB_BASE` 0x81 against 0x83) |
  | MP0, the PSP (`Mp0`) | 13.0.4; 13.0.11 | `mp_13_0_4` (base index 1); `mp_13_0_2` (base index 0) |
  | MP1, the SMU (`Mp1`) | 13.0.4; 13.0.11 | `smu_v13_0_4_ppt.c`'s mailbox (base 1); `smu_v13_0.c`'s (base 0) |
  | DCN (`Dmu`) | 3.1.4 | `dcn_3_1_4` |

  - **SDMA's own version selects nothing.** SDMA 6's registers are GC's, on GC's bases (`sdma_v6_0_get_reg_offset()`), and its packets are `sdma_v6_0_0_pkt_open.h`'s for 6.0 and 6.1 alike.
  - **No HDP class.** The sequence touches no HDP register: flushes are skipped on an x86-64 APU, and gating stays off.
  - **DCN 3.1.5 and 3.1.6 are not candidates.** They are other APUs' display engines.
  - **Each version list cites the amdgpu function that chooses those files**, so R1's reading selects a layout with no code change. A version outside the lists gives null, and the probe says so.
- **Found on the way:**
  - `regRLC_RLCS_BOOTLOAD_STATUS` is 0x4e82 in the header but 0x4e7e for GC 11.0.1 and 11.0.4, which `gfx_v11_0.c` overrides by version. A generator reading headers alone would have been wrong, and the `offsets FILE suffix=` rule exists for this case.
  - The MEC's type-3 header has no predicate, shader or filter bits, so each engine gets its own `Header`.
  - `v11_sdma_mqd`'s decimal offsets restart at 0 from `reserved_71`, while its hex offsets go on, so the hex is what is checked.
  - git.kernel.org answers 403 to a request without a user agent.
- **Build integration: not generated in the build.** Generating needs the network and 35 MB of inputs, while `Unit` stays offline and takes seconds.
  - **The stamp.** `AmdDefinitions` writes the SHA-256 of the generator's sources, its two lists and every output to `Generated/amd-gen.sha256`. `HostTest` checks it (`stale: …; regenerate with dotnet build -t:AmdDefinitions`), as for Venus.
  - **The inputs.** They are covered through `upstream.txt`, which carries their hashes and is in the stamp.
  - **Checked.** A second run rewrote nothing, and a line appended to `selection.txt` failed `HostTest`.
- **Sizes:**
  - generated source: 11 files, 7,323 lines, 452 KB;
  - the generator: 1,191 lines;
  - `OsNet.Drivers.Amd.dll` grew from 56 KB to 268 KB, of which PM4 is 46 KB, the MQDs 27 KB, SDMA 10 KB and the registers' classes the rest;
  - selected: 184 registers and 68 families, 817 fields, 26 PM4 packets on three engines, 11 SDMA packets, 3 MQDs.
- **Tests** (stock .NET, `dotnet build -t:Unit`):
  - **`AmdDefinitionTests`: the generated values against values read in the files by hand, each cited.**
    - GC and SDMA addresses for both GC versions, including the RLC override, the registers only `gfx_v11_0.c` defines, and SDMA1's offset.
    - MP0's and MP1's base index by version, and an absent base.
    - MMHUB's window, OSSSYS 6.0 against 6.1, and NBIO's `RCC_CONFIG_MEMSIZE` landing on the fixed 0xde3.
    - DCN's families and the gap in its power domains.
    - The SMN address 0x03B10028.
    - The PM4 opcodes, headers and `RELEASE_MEM` against `nvd.h`'s macros, the SDMA packets, and the MQDs' sizes and field offsets.
  - **`AmdGenTests`: the generator on inputs of its own.** The first defining file wins, suffixes select versions, families and absent entries are laid out, the same inputs (and shuffled headers) give the same bytes, and it refuses an unknown name, a field that differs, an unlicensed file and a stray section.
  - **`AmdDiscoveryTests`** resolves through the generated classes.
  - **In the image, `host.amd_definitions`** (`dotnet build -t:Kernel`): the same kind of values under the kernel's JIT, since no QEMU machine has an AMD GPU to bring the probe's code to it. `dotnet build -t:CheckFast` passes.
- **Left for R5's driver part and later:**
  - registers are added to the selection as code needs them;
  - the golden settings' and/or values (Bringup step 35) are still to be taken from `gfx_v11_0.c`'s tables, by the generator rather than by hand;
  - R1's device run picks the versions, and its table becomes test data (S102). Done ("R1 completed", above): every block the driver uses has definitions once MMHUB 3.0.1 was added.

**R5, the driver (build, device; 2026-12-02).** The driver brings the 780M up to the point before the PSP: NBIO, MMHUB's VMID 0 with a flat GART over system memory and the system aperture over the carve-out, allocators for both, and the IH's ring on MSI-X, proven by the display's line interrupt at 60 Hz. It ran on three reloaded boots of this stage's build (two sessions, `reload --trial=600 --no-confirm`, `admin.dll` put first; every trial left to expire), started from the shell, at boot, and stopped by a reload, each time leaving MMHUB exactly as the firmware set it, with the console scanned out throughout. No GC register was read or written, no PSP or SMU message sent, no firmware loaded.

- **Code** (`3-system/common/OsNet.Drivers.Amd`; its six subfolders are full, so the IP blocks join `Ip/`, as R4's display did):
  - `Ip/Device/AmdGpu.cs`: the driver. `AmdGpu.Start(hardware, log)` runs Bringup steps 1–17 in amdgpu's order; `Dispose` stops the IH, unmaps, and puts every register back. `IAmdGpuHardware` is what it needs of the machine (BAR 5, the carve-out mapping, DMA memory, MSI-X entry 0); `PciGpuHardware` gives it from the PCI function, and the unit tests a model.
  - `Ip/Discovery/IpSelection.cs`: one implementation per block and version, as `amdgpu_discovery_set_ip_blocks()`: NBIO 7.7.x `NbioV7_7`, MMHUB 3.0.1 `MmhubV3_0_1`, OSSSYS 6.0.x `IhV6_0`. A version without one refuses the start with the reason (MMHUB 3.3 and OSSSYS 6.1 have generated registers but not ported sequences); GC, MP0, MP1 and DCN are listed with what R5 does with them (nothing, or reads).
  - `Ip/Nbio`, `Ip/Memory` (`MmhubV3_0_1`, `Gart`, `CarveOut`, `SystemMemoryHeap`, `GpuMemory`, `PageTableEntry`), `Ip/Interrupts` (`IhV6_0`, `InterruptDispatcher`, `IvEntry`), `Ip/Display/DisplayLineInterrupt.cs`.
  - `Registers/AmdMmio.cs`: a register by its resolved address, through BAR 5 or, beyond it, through NBIO's `PCIE_INDEX2`/`PCIE_DATA2` as amdgpu's `amdgpu_device_rreg()` does. On the 780M's bases four NBIO registers lie beyond the 512 KiB BAR (`BIF0_PCIE_MST_CTRL_3` at dword `0x44601c6`, `BIF_BX1_INTERRUPT_CNTL` and `_CNTL2`, `GDC0_BIF_IH_DOORBELL_RANGE`); R1's probe had skipped such registers.
  - `Registers/RegisterLog.cs`: GPU-Device-Plan §4.3's exchange log. Each write logs the value found, the value written and the value read back, and stops the bring-up when the bits that must hold do not (`BringUpStoppedException`); each handshake logs its answer, its polls and its time, and stops after 100 ms (amdgpu's `usec_timeout`). The first write to a register keeps the value found; `PutBack` writes them back in reverse order.
  - Host: `AmdGpuService` (`3-system/host/OsNet.Host/graphics`), `gpu amd [status|start|stop|irq [MS]|bench]` (`GpuCommands.Amd.cs`), and `gpu amd status` in the admin service's `/status` (`gpu` lines in `osnet-remote status`).
- **IP selection on the device:** `NBIF 7.7.0: nbio_v7_7`, `MMHUB 3.0.1: mmhub_v3_0_1`, `OSSSYS 6.0.1: ih_v6_0`; GC 11.0.1, MP0 and MP1 13.0.4 untouched; DMU 3.1.4 read.
- **NBIO** (`soc21_common_hw_init()` without ASPM): `BIF0_PCIE_MST_CTRL_3` 0 → `0x38000000` (the read-request size mode and privilege), the HDP flush registers remapped into BAR 5's last page (`0x385c`/`0x3858` → `0x7f000`/`0x7f004`), the doorbell aperture on. **NBIO 7.7.0's strap write is left out:** it clears function 5's `STRAP_PME_SUPPORT` (bit 23 of `RCC_DEV0_EPF5_STRAP4`), a power-management capability of another function of the device, which os.net neither drives nor puts to sleep (Bringup §8 left it to R5).
- **GMC** (`mmhub_v3_0_1_gart_enable()` for VMID 0, every value amdgpu's):
  - **VMID 0 is amdgpu's flat GART** (`PAGE_TABLE_DEPTH` 0): 512 MiB at `0x7fff00000000`–`0x7fff1fffffff`, amdgpu's size and place (just below the 48-bit hole, 4 GiB-aligned), its 1 MiB table in the carve-out, top-down below the firmware's top 2 MiB (offset `0x1fcff000`). Entries: `VALID|SYSTEM|SNOOPED|READABLE|WRITEABLE|EXECUTABLE`, MTYPE UC, as amdgpu's GTT pages; unused entries point at a dummy page with no flags (`amdgpu_gart_unbind()`). Chosen over AM's 4-level table because it is the configuration amdgpu runs on this hub; RADV's 32-bit window in the address space's high half is not covered yet (Tech-Debt S113).
  - **The carve-out needs no entries:** the system aperture covers it untranslated, as before. The firmware had it from `0x8000000000` to `0x200000ffffff` (`HIGH_ADDR` `0x0800003f`); amdgpu narrows it to the frame buffer (`0x002007ff`, AGP off), and the scanout went on through it.
  - **The rest:** L1 TLB `0x501` → `0x1859` (system access mode 3, advanced driver model, MTYPE UC), L2 `0x00080602` → `0x00080e01` (on) with `mmhub_v3_0_1.c`'s defaults (generated), VMID 0 `0x01fffe00` → `0x01fffe01`, the identity aperture off, the 18 invalidation engines opened, faults to the default page (already the firmware's value, `0x3ffffffc`), context 0's fault interrupts. VMIDs 1–15 stay off (§4.4); amdgpu enables them for per-process tables.
  - **The TLB flush's handshake** (engine 17, `gmc_v11_0_flush_gpu_tlb()`): semaphore `1` at once, request `0x00f80001`, acknowledgement `0x00010001` at once, semaphore released.
  - 93 register writes in all, 83 registers to put back; 85 put back on stop (with the line interrupt's two).
- **The IH** (`ih_v6_0_irq_init()`): the ring (256 KiB) and its write pointer in system memory through the GART, `MC_SPACE` 4, snooped, `RPTR_REARM` on, the read pointer through `IH_RB_RPTR` (no doorbell), MSI-X entry 0. As amdgpu with the PSP loading firmware: **its ring is in GTT, not the carve-out** (`amdgpu_ih_ring_init()` with `use_bus_addr` false allocates in `AMDGPU_GEM_DOMAIN_GTT`); Bringup step 15 is corrected. `WPTR_OVERFLOW_CLEAR` reads back 0 (a pulse); `IH_STATUS` `0x000c0847` after enable. `force_update_wptr_for_self_int()` is left out: it concerns ring 1, which an APU does not have.
- **The IH proven: the display's line interrupt** (`gpu amd irq`). amdgpu raises nothing through the IH before firmware runs except the display's interrupts and the hubs' faults; a fault needs a client to make a bad access, and the only client running without firmware is the IH itself, writing its ring. So the source is timing generator 0's vertical interrupt 0 (DC's `vline0`), set to the blank's first line (1478) and acknowledged per entry as DC does: its position and control are the only display registers R5 writes, put back after; R4's flip and VSTARTUP registers are not touched. On the device:
  - 60 in 1 s, 181 in 3 s, 120 in 2 s, 30 in 0.5 s: **one per frame, each an MSI-X delivery and an IH entry (client DCN `0x04`, source `0x1e`), none unhandled, no overflow**; period 16,649 µs (60.06 Hz, R4's figure);
  - handled 4 lines (45 µs) after the line, median; worst 13 lines (146 µs), and 179 lines (2 ms) on the first run of a boot, while the dispatcher's code was being compiled;
  - so the ring's writes and the write-pointer writeback went through VMID 0's page table: **the GART translates**.
- **Leaving as found.** `gpu amd stop`, and the host's stop before a reload with the driver running, put back all 85 registers; R1's probe afterwards reads MMHUB as the firmware left it (aperture to `0x200000ffffff`, `MX_L1_TLB_CNTL` `0x501`, `VM_L2_CNTL` `0x00080602`, `VM_CONTEXT0_CNTL` `0x01fffe00`), the PSP with no ring, and OTG0 running with its frame counter moving. Only MSI-X stays enabled in the function (entries masked), which the nucleus does when it routes an entry. So R5 leaves no "initialised by os.net" state behind (§4.3): a reload or a second start (run once per session) starts from the firmware's state. Started at boot with `Gpu.Amd=start` it came up the same way.
- **GFXOFF: held off by never allowing it.** The graphics core is unpowered until R6 has the PSP stage the RLC's firmware and the SMU's `EnableGfxImu` powers it (Bringup §3); GFXOFF only concerns a powered core. amdgpu sends no `DisallowGfxOff` at init (GFXOFF starts disallowed), and the only message that holds it off belongs after the SMU mailbox's first use, which Bringup places after the PSP. So R5 sends no SMU message and touches no GC register; R6 sends `DisallowGfxOff` only after a reload that might follow an `AllowGfxOff`, which os.net never sends before its power stage.
- **Measurements** (`gpu amd bench`, second session; the first agreed):

  | What | Time |
  |---|---|
  | register read in BAR 5: MMHUB / OSSSYS / NBIO / DCN | 10,797 / 567 / 468 / 767 ns |
  | register read through `PCIE_INDEX2`/`DATA2` (NBIO) | 1,270 ns |
  | TLB flush (engine 17) | median 0.9 µs, p90 13.6 µs (14.2 and 26.9 in the first session) |
  | GART map and unmap, 4 KiB or 2 MiB (two flushes) | 49–55 µs |
  | DMA memory allocated and freed (the nucleus), 4 KiB or 2 MiB | 13,963–13,972 µs |
  | system memory allocated, mapped, unmapped, freed | 14,026–14,054 µs; about 300 B of managed objects each |

  - **MMHUB's registers read 20 times slower than the others** (10.8 µs against 0.5–0.8 µs): every MMHUB read in a hot path costs that, so the TLB flush polls engine 17's registers, which answered faster, and nothing per frame reads MMHUB.
  - **The nucleus's DMA allocation takes 14 ms whatever the size,** with interrupts off: `FrameBitmap.TryAllocateContiguous` scans from frame 0 through every used frame (Tech-Debt R43). The GPU's own map and unmap cost 50 µs. So GPU memory is allocated at setup and pooled, never per frame (GPU-Plan §4.5a), until R43 is fixed.
- **The heaps and their caching (§9), decided for the CPU side:**

  | 16 MiB, best of three | Write | Read | Streaming read |
  |---|---|---|---|
  | carve-out, CPU write-combining, GPU unsnooped through the aperture | 12,217 MiB/s | 126 MiB/s | 7,232–7,290 MiB/s |
  | system memory, CPU write-back, GPU snooped through the GART | 62,427–65,386 MiB/s | 29,602–29,663 MiB/s | 38,113–38,462 MiB/s |

  Two memory types, as amdgpu gives an APU: **device-local, host-visible, host-coherent** in the carve-out (the CPU writes it at 12 GiB/s but reads it at 126 MiB/s, so only what the CPU fills and the GPU reads: images, vertex data, scanout), and **host-visible, host-coherent, host-cached** in system memory, snooped (what the CPU reads back: query results, readbacks, staging). The GPU's side of the choice (the cost of snooping, the carve-out against the GART for the GPU's own reads) needs an engine and is R7's SDMA throughput measurement; R9 reports these two types and revisits the split with R7's numbers.
- **Display and R4:** the console stayed on the monitor's surface throughout (`osnet-remote screen` with the driver running and after it stopped; OTG0's counter moving in every probe). R4's re-run of `gpu flip` with the driver running is owed: `gpu flip` opens the PCI function itself, which a running driver holds (Tech-Debt S112).
- **Tests** (stock .NET, `AmdGpuTests` over `AmdGpuModel`, a model of the 780M on its own discovery table): the bring-up's values and order against amdgpu's (the GART's range and table base, the aperture, the TLB, the L2's defaults, VMID 0, the engines, then the flush; the IH's ring, size, space and flags); no GC register touched, MP0 only read at step 1, no MP1 or display register written, FB location never written, VMIDs 1–15 left; the four NBIO registers through the index pair; every register put back and all DMA memory freed after a stop, and after a flush that never acknowledges (the start stops at `MMVM_INVALIDATE_ENG17_ACK`); the ring drained with entries dispatched and unhandled ones counted, the read pointer given back, an overflow recovered as `ih_v6_0_get_wptr()` does; the line interrupt counted and its registers put back; the carve-out allocator's reservations and top-down allocation; the GART's entries, flushes and unmaps; PTE encoding; `RangeAllocator`'s reservation and aligned allocation from either end. `dotnet build -t:Unit` and `-t:KernelDevice` pass (QEMU has no AMD GPU: `gpu amd status` says so, and nothing is logged).
- **Firmware selection narrowed** (R6's desk part, S108): `AmdFirmwareDevice` is `GC 11.0.1;MP0 13.0.4;SDMA0 6.0.1`, the device's; seven files, 1,121,520 bytes. GC 11.0.4's and MP0 13.0.11's pins stay, unselected. `AmdFirmwareTests` checks the selection against the device's discovery table.
- **Left:** S112 (what has not run: a VM fault, an IH overflow; R4's re-run; the driver not started by default), S113 (VMID 0's range), R43 (the nucleus's DMA allocation), S111 (the carve-out's top, which R5 reserves as R4 found it).

**R8, compiler v1 (build, desk part; 2026-12-02).** Route B as D71 decided it: every census pipeline is compiled at build time by a pinned Mesa's RADV on the amdgpu drm-shim and converted into os.net's own format, which every image carries as `/system/amd-gfx1103.pipelines`. The format, its reader and its producer are built and tested at the desk; nothing has run on the device (Tech-Debt S106), and the device part, the compute shaders checked against the CPU, needs R7.

- **The format** is [GPU-Pipeline-Format.md](GPU-Pipeline-Format.md), version 1.0: one bundle per GPU target, a pipeline found by a key, the SHA-256 of a canonical description of its create-info in Vulkan's own numbering, which the backend builds from an app's create-info and the producer from its list. Per pipeline:
  - each shader's code (uploaded as it is, anywhere 256-byte aligned), wave size, register counts, LDS and scratch sizes, and its user SGPRs as typed slots (descriptor set *n*, push-constant dwords, vertex-buffer table, base vertex, start instance, grid size, ring table, or a constant state word);
  - every register RADV had written when it dispatched or drew, as the SET_*_REG offset and value, each marked static, a shader's code address (low or high part), or runtime (attachments, viewport, scissor, memory the backend allocates);
  - the work packet's initiator (wave64, ordered mode);
  - RADV's descriptor set layouts: offsets, strides, where a combined image sampler keeps its sampler, immutable samplers' hardware descriptors.

  Besides the pipelines, the bundle holds each queue's preamble registers (the compute queue's 20, the graphics queue's 126) and Mesa's names for every register it writes. So R9's backend needs no RADV knowledge, only the ABI the code assumes, which the format document states (§6: the 32-bit window at `0xFFFF8000`, the ring table, the vertex-buffer table, GFX11's descriptor formats).
- **One bundle in `/system`, not resources of the apps.** Apps hand SPIR-V to the portable front end and never know the backend (OS-Plan §3.14, D64), and the UI engine's shaders come from Blazor Native's package; the pipelines are the system's. Every image has it (160 KB, a `SystemFile` item; Limine loads `*.pipelines` modules), so `host.amd_pipelines` reads it under the kernel's JIT on QEMU.
- **Mesa is built, not taken from the host.** `dotnet build -t:AmdMesa` fetches Mesa 26.2.6 (pinned by SHA-256; the version R3 used and AmdGen pins), and builds only RADV and the drm-shim into `build/deps` (meson 1.12.1 and its modules at pinned versions in a virtual environment, from the configured index; libdrm 2.4.133 through Mesa's own hash-pinned wrap): about 30 s on 16 CPUs, 2.5 minutes from nothing with the downloads. The host's `mesa-vulkan-drivers` follows Fedora's updates and has no shim, so pinning it would have meant failing on every update.
  - **By GCC.** RADV built by Clang allocates registers differently in 4 of the 37 shaders (the UI's quad fragment shaders), so the compiler is part of the pin; GCC is what distributions use, and with it the bundle is byte-identical to the one Fedora's own RADV 26.2.6 gives (`AMD_SHADERS_ICD`, Engineering-Notes).
  - **Licences.** Everything that build compiles is MIT but for a few permissive files (BSL-1.0, BSD, CC0-1.0 OR Apache-2.0); meson is Apache-2.0, mako, PyYAML and MarkupSafe MIT or BSD. None reaches the image: only RADV's output does, as data.
- **How the producer gets each part** (`3-system/graphics/tools/AmdShaders`, a worker process under the shim driving RADV through Vortice.Vulkan):
  - **Shaders: `VK_KHR_pipeline_binary`.** Its data is RADV's serialized shader (`radv_shader_binary_legacy`: `ac_shader_config`, `radv_shader_info`, statistics, code), a C struct written as it lies in memory. Its member offsets are not copied by hand: `radv-layout.c` is compiled with the very flags Mesa's build used for `radv_pipeline_cache.c` (from its `compile_commands.json`) and prints them, bit-fields included, so a renamed member fails the compile. Every value read is checked against `VK_KHR_pipeline_executable_properties`' statistics, which do not depend on that layout: VGPRs, code size, LDS, scratch, subgroup size.
  - **User SGPRs: `radv_shader_info`'s locations,** checked against the stream: the capture's push constants are marked values, so each push-constant SGPR must hold its dword's marker. Found on the way: a merged NGG shader's ring table is not a user SGPR but system SGPRs s[0:1], which GFX11 loads from SPI_SHADER_PGM_LO/HI_GS (RADV's preamble writes the table's address there); user SGPR 0 is s8.
  - **Registers: the PM4 RADV emits,** since RADV computes them at bind and draw time from the pipeline and dynamic state (`radv_cmd_buffer.c`), and no API returns them. A command buffer binds the pipeline with its sets, push constants and vertex buffers and dispatches or draws once; `RADV_DEBUG=dumpibs,allbos` prints the submission, of which only the raw dwords are read (Mesa's decoding gives the names), and amd-shaders replays the SET_*_REG packets, following the preamble's call into RADV's init IB, to the state at the work packet. Each pipeline is captured twice with other attachment sizes, viewport, scissor and memory: a register that differs must be one the backend computes (a list of patterns, `Converter.RuntimeName`), or the conversion fails. The code addresses become relocations; their high byte, which RADV sets once in its preamble, is checked against the 32-bit window.
  - **Descriptor layouts: `VK_EXT_descriptor_buffer`** on a second device (`vkGetDescriptorSetLayoutBindingOffsetEXT`, the descriptor sizes, `vkGetDescriptorEXT` for immutable samplers and to find a combined image sampler's sampler). They are not what R3 wrote: RADV places bindings in two passes by alignment (textures' sampler at binding 2 sits at byte 0, the UI's combined image sampler at binding 3 before its buffers), and a combined image sampler's sampler is at byte 48 of its 64. Census §5 is corrected.
- **The pipeline list** is `pipelines.txt`, the census's 21 pipelines in a small language over `GraphicsPipelines.Create`'s defaults; the SPIR-V comes from the very assemblies the image carries (each app's `Shaders` class, the engine's from the package's `BlazorNative.Vulkan.dll`). Whether each line matches what its app creates is checked only on the device, by a key that is found or not (S107).
- **Coverage: all 21 pipelines, 37 shaders,** wave64, none spilling or using scratch, no prologs or epilogs; 116,672 bytes of code, the census's sizes exactly (vector_add 88, text3d 26,540, the UI's quad fragment shaders 15,840–17,696 executable bytes). Compute pipelines write 8 registers besides their user data, graphics pipelines 85–97 static and 40–53 runtime ones. RADV initialises the depth image's HTILE of cubes' pipelines with a dispatch of its own before the draw; its registers are left out. Not covered, and refused if met: scratch, spilling, prologs and epilogs, tessellation and geometry, descriptor types beyond buffers, images and samplers, RADV's meta shaders (R3: the backend's copies and clears are its own).
- **Sizes:** the bundle 162,372 bytes (code 116,672, descriptions, registers and names the rest); the format's reader and writer 1,090 lines of C# in `OsNet.Drivers.Amd/Shaders`; amd-shaders 2,450 lines and `radv-layout.c` 100; a run of `-t:AmdPipelines` 4 s once Mesa is built.
- **Determinism and staleness:** two runs gave the same bytes, as did the host's RADV. The bundle is checked in, since producing it needs the network once and a native build; `amd-pipelines.sha256` stamps it with its producer and list, and `HostTest` fails on any change without regenerating. `HostTest` also builds the apps and runs `amd-shaders check`, which fails when their SPIR-V no longer gives the bundle's keys (a shader edited in a sample or in Blazor Native). Generating in every build was rejected: it needs the network, a Mesa build and Linux's drm-shim, and the image would change with the host's compiler.
- **Tests** (stock .NET, `dotnet build -t:Unit`):
  - `AmdPipelineBundleTests`: keys ignore order and nothing else (a stage without specialization against one with a constant of 0; the depth-stencil state only with a depth format); descriptions survive their canonical bytes; a bundle survives its bytes and writes the same bytes twice; another major version, a bad magic, every truncation and a description that no longer hashes to its key are refused; a newer minor version's additions are skipped. On the image's bundle: the census's counts and executable sizes; vector_add decoded (wave64, its user SGPRs, COMPUTE_NUM_THREAD_X 256, its code ending in `s_endpgm`, its layout); for all 37 shaders, RSRC1's VGPR field and RSRC2's user-SGPR and LDS fields, which RADV computed, agree with what the bundle says of the shader; the textures layout is RADV's.
  - `AmdShadersTests`: the IB dump read and replayed (a call into a nested IB, the last write winning, the preamble's writes told apart), a dump cut short or at the wrong depth refused, RADV's binary through a made-up layout, `pipelines.txt` over SPIR-V from an assembly, meson's quoting.
  - In the image, `host.amd_pipelines`: the bundle read from `/system` under the kernel's JIT, every key verified and found.
- **Left (Tech-Debt):** S105, route A and pipelines outside the list; S106, never run (the device is RADV's `phoenix`: R1 read GC 11.0.1); S107, `pipelines.txt` checked against the apps' create-infos only on the device.

**R6, the firmware (build, desk part; 2026-12-02).** AMD's GPU firmware reaches the device images, pinned and checked, and the driver has a loader that finds, checks and reads it as amdgpu does (§4.2, OS-Plan D70). Nothing was sent to a PSP: the device part waits for R5's driver part and A6's watchdog on the device (Tech-Debt S108).

- **The pin** (`3-system/layer.targets`). linux-firmware tag `20261124`, commit `c46910a4cbd8`, and one `AmdFirmware` item per file with the IP version it serves and its SHA-256. Every file's hash equals Bringup §5's, which were taken from Fedora's package of the same tag. `LICENSE.amdgpu` (under `LICENSES/` in the repository) and `WHENCE` are pinned the same way.
- **The source is linux-firmware's repository, never the development machine's `/lib/firmware`.** The pin is the authority either way, so the host's copy could at best give the same bytes, through a second path that depends on the distribution: its compression (`xz` here, `zstd` elsewhere) and its update cadence. The files are fetched uncompressed from GitLab at the commit, 2.2 MB, once. git.kernel.org's mirror answers 403 to MSBuild's `DownloadFile`.
- **The fetch** is a generic `FetchFiles` target in `common/build/fetch.targets`: MSBuild's `DownloadFile` into `FILE.part`, `VerifyFileHash`, then the move into `build/deps/linux-firmware-<commit>/`. Each file is checked again on every run, so a file damaged in the cache is refused like a wrong download (MSB3952 names the hash found, which is also how a moved pin is recorded). A second run rewrites nothing.
- **The selection** is `AmdFirmwareDevice`, by discovery block and version. It names both candidates until R1 reads the device's versions:

  | Set | Files | Bytes |
  |---|---|---|
  | GC 11.0.1, MP0 13.0.4, SDMA0 6.0.1 | TOC, PFP, ME, MEC, RLC, IMU, SDMA | 1,121,520 |
  | GC 11.0.4, MP0 13.0.11, SDMA0 6.0.1 | the same kinds | 1,123,632 |
  | Both, as carried now | 13 (the shared SDMA file once) | 2,210,592 |

  Carrying both costs 1.1 MB of RAM and of an 82.6 MB device ISO (80.4 MB without firmware), against a stick that boots with no usable firmware when the guess is wrong. R1's answer only removes entries. Not carried: MES, the TA file, DMCUB and VCN, which R6 tries without (Bringup §2.9, §9).
- **The image** (`AmdFirmware`, which `DeviceIso` runs). The device ISOs carry one ustar archive, `/system/amdgpu-firmware.tar` (2,232,320 bytes), laid out as linux-firmware is:
  - `amdgpu/*.bin`;
  - `LICENSE.amdgpu`, as the licence asks;
  - `WHENCE`, holding linux-firmware's amdgpu entry reduced to the files carried, under a line naming the tag and commit. The excerpt task (`common/build/tasks/WhenceExcerpt.cs`) fails when a file is missing from the entry, since the entry's licence covers only what it lists;
  - `SHA256SUMS`, written from the pins.

  The files are staged in `build/firmware/`, each rewritten only when it changes. GNU `tar` (already a build prerequisite) archives them with sorted names and zeroed owners and times, so the same files give the same archive (checked: rebuilt from scratch, the same SHA-256). The run, test and system ISOs carry none. `dotnet build -t:DeviceReloadImage` writes `build/reload/device`, the device ISO's default entry as a reload image, firmware included.
- **Why an archive: Limine's memory map.** The first build carried the files as `/system/firmware/…`, 16 boot modules (with nested ramdisk directories to hold them). The device suites then never started. Booted on the serial machine, Limine stopped at the 14th of them with `PANIC: Memory map exhausted` (`pmm_new_entry()` from `pmm_free()` in `fclose()`, while loading modules). The same ISO without them passed (168 tests). Every ramdisk file is a module, the images have 224, and each module splits Limine's memory map, so there is room for about 13 more. One archive is one module, and the nested-directory support was taken out again. The headroom is Tech-Debt B20.
- **The loader** (`OsNet.Drivers.Amd/Firmware`, namespace `OsNet.Drivers.Amd.Firmware`).
  - `FirmwareNames` names a file from a kind and an IP version, as `amdgpu_ucode_ip_version_decode()` does (`gc_11_0_1_pfp.bin`, `psp_13_0_4_toc.bin`, `sdma_6_0_1.bin`), and back.
  - `UstarArchive` reads the archive's files as slices of its bytes: ustar headers with their checksums, files and directories only. System.Formats.Tar is not in the image's framework, and this is all of the format that is used.
  - `FirmwareStore` opens `/system/amdgpu-firmware.tar`, reads its `SHA256SUMS`, and loads only a file the manifest lists, with those bytes. The second check, after the build's, catches a damaged stick or a reload image assembled by hand before anything reaches the platform's PSP (§6).
  - `FirmwareImage` reads the container header and finds the images as `amdgpu_ucode_init_single_fw()` finds them under PSP loading. CP PFP, ME and MEC are v1.0 (F32), and a v2.0 (RS64) header is refused. The MEC's image ends before its jump table, which is a region of its own. The RLC is v2.0–2.3, each minor version adding what amdgpu adds when its size is non-zero, RLC G always. The IMU's data follows its instructions. SDMA v2.0 has a context and a control thread. The TOC's payload is what `LOAD_TOC` sends. Each region carries amdgpu's `UcodeId` and the PSP's `GFX_FW_TYPE`.
  - Checked beyond amdgpu, which checks only `size_bytes`: the header version is one this reads, the header is at least its struct's size, and every image lies inside the file after the header.
  - `GpuFirmware` loads the set for a discovery table's GC, MP0 and SDMA0 versions. `LoadOrder` gives every `LOAD_IP_FW` in `psp_load_non_psp_fw()`'s order: SDMA's two threads, PFP, ME, MEC, IMU I and D, the RLC's images, RLC G last. The MEC's jump table is left out, as the autoload takes it (`fw_load_skip_check()`).
  - `gpu firmware` in the shell checks and reads every file the archive's manifest lists, and prints each one's images.
  - **Hand-ported headers, not generated.** AmdGen generates what is large and changes per IP version: thousands of registers, packets, MQDs. The container headers are nine fixed structs, about 70 fields, nesting their predecessor first; a new layout comes as a new header version, not as a change to one. A C-struct parser for nesting and 16-bit fields would be larger than the structs, so they follow R2's rule for "real C types" (Bringup §6), as discovery's do. They are ported from `amdgpu_ucode.h` with C's field names, the UcodeId and PSP type values from `amdgpu_ucode.h` and `psp_gfx_if.h` (Linux v7.3, MIT; THIRD_PARTY_NOTICES). Each struct's size is tested against the C's, and against the real files' `header_size_bytes`.
- **What the real files show** (read by the tests from `build/amdgpu-firmware.tar`, headers only):
  - every header's size equals its struct's, except the TOCs', 68 bytes under a v1.0 version (psp v1.1's size); amdgpu reads only the common part and `sos.fw_version` there;
  - the RLC files are v2.3 with an empty save/restore control list and an empty RLC V, which leaves six RLC images;
  - so each set makes 13 `LOAD_IP_FW` commands, about 1.07 MiB of images, plus the 2,304-byte TOC;
  - the common header's `crc32` is not a zlib CRC-32 of the payload in any of the 13 files, and amdgpu never checks it; the SHA-256 is the check.
- **LICENSE.amdgpu** forbids reverse engineering, decompilation and disassembly and allows unmodified binary redistribution. Nothing past the container headers is read; the files are never modified, and never committed, not even as test data.
- **Tests:**
  - Stock .NET (`AmdFirmwareTests`, 15 tests):
    - the structs' sizes against the C's;
    - names both ways;
    - each kind's regions on headers built in the test: the MEC's split, the RLC by minor version, an RS64 image refused;
    - truncated files, regions past the end and short headers refused;
    - archives written by .NET's `TarWriter`: the store refusing a changed byte, a file the manifest lacks, a file the archive lacks and an archive without a manifest; a header with a wrong checksum and an archive cut short refused;
    - the set's load order;
    - the pins in `layer.targets` named as amdgpu requests them, five files for each GC version, every selected version covered;
    - the archive GNU `tar` wrote, when a device image has been built: each file's header version and size, 13 loads per set with RLC G last, the licence and WHENCE inside.
  - Device-like tier (`dotnet build -t:KernelDevice`): its remote check runs `osnet-remote exec "gpu firmware"` on the device ISO, where the loader reads every file under the kernel's JIT: `gpu: firmware: 13 files, 2210592 bytes, each as its manifest says`. The tier passes, the device suites included (they are what Limine's panic stopped). The run, test and system ISOs have no `.tar` module.
- **Left** (Tech-Debt S108): R1 narrows `AmdFirmwareDevice`; R6's device part sends the TOC and the images to the PSP from a reload of `build/reload/device`, which has not been reloaded anywhere yet. Tech-Debt B20: the images' room for more boot modules.

**R6, the engines (build, desk part; 2026-12-02).** The driver's code for R6's device part is written and tested at the desk: the PSP loads the firmware, the SMU powers the graphics core, the RLC, CP and SDMA run with no queue, and stopping leaves the GPU for the next boot. `gpu amd start --engines` runs it (off by default), and `gpu amd dry-run` walks the same code against the driver's model of the 780M. **Nothing ran on the device:** the device run waits for Remote-Diagnostics-Plan A9 to show the FCH watchdog bringing a hung machine back (§4.3), and Tech-Debt S114 holds its checklist.

- **Code** (`3-system/common/OsNet.Drivers.Amd`):
  - `Firmware/PspV13_0_4.cs` and `PspInterface.cs`: the PSP (Bringup steps 18-25); `Firmware/SmuV13_0_4.cs`: the SMU's mailbox (steps 28-31, §3, §4);
  - `Ip/Gfx/GfxV11_0.cs`, `SdmaV6_0.cs`: the graphics core and SDMA (steps 33-38, 41); `Ip/Memory/GfxhubV3_0.cs`: the GC hub (step 34);
  - `Ip/Device/AmdEngines.cs`: the sequence, the stop, the hand-off (`GpuHandOff`), the TMR's placement and amdgpu's timeouts; `AmdGpu.Start(hardware, log, options)` runs it after R5's part when `AmdGpuOptions.Engines` is set;
  - `Ip/Device/SimulatedGpu.cs`, `SimulatedGpu.Platform.cs`: the model (below), which the unit tests' `AmdGpuModel` now extends;
  - NBIO's code moved from `Ip/Nbio` to `Ip/Device` (a renames-only commit) to give `Ip/` the slot `Ip/Gfx` takes, and the device's discovery table into `Ip/Discovery`, which the driver embeds for its model.
- **Generated, not typed** (AmdGen, §4.1). A new `golden` directive emits `gfx_v11_0.c`'s `soc15_reg_golden` tables as methods over `GcRegisters` (`GcGoldenSettings`), applied as `soc15_program_register_sequence()` does (`GoldenSetting.Apply`), so no and/or mask is copied by hand. Five more files are pinned for constants: the PSP's buffer sizes and mailbox bits (`amdgpu_psp.h`, `psp_gfx_if.h`), the PMFW's messages and answers (`smu_v13_0_4_ppsmc.h`), its interface version and the metrics table's ID (`smu13_driver_if_v13_0_4.h`), and the GC hub's L2 defaults (`gc_11_0_0_default.h`); all MIT, none GPL. The PSP's command IDs, its 1,024-byte command buffer and 64-byte ring frame, and the two temperatures' offsets in `SmuMetrics_t` are C enums and types, ported by hand (Bringup §6) and tested against the headers' own offsets.
- **The PSP's buffers, placed as amdgpu places them on an APU.** `amdgpu_bo_create_kernel()` asks for VRAM or GTT for the ring, the fence and the command buffer, and `amdgpu_bo_placement_from_domain()` tries VRAM first, so they land in the carve-out; the 1 MiB private buffer and the firmware images are GTT on bare metal (`psp_sw_init()`, `amdgpu_ucode_create_bo()`), system memory through the GART, the private buffer 1 MiB-aligned in the GPU's address space as amdgpu aligns it. Bringup step 18 had recommended the carve-out for all of them; os.net follows amdgpu instead, because that is the placement this PSP is known to work with and R5 proved the GART on the device. The images sit page-aligned in one block, as `amdgpu_ucode_init_bo()` lays them out, and stay until the stop.
- **The PSP's protocol** (`psp_v13_0_4_ring_create()`, `psp_ring_cmd_submit()`, `psp_cmd_submit_buf()`): the mailbox ready (`C2PMSG_64`, response bit with status 0), the ring's address and size in `C2PMSG_69/70/71`, `0x20000` to `C2PMSG_64`, amdgpu's 20 ms settle, the response awaited; each command in the zeroed buffer (its `buf_size` and `buf_version` left 0, as amdgpu leaves them), a frame at the write pointer the mailbox holds, the new pointer in dwords to `C2PMSG_67`, the fence polled for 2 s (`psp_timeout`). **A non-zero response status stops the start,** where amdgpu only warns ("some version of PSP FW doesn't write 0 to that field"); the device run says whether this PSP is one of those. Only `LOAD_TOC`, `SETUP_TMR`, `LOAD_IP_FW`, `AUTOLOAD_RLC` and `DESTROY_TMR` can be built (`PspCommand`), and ring creation and `DESTROY_RINGS` through the mailbox (§8's closed list).
- **The TMR:** `LOAD_TOC`'s answer, rounded up to 1 MiB (`PSP_TMR_ALIGNMENT`) and naturally aligned when that is a power of two, as the hardware prefers (`psp_tmr_init()`); an answer of 0, not in 4 KiB pages or above 64 MiB stops the start. It comes from the carve-out's allocator, top-down: a 4 MiB TMR lands at carve-out `0x1f800000`, R4's suggestion, below R5's GART table and the firmware's top 2 MiB, at the same place every start, so a TMR a failed stop left registered overlaps only the next start's own. The CPU never touches it. `SETUP_TMR` passes its GPU address, size, `virt_phy_addr` and its physical address (`FB_OFFSET` based, `psp_prep_tmr_cmd_buf()`).
- **The loads:** `GpuFirmware.LoadOrder`, which is `psp_load_non_psp_fw()`'s: SDMA's two threads, PFP, ME, MEC (its jump table left to the autoload), IMU I and D, the RLC's images with RLC G last, then `AUTOLOAD_RLC`. The start refuses an order that does not end with RLC G. With the device's files that is 13 `LOAD_IP_FW` (R6's desk part).
- **The SMU** (`smu_cmn.c` `smu_msg_v1_send_msg()` on `smu_v13_0_4_ppt.c`'s `C2PMSG_66/82/90`): the previous answer awaited, the response cleared, argument and message written, the answer awaited for 2 s (`usec_timeout` times 20); 1 is OK and anything else stops the start with its name (`0xFF` failed, `0xFE` unknown, `0xFD` prerequisite, `0xFC` busy). amdgpu skips the first message's wait for the previous answer; os.net always waits, since R1 read the response as 1 with no message since power-on. The sequence is `smu_hw_init()`'s for an APU: the PMFW's flags through NBIO's index pair (`smu_v13_0_check_fw_status()`), `GetDriverIfVersion` and `GetPmfwVersion` (logged; amdgpu compares neither), `EnableGfxImu` with `ENABLE_IMU_ARG_GFXOFF_ENABLE`, and the driver table's address (`SetDriverDramAddrHigh/Low`, a carve-out page, as amdgpu's VRAM table). The temperatures for `gpu amd status` and the admin service come from `TransferTableSmu2Dram` of `TABLE_SMU_METRICS`, at most once a second, and only while the PMFW's interface is amdgpu's 8, whose `SmuMetrics_t` the offsets are from. `GfxDeviceDriverReset` (2) and `DisallowGfxOff` are the re-initialisation's. Never sent: `PrepareMp1ForUnload`, `AllowGfxOff`, `AllowZstates`, clocks, limits, VCN, JPEG, ISP.
- **The graphics core, in `gfx_v11_0_hw_init()`'s order, up to the CP with no queue:** the RLC's autoload awaited (`CP_STAT` 0 and `BOOTLOAD_COMPLETE`, the first GC access, 2 s: amdgpu counts 100,000 polls, not time, and R5 measured register reads of 0.5 to 10.8 µs); `GB_ADDR_CONFIG` non-zero; the GC hub's VMID 0 over the same GART table, system aperture, default and dummy pages as MMHUB's (`gfxhub_v3_0_gart_enable()`, then `set_fault_enable_default(true)` with `CP_DEBUG`'s halt-on-fault off), and its TLB flush on engine 17 without the semaphore, which amdgpu takes on MMHUB only; the golden settings of 11.0.1 then 11.0; `GRBM_CNTL`'s read timeout and VMID 0's `SH_MEM_CONFIG`; the RLC's save/restore machine; MEC's first micro engine unhalted, then ME and PFP, as amdgpu's asynchronous-ring path does before any queue is mapped (`gfx_v11_0_cp_resume()`), and `CP_STAT` awaited at 0. SDMA's engine is unhalted (`sdma_v6_0_enable(true)`). From then on every GART change flushes both hubs, as `amdgpu_gart_invalidate_tlb()` does.
  - **Left to the queues that use them (R7, R10), each unneeded by a CP with no queue** (Tech-Debt S115): the CP's doorbell ranges; the RLC's clear-state buffer, which a graphics ring's `CLEAR_STATE` and the RLC's power-gating restore read (gating stays off, Bringup §3); `gfx_v11_0_constants_init()`'s render-backend and CU reads, `DB_RING_CONTROL`, and the compute and GDS VMIDs 8-15; the GC hub's VMIDs 1-15 and its context 0 fault interrupt, which needs the GC's fault source in the IH; SDMA's context-empty interrupt, which its ring preemption uses. MEC's second micro engine stays halted, as amdgpu leaves it when MES owns it: os.net binds kernel queues on the first, with no KIQ (Bringup step 39).
- **The success test:** `RLC_RLCS_BOOTLOAD_STATUS.BOOTLOAD_COMPLETE`, `CP_ME_CNTL`'s ME and PFP and `CP_MEC_CNTL`'s first engine unhalted, `CP_STAT` 0 and `GRBM_STATUS.GUI_ACTIVE` 0, and every SDMA engine unhalted with `SDMA0_STATUS_REG.IDLE`; then the temperatures. `gpu amd status` shows the same registers, the PSP's command count, the TMR, the PMFW's version and the temperatures.
- **The stop, in `amdgpu_device_ip_suspend()`'s order:** SDMA halted (`sdma_v6_0_hw_fini()`), the CP halted (`gfx_v11_0_cp_enable(false)`, `CP_STAT` awaited), nothing to the SMU, `DESTROY_TMR`, `DESTROY_RINGS`; then the engines' memory freed and R5's stop, which puts every register back, the GC hub's and the golden settings among them, and MMHUB's last, so the scanout keeps reading through the firmware's aperture. A failed step is logged and the next one still runs; an engine that did not halt keeps its system memory mapped and allocated, and a TMR that was not destroyed stays out of the allocator. **What it leaves:** the graphics core powered with its RLC running, as amdgpu leaves an APU with an IMU (`smu_disable_dpms()` stops the RLC on other GC 9.4.2+ parts only), the CP and SDMA halted, no TMR, no ring. **A deviation from amdgpu:** its suspend also sends `PrepareMp1ForUnload` (`smu_v13_0_4_system_features_control(false)`; Bringup §4 is corrected, and §4's "PSP sends `DESTROY_TMR`" is amdgpu's shutdown, not its reset). os.net does not, by Bringup §8: the firmware's display is the only local view. Whether a later start then works on the running RLC is the device run's question; the re-initialisation below does not rely on it.
- **A GPU an earlier instance used (§4.3's marker):** before the shell's `reload` prepares the image, the host asks its reload participants (`IReloadParticipant`, `3-system/host/OsNet.Host/core/ReloadParticipants.cs`: each stops its device and returns words for the new command line, in a set order, and one that throws is logged and does not block the reload); the AMD driver is the first. It stops and adds `Gpu.Amd.Previous=stopped` or `=unclean` to the new boot's command line, so the word says what the stop actually left; a boot that gets one and does not start the engines hands it on. The PSP's `C2PMSG_71` backs it up: a registered ring is a start or a stop that did not finish (tinygrad AM's test). A start with either: `DESTROY_RINGS` if a ring shows, `GfxDeviceDriverReset` (mode 2), the whole sequence, and `DisallowGfxOff` once the RLC has booted, before any other GC access (Bringup §3). Found while porting: amdgpu's own reset of an APU with an IMU skips the PSP's suspend and resume, keeping the ring and the TMR, so that the PMFW has the PSP reload the RLC from the TMR (`amdgpu_device_ip_suspend_phase2()`); a new instance has neither the old ring's memory nor its state, so it starts over, and whether that works after mode 2 is the device run's (§9 already asks `SETUP_TMR` after a crash).
- **The model and the dry run.** `SimulatedGpu` answers as amdgpu's code expects, not as recorded, so it shows the sequence and its handling of answers, not the device's behaviour: `MM_INDEX`/`MM_DATA` over the 780M's table, NBIO's index pair, both hubs' flushes; a PSP that reads each frame, command and image through the carve-out or the GART table the driver wrote, answers `LOAD_TOC` with 4 MiB and refuses what amdgpu would never send (a load before the TMR, `AUTOLOAD_RLC` before RLC G); a PMFW that powers the core on `EnableGfxImu` and boots the RLC only after the autoload; a graphics core whose CP and SDMA start halted. Where amdgpu's source does not say (whether `DESTROY_RINGS` clears `C2PMSG_71`, the TOC's answer, the PMFW's version), the choice is a property. Faults are injected by name: a PSP command's status or missing fence, a silent mailbox, an SMU answer or silence, an autoload that never completes, a CP that never idles. `gpu amd dry-run [--engines] [--fail=psp:LoadToc|smu:EnableGfxImu|autoload|cp]` runs the driver against it with the image's firmware, on a 32 MiB carve-out, and prints the exchange log and a verdict; the unit tests write the same log to `build/amd-dry-run.log` for a desk check. With the device's firmware: 13 images of 1,132 KiB in system memory (SDMA 17,408 and 16,896 bytes, PFP and ME 263,168, MEC 267,008, IMU 66,048 twice, the RLC's six from 2,560 to 66,048), 216 register writes and 166 registers to put back (R5's alone: 93 and 83 on the device), 16 PSP commands and `DESTROY_TMR`, two mailbox commands, 6 SMU messages, the TMR at carve-out `0x1f800000`. In the device-like tier the same run under the kernel's JIT answered `gpu: amd dry-run: engines running; 17 PSP commands, 7 SMU messages; stopped, leaving EnginesStopped, 0 DMA blocks held; no protocol error` (the seventh message is the status page's temperatures). Its first run there found that a model handing out native pointers as physical addresses breaks in the kernel's upper half (`0xffffffff…` is no 48-bit page address); the model's DMA blocks now get made-up physical addresses from 64 GiB.
- **Tests** (stock .NET, `AmdEnginesTests` over `AmdGpuModel`): the PSP's commands and the images in `GpuFirmware`'s order, RLC G then `AUTOLOAD_RLC`; the SMU's messages and arguments; no GC access before `EnableGfxImu`; the buffers' placement and the TMR's; the GC hub on MMHUB's table, the golden values, `SH_MEM_CONFIG`, the CP and SDMA unhalted, in amdgpu's order; the stop's halts, `DESTROY_TMR` and `DESTROY_RINGS`, every register put back and all memory freed; the first unexpected answer stopping the start for each injected fault (four PSP statuses, a missing fence, a silent ring creation, two SMU refusals, a silent message, an autoload that never completes), with the stop still complete; a CP that never idles leaving the GPU `Unclean` with its memory kept; the second start after an earlier one resetting first; a fresh GPU not reset; only the closed lists ever sent; no firmware, no start; the hand-off word; the TMR's arithmetic; the interfaces' offsets; the golden arithmetic; the log in Bringup's order. The device-like tier (`dotnet build -t:KernelDevice`) runs `gpu amd dry-run --engines` through `osnet-remote` on the device ISO, under the kernel's JIT with the image's real firmware.
- **Left** (Tech-Debt): S114, never run, with the device run's checklist; S115, what R7 and R10 add to the engines; S116, the marker's and the model's limits; S108 now points at S114.

**System memory as one pinned block (OS-Plan D72; build, device; 2026-12-02).** The user replaced R5's per-allocation DMA memory and GART updates with one pinned GC array the driver owns (§3.5). It ran on a reloaded boot of this change's build (`reload --trial=600 --no-confirm`, `admin.dll` put first, the trial left to expire): started twice from the shell, the line interrupt proving the GART, `gpu amd bench`, stopped twice, R1's probe after.

- **Why the GC heap holds still under a device** (verified in the source): the heap is every frame left at boot, mapped once into the lower half with 2 MiB pages where the frames allow (`GcHeap.Initialize`) and handed to the GC as large pages, committed once and never decommitted (`osnet_gc_os.cpp`: `VirtualCommit` and `VirtualReserveAndCommitLargePages` return the premapped range, `VirtualDecommit` only zeroes bookkeeping, `VirtualReset` and `VirtualRelease` do nothing). The one path that unmaps kernel memory is `KernelAddressSpace.Decommit` (the native heap's trim, the type heap's chunks, stacks, `munmap`), none of whose callers reaches the heap; it now panics if one ever does. Context unloading frees code, type and native memory, never heap pages. A pinned object never moves, compacting or not. So a pinned array keeps its frames for its whole life.
- **The capability:** `OsNetCap_PhysicalRuns(address, bytes, runs, capacity)`, the frames behind a kernel mapping as (physical, length) runs, adjacent pages merged; refused (-1) when a page is unmapped or is not usable RAM (a BAR, the kernel image). The walk is `PhysicalRuns.Collect` over any page translation, unit-tested on stock .NET; the image test `caps.physical_runs` checks a pinned 3 MiB array's runs against the page tables, the same bytes through the direct map, and the runs after a collection. Drivers call it as `PhysicalRuns.Of` (`OsNet.Drivers.Hardware`). The nucleus learns nothing about GPUs.
- **The heap** (`Ip/Memory/SystemMemoryHeap.cs`): 512 MiB by default (`SystemMemoryHeap.DefaultBytes`), the GART's size, so the block fills VMID 0's translated range, which nothing else uses: 2% of the device's 23 GiB, 3.6% of its GC heap; `Gpu.Amd.SystemMemoryMiB=N` on the command line sets it, up to the GART. Page-aligned inside the array, its frames found once, written into the GART at its start with one flush, sub-allocated by `RangeAllocator` (alignment up to 2 MiB, the block's GPU alignment); a freed range is zeroed. Its last page is the dummy page (amdgpu's `dummy_page_addr`), which unused GART entries and the IH name. An allocation is a `GpuMemory` as before, whose `Memory` is a slice of the array, with its GPU address and a stable pointer (`At`, for `vkMapMemory`); the carve-out's allocations have the same `Memory`, over the write-combining mapping.
- **Leaving, in one order** (`AmdGpu.Dispose`, the heap's one owner; the order is in `SystemMemoryHeap`'s doc comment): the engines stopped and their allocations freed, the IH off, its ring and writeback freed, the block unmapped (its entries back to the dummy page, one flush, while the hub is on), every register put back, and only then the array released. If an allocation is still live (an engine that did not halt), the unmap did not finish, or the registers were not all put back, the block goes to the hardware's keep-forever list instead, never back to the GC. R6's allocations (the PSP's private buffer, the firmware images) come from the block unchanged in their code; R6's "engine did not halt" path now keeps the block.
- **On the device:**
  - First start: 512 MiB pinned in 84.2 ms in 3 physical runs, mapped in 9.9 ms with one flush (both mostly the first run's compilation); the second start in the same boot: 1.0 ms, one run, mapped in 0.5 ms. `gpu amd bench` found all 131,072 GART entries naming the block's frames.
  - **The IH writes through the GART into the pinned block:** `gpu amd irq` counted 60 line interrupts in 1 s, 181 in 3 s and 30 in 0.5 s, each an MSI-X delivery and an IH entry in the ring at GPU `0x7fff00000000`, none unhandled, no overflow, 60.06 Hz; handled 4 lines (45 µs) late, median, as in R5.
  - An allocation and free: 0.3 µs for 4 KiB, 28.0 µs for 2 MiB (the zeroing), against R5's 14,026–14,054 µs; about 145 B of managed objects each. The CPU's bandwidth to the block is R5's system memory's: write 50,826 MiB/s, read 28,959 MiB/s, streaming read 37,218 MiB/s (16 MiB, best of three); the carve-out's read is still 126 MiB/s, streaming 7,100.
  - `gpu amd stop` put all 85 registers back and released the block (no "kept" line, no error in the log); R1's probe afterwards read MMHUB as the firmware left it (`MX_L1_TLB_CNTL` `0x501`, `VM_L2_CNTL` `0x00080602`, `VM_CONTEXT0_CNTL` `0x01fffe00`, aperture to `0x200000ffffff`), the PSP with no ring, OTG0 scanning out.
- **Removed:** `IDmaAllocator`, `DmaPages`, `NucleusDma` and `IAmdGpuHardware.Dma`; the dummy page's own DMA allocation; `SystemMemoryHeap`'s per-allocation path, and `Gart.Map` gained a run-list form. `DmaBuffer` and `OsNetCap_DmaAllocate` stay for virtio, xHCI and the RTL8125. Tech-Debt R43 no longer touches the GPU.
- **Tests:** `TheSystemMemoryBlockIsMappedOnceAndSubAllocated` (the model gives the block 64 KiB runs in reverse order, so the GART is shown to follow the runs: entries against `PhysicalAt`, one flush, aligned and zeroed allocations, the array's own memory, unmap refused while one is live, release refused before the registers are put back); R5's and R6's tests on a 16 MiB block, counting blocks kept (none after a clean stop, one after an engine that does not halt); the carve-out's `Memory`. `dotnet build -t:Unit`, `-t:Check` and `-t:KernelDevice` pass.

# Hardware plan: the first real machine

os.net has only ever booted in QEMU (Tech-Debt T23). This plan brings it up on one real machine, a mini PC with an AMD Ryzen 7 255, and then supports that machine completely, device by device.

**The order is set by what makes the next step easier:**

1. **The basics (H0–H5).** The machine boots os.net from a USB stick with no disk, takes typing at its local shell from its USB keyboard, gets an address on Ethernet by DHCP, runs an ASP.NET app, and serves an admin page that a browser on the development machine opens for runtime diagnostics.
2. **A development loop on the device (H6).** New images boot over the network, and the test suites run there unattended.
3. **The machine as a workstation (H7–H9).** Storage, the platform's power and time services, and graphics.
4. **The rest of the machine (H10–H12).** Audio, wireless, and the remaining devices; each is either supported or recorded as not supported.

The user set this order on 2026-12-01, after H1's first run on the device: the keyboard first (USB input, H2), then Ethernet (H3), then ASP.NET on the device (H4), then the admin page (H5).

**Related documents:**

- [OS-Plan.md](OS-Plan.md) §6 "Later" names real hardware as the step before GPU-Plan's hardware track.
- The admin page and everything behind it is a plan of its own, [Remote-Diagnostics-Plan.md](Remote-Diagnostics-Plan.md). Here it is two stages: H5 (its A1–A2) and H6 (its A3–A5).
- Graphics on the device is [GPU-Plan.md](../3-system/graphics/GPU-Plan.md)'s hardware track (H9).
- USB input feeds [Input-Plan.md](../3-system/input/Input-Plan.md)'s input service (H2).

## 1. Starting point

### 1.1 The device

Read on 2026-12-01 under the Windows 11 already installed on it (H0 result, §9). Values marked "Linux" are still owed by a Linux live USB (H0).

| | |
|---|---|
| Machine | Generic mini PC: AMI UEFI firmware (BIOS `HPTP3…`, 2026-07), no CSM in use; Secure Boot off; BitLocker off |
| CPU | Ryzen 7 255 (Zen 4, Hawk Point): 8 cores, 16 threads; AVX-512 |
| Memory | 24 GiB LPDDR5X-6400, soldered (4 × 6 GiB channels); 23.3 GiB visible to Windows; 512 MiB carved out for the iGPU |
| Firmware ACPI | FADT: not hardware-reduced, low-power S0 idle (no S3); IAPC_BOOT_ARCH says an 8042 exists, but the namespace declares none (no `PNP0303`/`PNP0F13`); reset register is I/O port `0xB2`, value `0xBE` (an SMI request to firmware, not `0xCF9`); 32-bit PM timer at port `0x808`; SCI 9 |
| | MADT: 16 enabled local xAPIC entries, no x2APIC entries, highest APIC ID 15; **two I/O APICs**; PCAT_COMPAT set |
| | MCFG: one segment, buses 0–255, ECAM at `0xe0000000`; HPET at `0xfed00000`; IVRS present (AMD IOMMU); 23 SSDTs; CRAT, CDIT, VFCT (the GPU's video BIOS image), TPM2 |
| Legacy devices | PIT, HPET and CMOS RTC declared; **no UART** and no i8042 declared |
| Ethernet | Realtek RTL8125 (`10ec:8125` rev 05, 2.5 GbE), MSI-X with 32 vectors |
| Storage | One NVMe SSD, Realtek RTS5765 controller (`10ec:5765`), 1 TB, MSI-X with 9 vectors. GPT: ESP (100 MB), MSR, Windows C: (952 GB, 896 GB free), recovery |
| USB | Four xHCI controllers (`1022:15b9`, `15ba`, `15c0`, `15c1`), each MSI-X with 1 vector; a USB4 host router (`1022:1668`) |
| Input in use | Two Logitech receivers (`046d:c548`, `046d:c545`) behind USB hubs (Genesys `05e3:0610`/`0626`, `214b:7250`) |
| GPU | Radeon 780M (`1002:1900` rev `BA`, video BIOS `113-PHXGENERIC`). Read by os.net's `gpu probe` (GPU-Device-Plan R1, 2026-12-02): BAR 0 256 MiB (64-bit, prefetchable, not resizable), BAR 2 2 MiB, BAR 4 I/O, BAR 5 512 KiB; MSI with 4 vectors and MSI-X with 4 (table in BAR 5), both off at boot; the 512 MiB carve-out at physical `0x640000000`, the top of DRAM, in a reserved entry of the memory map, with BAR 0 mapping its first half, at GPU address `0x8000000000` (MMHUB's `FB_LOCATION`); the PMFW up, the PSP's secure OS alive with no ring, no SMU message since power-on. IP versions, from the discovery table read through `MM_INDEX`/`MM_DATA` (it reads as all-ones through the CPU, and BAR 0 does not reach it): GC 11.0.1 (gfx1103, 6 WGPs), SDMA 6.0.1, MMHUB 3.0.1, NBIO 7.7.0, OSSSYS 6.0.1, HDP 5.2.1, MP0 and MP1 13.0.4, SMUIO 13.0.7, DCN 3.1.4, VCN 4.0.2, nothing harvested (GPU-Device-Plan §1.1, §10; the table is `3-system/common/OsNet.Drivers.Amd/Ip/Discovery/780m-ip-discovery.bin`). Firmware display mode 2560×1440 at 60 Hz: DCN pipe 0 scans out the carve-out's offset 0, linear ARGB8888, on timing generator 0 (2720×1481 total, 59.951 Hz by the monitor's timing), and keeps doing so across a reload |
| Monitor | HP 27xq (2560 × 1440 up to 144 Hz) on HDMI: DCN's DIG B in HDMI (TMDS) mode, fed by timing generator 0 (`gpu amd status`'s `output:` line). What its EDID says through the firmware (GPU-Device-Plan R12's follow-up, 2026-12-03): 597 × 336 mm (27 inches), 109 dpi; one detailed timing, 2560 × 1440 at 241.5 MHz (CVT reduced blanking, 2720 × 1481 total) = 59.951 Hz, the preferred mode, which the firmware lights and os.net keeps (no mode set); eight standard timings, all at 60 Hz (1920 × 1080 to 1280 × 720); range limits 48–144 Hz vertical, 30–223 kHz horizontal, pixel clock up to 600 MHz. Its 144 Hz timing is not among them: the base block announces one extension block, where such modes live, and only the 128-byte base block reaches os.net, since Limine 12.11.1 copies just that from UEFI's EDID protocol (`common/drivers/edid.c`, Tech-Debt S133). Blazor Native's density rule gives ratio 1; the system's default scale is 200 % (the user's choice) |
| Other | Wi-Fi 6 RTL8852BE (`10ec:b852`, MSI only); two HD Audio controllers (`1002:1640` for display audio, `1022:15e3`); AMD Sensor Fusion Hub (`1022:164a`) |

### 1.2 What os.net assumes today

Verified in the source against this device's facts, before H1. H1 changed the first three (§9).

- **PS/2.**
  - `1-boot/devices/legacy/Ps2Keyboard.cs` (`Initialize`) flushes the controller in a loop that ends only when the status port stops reporting output.
  - With no controller, port `0x64` most likely reads `0xFF`, so boot would hang there (Tech-Debt S83). The device-like machine hung there (§9, H1).
  - Its other waits are bounded.
- **Serial.**
  - `1-boot/devices/legacy/Serial16550.cs` assumes COM1 and is never probed.
  - Without a UART its writes go nowhere and its waits pass, so the log is lost but nothing hangs.
- **Machine control** (`1-boot/devices/capabilities/Machine.cs`):
  - Reboot pulses the 8042's reset line, which this machine probably lacks.
  - Power-off writes QEMU's `isa-debug-exit` port (`0xF4`) and then halts. That port is written on real hardware too.
- **APIC.**
  - `1-boot/machine/x64/LocalApic.cs` drives the xAPIC through memory-mapped registers only. That fits this MADT, unless firmware hands over in x2APIC mode (Linux, H0).
  - `1-boot/machine/acpi/Madt.cs` kept the first I/O APIC only, and routed an ISA IRQ there even if that one's inputs start above its GSI. Since H1 it keeps every I/O APIC and routes to the one that serves the GSI (§9).
- **Timers.** The TSC frequency comes from Limine, with the PIT as the fallback (`1-boot/machine/time/Tsc.cs`); both exist here.
- **Interrupts.** Devices get MSI-X only (`1-boot/devices/pci/MsiX.cs`). Every device the basics need has it.
- **Drivers.**
  - The host matched virtio devices only (`3-system/common/OsNet.Drivers/Hardware/PciDrivers.cs`). Since H2 it also drives xHCI, and since H3 the RTL8125.
  - It already carries on without a disk (`StorageService` logs and skips) and without a network interface (`NetworkService`: loopback only).
- **Apps.**
  - `4-apps/web/Httpd` is a ramdisk app, and `Apps:Start` starts apps from the kernel command line (`AppManager`).
  - Kestrel's apps are disk apps (`DiskAspNetApp`). Since H4 the stick's image brings `/disk` as a RAM disk (§5).
- **Log.** The nucleus log is a 64 KiB ring drained to serial (`1-boot/common/diagnostics/Log.cs`). It is a transmit queue, not a record that a page could serve. Since H1 a second 64 KiB ring keeps the last of everything logged, which the host's terminal shows on a machine without serial (§9) and H5 can serve; since Remote-Diagnostics-Plan.md A2 it holds 4 MiB.
- **Graphics.** The console draws on the firmware framebuffer when there is no virtio-gpu. Vulkan, and so the desktop, exists only through Venus, which only QEMU provides.
- **Image.**
  - The ISO (about 59 MB; the stick's 79 MB since H4, with the data disk) is a hybrid image (`common/build/image.targets`: xorriso with an EFI boot partition and a protective MBR), so it can be written to a USB stick as it is.
  - The boot image's code cache is trained on the development machine's CPU (Zen 5); a different CPU may refuse it whole (Tech-Debt E37).
- **Scale tested.** Guests have 512 MiB and at most 8 CPUs. This machine has 24 GiB and 16 threads. Since H1 the device-like machine has the same.

## 2. Goal and success criteria

**Basics first (H0–H5):**

1. The machine boots os.net from a USB stick with power, its USB receivers and an Ethernet cable connected: no disk, no serial port.
2. The local shell takes typing from the USB keyboard.
3. The host gets a DHCP lease from the LAN's router and answers ping and TCP from the development machine.
4. An ASP.NET app on the device answers the development machine's browser.
5. A browser on the development machine opens the admin page at the device's address and sees the boot log, devices, threads and memory (Remote-Diagnostics-Plan.md).

**Then completely:** every function on the machine either has a driver verified on it, or a recorded decision not to support it.

**Throughout:**

- **Verified on target** (OS-Plan §7). A stage is done only once its gate has passed on this machine. Until then its code keeps a "never run" Tech-Debt item. T23 closes at H1.
- **Windows keeps working.** os.net never writes outside a partition of its own, and firmware settings change only where a stage needs it, recorded in §9.
- **Each stage is testable.** It has a gate on the device and, where QEMU can model the part, a test in an existing tier.

## 3. Options considered

### 3.1 Boot medium

- **A USB stick holding the hybrid ISO. Chosen for H1–H5.** It needs no new build output and leaves the internal disk alone. The cost is moving the stick between machines for every image.
- **An in-place reload over the network (H6).** The image comes from the development machine, and the running nucleus starts it without a firmware reset (Remote-Diagnostics-Plan.md §3.3). The stick stays the known-good image that every reset returns to. Firmware network boot remains a later option.
- **The internal NVMe (H7).** It needs a partition of our own, and a boot entry beside Windows Boot Manager.

### 3.2 The first diagnostic channel

There's no serial port, so the log has to go somewhere else.

- **The framebuffer console, then Ethernet. Recommended.** The framebuffer shows the boot log and panics from the first instruction, as it does in QEMU today. Ethernet becomes the main channel at H3–H5.
- **A USB serial adapter.** It needs xHCI (H2) and a USB serial driver, which nothing plans.
- **xHCI's debug capability (DbC).** It needs a special cable and an xHCI driver in the nucleus. Rejected.
- **A PCIe serial card.** A mini PC has no slot for one.

### 3.3 ACPI: reset, power-off and device presence

- **The FADT reset register, plus a narrow reader that finds `\_S5` in the DSDT. Recommended for H1.** Reboot and power-off then work without an AML interpreter. The `_S5` reader handles the common package forms and refuses anything else; refusing means power-off halts, as it does today.
- **A managed AML interpreter in the host (H8).** It is needed for the power button, thermal zones, `_PRT`, and finding devices by `_HID`. It's a large piece of work, but it is IL, written from the ACPI specification, and tested against the device's own tables.
- **uACPI** (MIT, C; named in OS-Plan §5.6). It would be quick, but it is native code that dotnet/runtime doesn't provide, which the project's direction rules out without an explicit decision. Listed for that decision only (§8).

### 3.4 The Ethernet driver

The RTL8125 has no public datasheet.

- **OpenBSD's `rge(4)` (ISC) as the reference. Chosen (H3).** It supports the RTL8125 family. Its code, PHY setup sequences and PCIe PHY tables are ISC and were ported with notices (OS-Plan §5.4). FreeBSD's port of it is a second reading.
- **Its microcode is not ISC.** `rge`'s MAC and PHY patch tables are Realtek's, under a notice that permits redistribution only (`sys/dev/microcode/rge/rge-license`, since 2026-10-13; earlier the same tables sat in `if_rgereg.h`). Those are the same terms as `linux-firmware`'s `rtl_nic/` files. Either needs a decision (§8).
- **Linux `r8169`** (GPL) may be read for behaviour only. It runs these chips without their firmware file when the file is missing.

### 3.5 The admin page

Remote-Diagnostics-Plan.md decides its server, contents and security. **Decided (the user, 2026-12-01): an ASP.NET Core system app on `/disk`** (its §3.1). It needs no disk driver: since H4 the stick's image carries the data disk as a RAM disk, so `/disk` and Kestrel are there on the device before NVMe (H7).

### 3.6 Order

- **The keyboard (H2) before Ethernet (H3). The user's decision (2026-12-01).** On the first run the host's shell was up but took no typing, so the device could not be driven at all; storage was the recommendation until then.
- **ASP.NET on the device (H4) before the admin page (H5).** It shows that the web stack runs at the device's scale before Remote-Diagnostics-Plan.md builds on it.
- **The development loop (H6) after the basics.** Every later stage is iterated on the device, and a reboot into a new network image is far cheaper than moving a USB stick.
- **Storage (H7):** QEMU models NVMe, so it can be tested in a tier, and it unlocks most of what already exists: the disk apps, Kestrel and the persistent code cache.
- **Platform services (H8), then graphics (H9).** Graphics follows GPU-Plan's own order.
- **Graphics (H9) next, before storage (H7) and platform services (H8). The user's decision (2026-12-02),** once H6's open items and Remote-Diagnostics-Plan A6 are done: Vulkan and Blazor Native's `uidemo` on the device's display ([GPU-Device-Plan.md](../3-system/graphics/GPU-Device-Plan.md)). It needs no storage: the firmware rides in the device image.

### 3.7 Display and the desktop

- **The firmware framebuffer for the text console until a GPU driver exists.** It works today.
- **The desktop through GPU-Plan's hardware track, retargeted to this iGPU (RDNA 3, GFX11) on bare metal. Recommended.**
  - **For:** this machine needs no passthrough, so there's no reset problem; it is the device being targeted; and the firmware's display stays usable until the display engine is driven.
  - **Against:** GPU-Plan's register, ISA and firmware choices are for GFX12 on the RX 9070. An APU has no VRAM BAR (carve-out memory plus the GPU's page table into system memory), so GPU-Plan §4.4 changes. This is GPU-Plan §8's open decision on the first target.
- **A managed CPU backend under the Vulkan front end.** It would run the desktop without a GPU driver, but it means a SPIR-V interpreter and a rasteriser in IL, slow and large. Not planned.

## 4. Key design decisions and constraints

- **A device-like QEMU machine.** Before each device run, the same image boots in QEMU configured as close to this machine as QEMU allows:
  - UEFI, 16 CPUs, 24 GiB;
  - no serial port, and no i8042 where QEMU's machine can drop it;
  - no disk: the image brings its own as a RAM disk (since H4);
  - `qemu-xhci` with a USB keyboard and mouse behind a hub (since H2), and NVMe when H7 arrives;
  - virtio-net on QEMU's user network in place of the RTL8125, which QEMU does not model (since H3), so DHCP runs as on the device.

  It catches everything that doesn't need the real device, and it becomes a variant in the matrix tier.
- **Probe, don't assume.** Each legacy device is probed, or declared by firmware, before the nucleus depends on it: the i8042, the UART and the PIT. QEMU's test devices are touched only when the machine is known to be QEMU. The test that decides this is an implementation choice (§8).
- **ACPI says what exists.** Until H8, the FADT flags and the declared `_HID`s decide what is present. Where they disagree, as for the 8042 here, a probe with a timeout settles it.
- **Drivers follow the existing shape:**
  - a PCI driver matched by ID or class;
  - keyed services (`net0`, `disk0`);
  - the existing ports (`INetworkInterface`, the block-device port);
  - MSI-X lines and DMA buffers from the nucleus's capabilities.

  The nucleus gains no device drivers beyond what boot needs (OS-Plan §3.1).
- **Partition safety:**
  - GPT is only ever read;
  - a partition becomes a block device that refuses any request outside its range;
  - os.net writes only to the partition it is configured to mount.
- **Coexisting with Windows:**
  - Windows keeps the real-time clock in local time;
  - Fast Startup and hibernation can leave a shared FAT partition mounted;
  - Windows updates can put Windows Boot Manager back first in the boot order.

  Each stage that touches these handles them (§6).
- **Device data in the repository.** The captured ACPI tables (FADT, MADT, MCFG, HPET, the DSDT and SSDTs), the PCI list and HID report descriptors may become unit-test data. These files never enter it: SMBIOS, MSDM (it holds the Windows product key), EDID, MAC addresses, and serial numbers of any kind.
- **Firmware blobs.** None is needed through H7, except possibly the RTL8125's MAC and PHY patches (§3.4, §8): the driver loads none until that decision. The GPU's firmware follows GPU-Plan §4.1.
- **Licences** as OS-Plan §5.4: specifications and permissive sources may be ported; Linux is read for behaviour only.

## 5. Stages

| | Stage | Shows | Gate |
|---|---|---|---|
| H0 | Inventory | the device's facts in §1, complete; firmware settings recorded | Windows part done (§9); Linux live USB |
| H1 | First boot | headless boot from USB to the host on the framebuffer; kernel suites pass on the device; reboot and power-off | the QEMU device-like machine; S83 fixed |
| H2 | USB and input | xHCI, hubs, HID keyboard and mouse into the input service; the local shell takes typing | H1 |
| H3 | Ethernet | RTL8125 driver as `net0`; DHCP lease; ping and TCP from the development machine | H1 |
| H4 | ASP.NET on the device | a Kestrel app answers the development machine's browser | H3 |
| H5 | Admin page | Remote-Diagnostics-Plan.md A1–A2: the live log, a shell, devices, threads and memory in a browser | H4; that plan |
| H6 | Development loop | Remote-Diagnostics-Plan.md A3–A5: an in-place reload of a fresh image; an opt-in device tier runs the suites unattended | H5 |
| H7 | Storage | NVMe; GPT; a data partition as `/disk`; the persistent code cache and disk apps; optionally booting from it | H6 |
| H8 | Platform services | AML; power button; `_S5` through AML; thermal readings; CPU idle; time (RTC, SNTP) | H7 |
| H9 | Graphics | GPU-Device-Plan.md on the 780M: Vulkan, `uidemo` and the desktop on the device; next, before H7 (the user, 2026-12-02) | H6; Remote-Diagnostics-Plan A6 |
| H10 | Audio | HD Audio controllers and codecs (own plan) | H8 |
| H11 | Wireless | RTL8852BE Wi-Fi and Bluetooth (own plan, or a decision not to) | H2, managed crypto |
| H12 | The rest | USB4 and USB-C display, TPM 2.0, the sensor hub, S0 idle sleep: support or a recorded decision not to | H8 |

**H0: inventory.**

- The Windows part is done (§9).
- A Linux live USB on the device adds what Windows cannot show:
  - the GPU's IP versions (`ip_discovery`; os.net's own probe has read them since, §1);
  - the DSDT and every SSDT;
  - each PCI function's BARs and capabilities;
  - whether firmware hands over with the APIC in x2APIC mode;
  - whether an i8042 answers (USB legacy emulation in SMM can make one appear);
  - the RTL8125's exact variant and what `r8169` loads for it;
  - the CPU's feature flags;
  - the UEFI boot entries.
- The firmware settings that matter are read and recorded:
  - CSM;
  - Secure Boot;
  - network boot (PXE or HTTP boot);
  - pre-boot DMA protection;
  - USB legacy support;
  - the iGPU's memory size.

**H1: first boot.**

- The nucleus stops assuming QEMU:
  - the i8042 is probed with a timeout and skipped when absent (S83);
  - the UART is probed before the log relies on it;
  - reboot uses the FADT's reset register, with `0xCF9` as fallback;
  - power-off uses `\_S5` (§3.3);
  - QEMU's exit port is written only under QEMU.
- The framebuffer keeps the boot log and any panic readable, at 2560×1440.
- The image boots from a USB stick with a command line that runs the kernel suites. The verdict shows on the screen and the machine powers off at the end, which tests `_S5`.
- A second command line boots to the host and stays up.
- Measured, so the numbers can be compared with QEMU's (T19):
  - boot time;
  - whether the boot image's code cache is accepted (E37);
  - memory and CPU counts as the nucleus sees them.

**H2: USB and input.** The keyboard first: on the first run the host's shell took no typing (§9).

- The 8042 that answers on the device is USB legacy support's emulation in SMM. It answered the probe and delivered no keys. The nucleus now also polls it and reports which way bytes arrive (§9); it is a diagnostic, since the real fix is xHCI, and taking the controllers from firmware ends the emulation.
- An xHCI driver in the host for all four controllers:
  - taking ownership from firmware (USBLEGSUP), which also ends the legacy keyboard emulation;
  - port reset and enumeration at USB 2 and USB 3 speeds;
  - control and interrupt transfers first, bulk later;
  - MSI-X, one vector per controller.
- Hub support: this machine's receivers sit behind hubs.
- HID: boot protocol first, then report protocol with a report-descriptor parser (wheels, consumer keys). Keys and pointer events go to the input service (Input-Plan).
- USB mass storage as an option.
- QEMU's `qemu-xhci` with a hub, a keyboard and a mouse tests it in a tier, and the device-like machine carries the same topology.
- Built in one step in QEMU (§9): the controller, hubs and boot HID depend on each other for a test that types.

**H3: Ethernet.**

- An RTL8125 driver in the host, following `rge(4)`:
  - reset and MAC setup;
  - PHY setup;
  - receive and transmit descriptor rings in DMA memory;
  - one MSI-X line;
  - link state;
  - the MAC address read from the chip, and never written into docs.
- It plugs into `INetworkInterface`. The existing stack, DHCP and DNS run unchanged.
- QEMU has no model of this chip. The driver's ring and descriptor logic is unit-tested against a fake device; the rest is tested on the device.
- It loads no microcode: `rge`'s was found not to be ISC, and the device's PHY already runs at `rge`'s patch level (§8, §9).
- Verified on the device (§9): an RTL8125B, gigabit link, a DHCP lease, `httpd` answering the development machine.

**H4: ASP.NET on the device.**

- A Kestrel app (`4-apps/web/Web`) serves the development machine's browser over the RTL8125, at the device's scale.
- **The route, the user's decision (2026-12-01):** Kestrel and its apps are disk apps (§1.2) and the device has no storage driver before H7, so the stick brings the data disk. The device images (`dotnet build -t:DeviceIso`) carry `build/osnet-disk.img` as a gzip-compressed Limine module (`/disks/disk0.img`, a `$` path, which Limine decompresses as it loads it). The nucleus grants it to the host as `OsNetCap_RamDisk`, in place in Limine's module memory, which the frame allocator and the GC never use, and the host registers it as the block device `disk0` (`RamDisk`, after the PCI disks). `/disk`, the disk apps and the persistent code cache then work unchanged; writes live in RAM and are lost at reset. The QEMU tiers' images are unchanged and keep their virtio disk. Rejected: moving Kestrel's closure into the ramdisk (every image grows, and only Kestrel is helped), and fetching it over the network (a protocol and a server first).
- The disk suites run on the device too: `_DeviceExcludedTests` keeps out only what needs the host's echo server and DNS (`ee.run_net`, the `host.` self-tests, most of which drive virtio devices) and q35's layout.
- Measured: the app's first start (JIT-compiling ASP.NET's closure), requests per second and latency, against QEMU's (OS-Plan §7's baselines).
- NVMe (H7) replaces the RAM disk as `/disk` on the device when it comes.

**H5: admin page.** Remote-Diagnostics-Plan.md A1–A2. This plan needs from it:

- the nucleus and host log from boot, kept in memory rather than only drained to serial;
- the device list, PCI functions and ACPI tables, viewable and downloadable;
- threads, memory and the GC, as the shell's commands show them;
- the last panic surviving a reboot, if it can;
- a reboot command;
- a decision on who may open the page.

**H6: development loop.**

Remote-Diagnostics-Plan.md A3–A5.

- **New images reach the device by an in-place reload, not a network boot.** The running nucleus receives the new image from the development machine's client and starts it as Limine would. That needs no firmware or LAN setup and skips the firmware's POST (that plan's §3.3). Firmware network boot (PXE, UEFI HTTP boot) stays a later option only.
- **The stick stays known-good.** Reloads live in RAM. A failed reload resets into the stick's image: by a trial boot the client must confirm, by a panic on trial, or by a watchdog (that plan's §3.6).
- **An opt-in `dotnet build` tier** then runs on the device:
  1. it reloads the new image;
  2. it runs the kernel suites;
  3. it collects their verdict over the network instead of serial.
- The system test's shell steps can use the client's shell transport instead of serial.
- A machine that is dead, as opposed to hung, still needs someone at the power button until power control is decided (that plan's A6).
- **Status (2026-12-02): done on the device.** `dotnet build -t:DeviceTest` passed against the device over the LAN, unattended: three reloads with the suites passing (167 tests, 16 of 16 CPUs, 84 to 90 s each from a finished build), then the failing run's trial reset into the stick (Remote-Diagnostics-Plan.md §9, "A1–A5 on the device"). Still owed: the screen and keyboard after a reload (Tech-Debt S95), and the reload image's upload at 2 MiB/s (S97: on the development machine the FAT driver's part was found and fixed and the data disk doubled to 256 MiB, but the device-like machine never was slow, so the device's own split between `/disk` and the network is owed). Before that, A3–A5 were proven on the device-like machine. The device tier is `dotnet build -t:DeviceTest`, with `-p:Device=ADDRESS` or `$OSNET_DEVICE`. It runs `osnet-remote test` three times: the build's image is reloaded, the kernel suites run, and their verdict comes back over the network. Then a run that fails on purpose must give way to the stick's image when its trial ends. Without a device, the tier boots the device-like machine itself. The steps for the device are in Engineering-Notes.md ("The device loop"); what is owed there is Tech-Debt S93 and S95.

**H7: storage.**

- An NVMe driver: one I/O queue pair at first, MSI-X; QEMU's `nvme` device tests it in a tier.
- GPT partitions exposed as bounded block devices.
- A data partition for `/disk`, made by shrinking Windows' volume in Disk Management (a step for the user). FAT32 first, since the VFS already has it.
- With `/disk`:
  - the code cache persists;
  - disk apps run, Kestrel included;
  - the disk suites run on the device.
- Optional: booting from the NVMe instead of the stick (§8).

**H8: platform services.**

- The AML interpreter (§3.3).
- Power-button and fixed events through the SCI, leading to an orderly shutdown.
- Thermal zones, read only, shown on the admin page.
- CPU idle states beyond `HLT` (MWAIT, or `_CST`).
- A recorded decision on frequency control. Firmware's own policy is the default.
- The real-time clock read with Windows' local-time convention in mind, and SNTP over the network.
- A decision on the IOMMU (AMD-Vi): left as firmware leaves it, or used to confine device DMA.

**H9: graphics.**

- GPU-Plan's hardware track on this iGPU, as §3.7 recommended and the user decided (2026-12-02): [GPU-Device-Plan.md](../3-system/graphics/GPU-Device-Plan.md), R0–R13, with the admin service as the bring-up log and `/screen` as the remote view.
- Until then, the text console on the firmware framebuffer is the display, and the desktop doesn't run on the device.

**H10–H12.**

- Each becomes its own plan when it starts, or a recorded decision not to support it.
- Wireless needs managed ciphers, the same gap as TLS (OS-Plan "Later"). It also needs Realtek firmware for the RTL8852BE.
- S0 idle sleep needs most of H8.

## 6. Risks and failure modes

- **Early hangs leave no trace without a serial port.** Mitigations:
  - the device-like QEMU machine first;
  - the framebuffer log from the first instruction;
  - one change per device run until H6.
- **Firmware differences.** AMI's tables, SMM and timing are new to os.net. Mitigations: every assumption in §1.2 is fixed before the first boot, and the captured tables become unit tests.
- **Pre-boot DMA protection.** If firmware leaves the IOMMU on, DMA fails (H3's receive ring would stay empty). H0 records the setting, and it is turned off if found.
- **Untested scale.** 24 GiB means a GC heap of about 14 GiB, a large frame bitmap and a large direct map; 16 CPUs is twice the most ever tested. The device-like QEMU machine runs the matrix at this size before the device does.
- **The RTL8125 is undocumented.** Link negotiation at 2.5 Gb/s, power saving (ASPM, EEE) and PHY patches follow `rge(4)`. A failure is compared against Linux on the same machine.
- **Writing to the internal disk.** A bug in GPT handling or partition bounds could damage Windows. Mitigations:
  - GPT is read only;
  - bounds are enforced in the block device, not in its callers;
  - write tests run in QEMU first;
  - nothing writes to the NVMe before H7's QEMU tests pass.
- **Coexisting with Windows.**
  - A FAT partition that Windows has mounted under Fast Startup or hibernation can be corrupted by writes from os.net. Mitigation: a partition type Windows doesn't mount, or Fast Startup off (§8).
  - The real-time clock is in local time, so log timestamps and `DateTime.UtcNow` are wrong until H8.
  - Windows updates may reorder the firmware's boot entries.
- **Heat and power.** Until H8, idle is `HLT` only and frequency is firmware's choice. The SMU and the embedded controller keep thermal and fan control; os.net writes no power or clock settings.
- **The admin page on the LAN.** It is unauthenticated until Remote-Diagnostics-Plan.md decides otherwise: trusted LAN only, never forwarded from outside.
- **A hung device needs someone present.** Power control (a switchable socket, Wake-on-LAN) is an H6 decision.

## 7. Test intentions

- **On stock .NET:**
  - ACPI parsing against this machine's tables: the reset register and boot-architecture flags, 16 local APICs and two I/O APICs, the ECAM window, the HPET, `\_S5` from its DSDT;
  - the RTL8125's descriptor rings against a fake device: wrap-around, ownership bits, a full ring;
  - GPT parsing against Windows' layout (ESP, MSR, basic data, recovery) and against malformed tables;
  - partition bounds refusing out-of-range requests;
  - HID report descriptors captured from the device's receivers;
  - xHCI ring logic.
- **In QEMU:**
  - the device-like machine boots to the host with no i8042 and no serial port, and reboots and powers off through ACPI;
  - xHCI with hubs and HID (H2) and NVMe (H7) in their tiers.
- **On the device:**
  - each stage's gate (§5), by hand until H6, then through the device tier;
  - measurements recorded against QEMU's: boot time to the shell, time to a DHCP lease, TCP throughput and round trips, NVMe throughput.

## 8. Open decisions

- **AML:** the narrow `_S5` reader and then a managed interpreter (recommended), or uACPI, which needs an explicit exception to the project's direction.
- ~~**Detecting QEMU,** for its test devices~~: settled in H1 as the implementation choice §4 allows. The CPUID hypervisor bit, then fw_cfg's signature ("QEMU" at port 0x510), touched only under a hypervisor. A command-line flag would need an image per machine (Tech-Debt B8), and the hypervisor bit alone also names other hypervisors.
- ~~**RTL8125 microcode (the MAC and PHY patches)**~~: closed by the device (§9, H3) as **no microcode**, so no licence exception is needed. H3 had found that `rge(4)`'s tables are not ISC but Realtek's data under a redistribution-only notice (`sys/dev/microcode/rge/rge-license`, the same terms as `linux-firmware`'s `rtl_nic/`), which is not an open-source licence with no further conditions (OS-Plan §5.4). On the device the PHY already runs at `rge`'s patch level (code version `0x0b99`) before os.net touches it, and the link works. Reopened only if a link problem is traced to the MAC MCU or the PHY's code (Tech-Debt S90).
- ~~**The admin server and its security**~~: Remote-Diagnostics-Plan.md. An ASP.NET Core system app with no authentication for now (the user, 2026-12-01).
- ~~**Network boot**~~: replaced by an in-place reload (Remote-Diagnostics-Plan.md §3.3). Power control for a dead machine is that plan's A6.
- **The data partition:** a type of our own that Windows ignores, or a Windows-visible one with Fast Startup off; how files reach it (built on the development machine and copied over the network, or written from Windows); and whether os.net boots from the NVMe, and from which partition.
- ~~**Order:** storage before USB input, or the reverse~~: the user's decision (2026-12-01) is USB input first, then Ethernet, ASP.NET on the device and the admin page (§3.6).
- ~~**The GPU's first hardware target:** this 780M on bare metal (recommended in §3.7), or the RX 9070 through passthrough (GPU-Plan §8).~~ Decided (the user, 2026-12-02): this 780M, in [GPU-Device-Plan.md](../3-system/graphics/GPU-Device-Plan.md), and graphics (H9) next, before H7 and H8 (§3.6).
- **H10–H12:** which of audio, wireless, USB4, the TPM and sleep are supported.
- **Where the device's data lives in the repository,** next to the tests that read it.
- **OS-Plan placement:** a track like GPU-Plan's (recommended), or phases after P9.

## 9. Results

**H0, Windows part (2026-12-01).**

- A throwaway PowerShell script, run under Windows on the device, read:
  - the system and firmware settings;
  - the ACPI tables, except the DSDT, the second and later SSDTs, and MSDM;
  - every PCI function with its class and interrupt modes;
  - the input devices;
  - disks and partitions;
  - BitLocker and sleep states.
- §1.1 holds what it found. The facts that changed the plan:
  - there is no UART and no declared i8042 (H1 must not assume either);
  - the reset register is an SMI port;
  - two I/O APICs;
  - the receivers sit behind hubs (H2 needs hubs);
  - Windows uses the whole disk but leaves 896 GB free (H7 shrinks it).
- No firmware setting has been changed. Secure Boot is already off and BitLocker is not in use.
- The Linux part is still owed.

**H1, QEMU part (2026-12-01).** The nucleus no longer assumes QEMU; the device part is owed (Tech-Debt S84, T23).

- **What changed:**
  - The i8042 is probed: a status port reading `0xFF`, output that does not drain within 64 reads, or no answer to Read Configuration within 50 ms means none, and nothing touches its ports again. The FADT's 8042 flag is only reported, since the device's is wrong (§1.1).
  - The UART is probed by a loopback byte before the first log line; without one the log is the screen's alone.
  - Reboot: the FADT's reset register, then `0xCF9`, then the 8042's line if one answered, then a triple fault; each attempt is logged.
  - Power-off: `\_S5` read from the DSDT by a narrow reader (`1-boot/machine/acpi/SleepPackage.cs`: `Name (_S5, Package {…})` with constant elements, root-scoped or not, inside an If or not); ACPI mode through SMI_CMD if firmware left it off; WAK_STS cleared; SLP_TYPx, then SLP_EN, into PM1a and PM1b control. If that is not possible or does not take, it halts, after QEMU's exit port with the failure status.
  - QEMU is detected by the CPUID hypervisor bit, then fw_cfg's signature (§8). Only then is the exit port written, and only for failure: a test run that passes powers off through S5, and the runners judge by QMP's shutdown reason.
  - The framebuffer console starts at kernel entry, through Limine's mapping, and draws its early text again once the shadow buffer exists. The font is scaled by whole pixels (2× at 2560×1440: 160×45 cells), in the nucleus and in the host's terminal; the nucleus's console scrolls a quarter of the screen at a time.
  - A failed run lists the failed tests again after the summary, and the test end repeats the machine, ACPI, boot and code-cache lines, so the verdict and H1's measurements are on the last screen.
- **The USB stick:** `dotnet build -t:DeviceIso` makes `build/osnet-device.iso`, the hybrid ISO with a Limine menu (Tech-Debt B8: three more ISOs, on demand only, so the default build is unchanged). Entries, chosen with a USB keyboard, the first booted after 5 s:
  1. `os.net`: the host, which stays up;
  2. `os.net kernel suites, then power off`: the in-kernel suites without the tests that need what the device lacks (the data disk, the network and the host's echo server, virtio's devices, q35's PCI layout; `_DeviceExcludedTests` in `common/build/image.targets`). The verdict stays 20 s, then S5;
  3. `os.net reboot test`: the four `time.` tests, then a reboot after 10 s.
- **The device-like machine:** `dotnet run --project common/tools/qemu -- --device`, and `dotnet build -t:KernelDevice`, now in `Matrix`. It is q35 with `i8042=off`, no serial or parallel port, no NIC, disk or isa-debug-exit, OVMF, 16 CPUs, 24 GiB, the standard VGA at 2560×1440, and xHCI with a USB keyboard for the menu. The tier boots copies of the stick's image whose default entry differs, and reads the screen back through screendumps with the console font.
- **Evidence:**
  - Before: the device-like machine hung after `os.net: kernel entered`, with CPU 0 at the same instruction in `osnet_in8` on every sample: the unbounded flush in `Ps2Keyboard.Initialize` (S83).
  - After: `KernelDevice` passes: 156 suites, then `guest-shutdown`; the reboot test, then `guest-reset` through the FADT's `0xCF9`; the host's prompt on the screen for 30 s.
  - The existing machine, with its serial port and i8042, passes `dotnet build -t:Check` and the Venus tier, now ending in S5 under SeaBIOS and OVMF.
  - Unit tests read the device's FADT values and QEMU's, and `\_S5` in each form the reader takes or refuses.
- **Measured on the device-like machine** (KVM on the Zen 5 development machine, so not the device's numbers):
  - Firmware and Limine: 0.9–2.0 s from reset to kernel entry (TSC), more with a serial port logging Limine's 220 module loads.
  - Kernel entry to devices ready: 0.8–1.1 s, of which mapping the 15 GiB GC heap is 0.74–0.78 s (§6's untested scale: it works).
  - Kernel entry to `boot ok`: 1.07 s; the host's shell 0.46 s later.
  - The suites: 29 s from kernel entry to the verdict without a serial port; 184 s with one at 115200 baud, whose log was the bottleneck.
  - 16 of 16 CPUs online; 26624 MiB "managed" (the frame bitmap's span, holes included; 24457 MiB of usable RAM since the fix below), GC heap 15284 MiB, 9.1 GiB reserve beside it.
  - The boot image's code cache was accepted (2154 methods), as expected on the CPU it was trained on; E37 decides on the device.
  - One finding: `ee.unload_reclaims` exceeded its per-cycle bounds once in three full runs at this scale (Tech-Debt T26).
- **Left for the device:** write the stick, boot each entry, and record what the screen shows (S84, T23).

**H1, on the device (2026-12-01).** The user booted the stick's first two entries; the third, the reboot test, is still owed (Tech-Debt S84). What the screen showed:

- **The suites entry:** `[test] summary: 156 passed, 0 failed`, `os.net: kernel suites PASSED`, and after `powering off in 20 s` the machine switched itself off: power-off through the DSDT's `\_S5` (SLP_TYP 5, PM1a control port `0x804`) works without AML.
  - `machine: not QEMU; no UART at COM1; an 8042 answered`: both probes decided as intended. The 8042 is USB legacy support's emulation (H2).
  - `acpi: FADT revision 6, declares an 8042; reset register port 0xb2 value 0xbe; \_S5 SLP_TYP 5/0, PM1a control port 0x804`: the FADT and the narrow `\_S5` reader read the device's tables.
  - `16 of 16 CPUs`; GC heap 14796 MiB, 15151104 KiB at its fullest with 16119 KiB in use; 9049596 KiB of the reserve free at its fullest.
  - `jitcache: on; linked 767, compiled 21463, tier-0 freed 641 (90 KiB); boot (shared): 766 of 2161 linked`: the boot image's code cache, trained on the development machine's Zen 5, was accepted on the device's Zen 4 (Tech-Debt E37).
  - `kernel entered 36589 ms after reset`, which includes the user choosing the menu entry: not a boot time.
  - The log on the framebuffer alone, at 2560×1440 with the font at 2×, was readable from kernel entry to the verdict.
- **The host entry:** the screen showed one shell line and took no typing.
  - The host's terminal took the framebuffer and the log then went to serial only, which the device lacks: the boot log was wiped and later lines were invisible.
  - The 8042 that answered delivered no keys.
- **The "managed" memory figure, 25571 MiB on a machine with 24 GiB:** it was the frame bitmap's span, from address 0 to the end of the highest usable entry, so it counted the PCI window below 4 GiB and firmware's ranges. Only usable entries were ever handed out, so no frame was misused; the figure (and the host's `MemoryBytes`) was wrong. It now counts the usable entries' whole frames (`1-boot/memory/physical/UsableFrames.cs`), tested against a synthetic map shaped like the device's; the device-like machine with 24 GiB reports 24457 MiB instead of 26624.

**H1 follow-ups (2026-12-01).**

- **The log on a machine without serial.** Everything logged now also goes into a 64 KiB history (`Log.ReadHistory`). When the host's terminal takes the screen and the nucleus says it has no serial port (`OsNetHost_LogScreenOnly`), the terminal shows the whole history and then every line logged after (its own output through the log, at once; the rest within 100 ms, `3-system/host/OsNet.Platform/Terminal.cs`). `KernelDevice`'s host run now also requires `os.net: boot ok` and the host's `Shell ready` beside the prompt.
- **I/O APICs.** `Madt` kept the first I/O APIC listed and routed every ISA IRQ to it. On a machine whose first-listed I/O APIC serves GSIs from 24 (the device has two, order unknown), IRQ 1 would land on an input that does not exist. It now keeps every I/O APIC, masks all their inputs at boot and routes each IRQ to the one serving its GSI (`MadtLayout`, unit-tested with the GSI-24 one first).
- **The 8042.** The driver now sends Enable Scanning, reads back the configuration it wrote, bounds its interrupt handler's reads (a vanished controller reads all ones), and also polls the controller every 10 ms under the same lock as the handler. It logs one `ps2:` line at boot (the configuration found, written and read back; IRQ 1's GSI and its I/O APIC entry) and, every 5 s while anything arrives, the IRQ 1 count, the bytes taken by interrupt and by polling, the last byte and the status port. Never run on the device (Tech-Debt S84).

**H2, QEMU part (2026-12-01).** A managed xHCI driver (`3-system/common/OsNet.Drivers/Usb`), written from the xHCI 1.2 specification, never run on the device (Tech-Debt S88; its gaps S89).

- **The controller:** matched by class (`0C 03 30`) as `usb0`…; USB Legacy Support's OS-owned semaphore set and firmware's dropped within 1 s (else taken), its SMIs turned off; halted, reset, one command ring, one event ring on interrupter 0 with its MSI-X vector (polled without one), scratchpad pages, 32- or 64-byte contexts; 64-bit addressing required. Ports are USB 2 or 3 by the Supported Protocol capabilities: a USB 2 port is reset, a USB 3 port's link comes up by itself.
- **Devices:** a slot, Address Device, endpoint 0's packet size from the first 8 bytes of the device descriptor, the first configuration selected. Control transfers wait for their status stage's event; a stall is cleared by Reset Endpoint and Set TR Dequeue Pointer.
- **Hubs:** USB 2 hubs get their slot marked a hub (ports, TT think time), their status change endpoint, their ports powered, debounced and reset; a low- or full-speed device behind a high-speed hub gets the TT hub's slot and port. SuperSpeed hubs are configured, their ports not served.
- **HID:** boot keyboards and mice are set to the boot protocol with idle 0, and eight interrupt transfers stay queued on each; keyboard reports become key presses and releases by HID usage, mouse reports motion, buttons and the wheel, into the input service, which types into the shell.
- **Evidence:** the device-like machine now has a full-speed hub on xHCI with a USB keyboard and mouse behind it (`port 5: 0409:55aa, Full speed, slot 1, hub, 8 ports`; `port 5.1: … keyboard`; `port 5.2: … mouse`). `KernelDevice` types `input` on that keyboard and passes when the shell's answer lists the hub, keyboard and mouse. Unit tests cover the rings' cycle bits and wrap, the contexts' fields, descriptors, hub status and boot reports.
- **Left for the device:** the handover from firmware (QEMU's controller has no legacy support), 64-byte contexts and scratchpads, high-speed hubs with transaction translators, and the receivers themselves.

**H2, on the device (2026-12-01).** The user booted the stick's host entry: the USB keyboard types into the shell through the xHCI driver.

- That is the device's own controller, its receiver behind a USB 2 hub, so a full-speed device through a high-speed hub's transaction translator, and HID boot reports into the input service. The 8042 emulation no longer matters for typing.
- Not reported: the screen's `xhci` lines (which handover path ran, the context size, scratchpads) and `input`'s list, so the mouse and the other controllers are unconfirmed (Tech-Debt S88, narrowed).
- The reboot entry (reset through port `0xB2`) is still not reported (Tech-Debt S84).

**H3, QEMU part (2026-12-01).** An RTL8125 driver (`3-system/common/OsNet.Drivers/Realtek`), ported from OpenBSD's `rge(4)` (`if_rge.c` 1.50, `if_rgereg.h` 1.22, ISC; the folder's README.md), never run on the device (Tech-Debt S90; its gaps S91).

- **Matching and identification:** `10ec:8125` and the Killer E3000 (`10ec:3000`) as `net0`…. The variant comes from TxConfig's revision bits: RTL8125A (MAC version 0x609), B (0x641), D (0x688, 0x689). An RTL8126, an RTL8127 or an unknown version is logged with its TxConfig and refused; the network service logs that `net0` did not start and the host carries on with loopback.
- **Setup, as `rge_init` for one queue:** D0; ASPM off; registers from BAR 2; leaving out-of-band mode; PHY power; the MAC MCU's breakpoints cleared; the PCIe PHY tables; the PHY setup sequence of each variant; the station address from the chip (the backup registers at 0x19e0 first, as `rge` reads it); autonegotiation of every speed to 2.5 Gb/s with pause.
- **Rings and interrupts:** 256 receive and 256 transmit descriptors of 32 bytes with 2 KiB buffers, in DMA memory, one frame per transmit descriptor. Frames under 60 bytes are padded, and short PTP-port UDP frames on the A and B too (`rge`'s transmit-hang workaround). Frames that span receive descriptors are dropped. One MSI-X vector drives a service thread, which acknowledges the interrupt status, drains and refills the receive ring, reclaims the transmit ring, and reads the link on a change and every second. A system error, or a transmit ring stuck for 5 s, restarts the chip.
- **On the screen:** one `rtl8125` line with the variant, MAC version, PCI revision, MSI-X or polled, and the PHY's code version beside the one `rge`'s patch would leave. Then `link up, 2500 Mb/s, full duplex` (or whatever was negotiated) on each change, and the network service's `net0: ADDRESS/PREFIX via DHCP, gateway …`. The network service now waits up to `Network.LinkWaitSeconds` (10 s) for an interface's link before DHCP (`INetworkLink`).
- **Microcode:** none loaded. `rge`'s tables turned out to be Realtek's, redistribution-only (§8, the user's decision).
- **Evidence in QEMU:** QEMU has no RTL8125. Unit tests (`3-system/io/network/tests/unit/Rtl8125Tests.cs`) run the setup and service rounds against a model of the chip's registers (the indirect registers' handshakes, PHY SRAM, reset, write-one-to-clear status) and of its side of the rings. They cover the variants, ownership bits and EOR, wrap-around, a full ring, refill, multi-descriptor, error and runt frames, transmit completion and errors, padding, link changes by interrupt and by poll, and restarts. The device-like machine has virtio-net in the RTL8125's place, and `KernelDevice`'s host run now requires `net0: 10.0.2.15/24 via DHCP, gateway 10.0.2.2` on its screen; the RTL8125 driver finds no device there and stays out of the way.
- **Left for the device:** everything the chip does (S90). Boot the stick's host entry with a cable to a DHCP router, read the three lines, ping the address and fetch from `httpd`.

**H3, on the device (2026-12-01).** The user booted the stick's host entry with a cable to the LAN's router: the RTL8125 driver works, and `httpd` answered the development machine. H3 is verified on target (Tech-Debt S90 narrowed to what this run did not exercise).

- **The chip:** `rtl8125 01:00.0: RTL8125B (MAC version 0x641, PCI revision 05), MSI-X; PHY code version 0x0b99, rge's patch level; no MAC or PHY microcode loaded`. The PHY already runs the code `rge`'s patch would leave, presumably loaded by firmware, so the microcode decision (§8) closes as no microcode. Whether the MAC MCU's patch is in place is not visible; the link works without loading it.
- **The link:** `link up, 1000 Mb/s, full duplex`, autonegotiating every speed to 2.5 Gb/s against a gigabit peer. Then `net0: ADDRESS/24 via DHCP, gateway …, DNS …` from the router (the addresses are the user's LAN's and stay out of the repository).
- **TCP:** `start httpd` showed `httpd: listening on port 8080`, and `curl http://DEVICE:8080/` from the development machine got the page.
- **Boot times** on the default entry, with Limine's 5 s menu: `kernel entered 17054 ms after reset` (firmware and Limine, so about 12 s without the menu's wait), devices ready 753 ms after that, `boot ok` 756 ms after kernel entry, `Shell ready` 747 ms after boot. The device-like machine's figures (§9, H1) were 1.07 s to `boot ok` and 0.46 s more to the shell.
- **Scale:** `memory: … 23679 MiB` usable; `tsc 3800 MHz`; `jitcache: boot accepted: 2179 methods` (E37: the Zen 5-trained image again accepted on Zen 4).
- **USB (S88):** every one of the four xHCI controllers said `firmware did not own it`, so no handover from firmware ran on this boot. The receivers sit behind a High-speed hub `214b:7250` on controller `66:00.3`, port 1; controller `64:00.3` has a Genesys hub pair, `05e3:0610` (High speed) and `05e3:0626` (SuperSpeed, "SuperSpeed ports not served", S89).
- **Unplugging that hub:** `1.1 gone`, `1.2 gone`, `1.3 gone`, `1 gone`, then `warn: … port 1: Address Device failed (completion 4)` and `1 gone` again. The port's contacts bounced while the plug was pulled: the driver saw a connect, enumerated, and Address Device ended in a USB Transaction Error on a device already leaving; the next status change detached it. That was handled correctly, and is now logged as information, not a warning: a failure while bringing up a device on a port whose connect status has dropped is a bounce, not a fault (`XhciController.FailureLevel`). Plugging the hub back in works: the user reported that the keyboard enumerated again and typed, so hot-plug re-attach through a hub is verified on the device.
- **Log noise, fixed:** with no disk, `StorageService: No block device disk0 for /disk` once is right, but the code cache then warned that it could not create `/disk/cache/apps` and, later, after the shell's prompt, that it could not write `shared.jitcache` (`Read-only file system`). It now says once, as information, that code compiled this boot is not kept, and then neither reads nor writes. The `no export for P/Invoke` lines for `GlobalizationNative_GetLocaleInfoInt`, `_LoadICU`, `_GetLocaleInfoGroupingSizes` and `SystemNative_GetControlCharacters` show in QEMU too, on every host boot; they were only mentioned in OS-Plan P8 as harmless, and are now Tech-Debt E40.

**H4, QEMU part (2026-12-01).** The stick's image brings the data disk, and an ASP.NET Core app from it answers HTTP on the device-like machine. Never run on the device (Tech-Debt S92).

- **The image:** the three device ISOs carry `build/osnet-disk.img` (128 MiB, about 47 MiB in use) gzip-compressed by a build task (`OsNetGzip`) as `/disks/disk0.img`, 19.5 MB; each ISO grew from 59 to 79 MB. Every menu entry loads it. Shrinking the image instead was not needed: compressed, its free space costs almost nothing, and the RAM disk keeps the disk's 81 MiB of free space for the code cache and apps' writes.
- **Loading:** Limine decompresses it into its module memory as it loads the entry (`module: /disks/disk0.img, 134217728 B` in the boot's summary). On the device-like machine kernel entry moved from 0.9–2.0 s to 2.7 s after reset (KVM); the device's USB read and decompression will differ.
- **The nucleus:** `OsNetCap_RamDisk` hands the host each module under `/disks/` (address and size, writable through the direct map), and `OsNetHost_RamdiskFile` no longer lists them as ramdisk files. **The host:** `RamDisk` (`3-system/common/OsNet.Drivers/Hardware/RamDisk.cs`) copies whole sectors in place and refuses requests outside the image; `AddRamDisks` names it after the PCI disks, so `disk0` here. `StorageService` and the code cache are unchanged.
- **Evidence:** `KernelDevice`'s suites run now has 164 tests instead of 156: `ee.run_from_disk`, `ee.run_bcl`, `ee.csc_compiles_and_runs`, `ee.csi_runs_lines`, `ee.compiles_concurrently`, `ee.host_shell_scripted`, `ee.cache_app_round_trip` and `ee.isolated_bcl` run from the RAM disk. Its host run additionally requires `/disk is the FAT32 file system on disk0`, types `start web` and, once `web: listening on port 8080` shows, fetches `/` through a port QEMU forwards to the guest's 8080: `Hello from ASP.NET Core on os.net (request 1, 16 CPUs)`. Unit tests cover the RAM disk's bounds and round trip.
- **Left for the device:** boot the stick's default entry with the cable in, read `module: /disks/disk0.img` and `/disk is the FAT32 file system on disk0 (128 MiB)`, type `start web`, and fetch `http://DEVICE:8080/` from the development machine; the boot time from reset shows what loading the module costs there.

**H2, report protocol (2026-12-02).** USB keyboards, mice and receivers are now read through their HID report descriptors, the keyboards' LEDs follow the lock keys, and a device os.net does not drive lists its interfaces (Input-Plan.md §9, "USB report protocol"; Tech-Debt S89 narrowed). GPU-Device-Plan R12 needs the device's mouse and keyboard; on the device this is still untried with either (Tech-Debt S88).

- **On the device** (a reload of this build, `osnet-remote ensure build/reload/device`, then `input` and the log). Nothing but the boot stick was plugged in, so no keyboard or mouse could be tried.
  - All four controllers: `xHCI 1.20, … 64 slots, 64 B contexts, 2 scratchpad pages, MSI-X; firmware did not own it`. `64:00.3` has 7 ports (1-5 USB 2, 6-7 USB 3), the other three 2 (1 USB 2, 2 USB 3). So the 64-byte context layout, which QEMU never uses, runs on the device, and so do the scratchpad pages.
  - `port 3.2: 23a9:ef18, High speed, slot 4, no driver`, then `device class 00.00.00, USB 2.00` and `interface 0: 08.06.50 mass storage; 02 bulk out 512 B, 82 bulk in 512 B`: the boot stick, a bulk-only SCSI device behind the hub `05e3:0610`. Having no driver is right; os.net never writes it.
  - `port 4: 0bda:b85b, Full speed, no driver`, class `e0.01.01` (wireless controller, Bluetooth) with an interrupt, two bulk and isochronous endpoints in six alternate settings: the Realtek Wi-Fi card's Bluetooth radio (H11).
- **The check for a receiver**, when one is plugged in (any port: a receiver is a USB 2 device, so behind a USB 3 hub it shows on the hub's USB 2 half):
  1. `osnet-remote exec input`. The receiver's line proves the roles: for example `port 3.1: 046d:c548, Full speed, slot 5, keyboard (report protocol), mouse, consumer keys (report protocol), 0 reports, 1 LED reports`. Keyboard and mouse may be on two interfaces, each with its own `(report protocol)` or `(boot protocol)`. `no driver` instead means no interface was taken: run `osnet-remote exec "input usb"` and keep its output, which has the report descriptors in hex.
  2. Move the mouse and scroll, type a few keys, then `osnet-remote exec input` again: the receiver's `N reports` has grown, and so has `M unrouted` on the first line (no app holds the input, so the events are counted there; the keys type into the device's console).
  3. Press Caps Lock on the keyboard: its LED lights, `input` shows `locks CapsLock` and the receiver's `LED reports` has grown by one, with no `(… refused)`. Press it again to turn it off.
  4. If the keyboard typed before and does not now, `osnet-remote reload build/reload/device -- Usb.HidProtocol=boot` puts boot keyboards and mice back in the boot protocol; then send `input usb`'s output.

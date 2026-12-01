# Hardware plan: the first real machine

os.net has only ever booted in QEMU (Tech-Debt T23). This plan brings it up on one real machine, a mini PC with an AMD Ryzen 7 255, and then supports that machine completely, device by device.

**The order is set by what makes the next step easier:**

1. **The basics (H0–H3).** The machine boots os.net from a USB stick with no keyboard and no disk, gets an address on Ethernet by DHCP, and serves an admin page that a browser on the development machine opens for runtime diagnostics.
2. **A development loop on the device (H4).** New images boot over the network, and the test suites run there unattended.
3. **The machine as a workstation (H5–H8).** Storage, USB input, the platform's power and time services, and graphics.
4. **The rest of the machine (H9–H11).** Audio, wireless, and the remaining devices; each is either supported or recorded as not supported.

**Related documents:**

- [OS-Plan.md](OS-Plan.md) §6 "Later" names real hardware as the step before GPU-Plan's hardware track.
- The admin page and everything behind it is a plan of its own, Remote-Diagnostics-Plan.md (to be written). Here it is a single stage (H3), with the needs this plan has of it.
- Graphics on the device is [GPU-Plan.md](../3-system/graphics/GPU-Plan.md)'s hardware track (H8).
- USB input feeds [Input-Plan.md](../3-system/input/Input-Plan.md)'s input service (H6).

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
| GPU | Radeon 780M (`1002:1900` rev `BA`, video BIOS `113-PHXGENERIC`). IP versions: Linux (`ip_discovery`). Firmware display mode 2560×1440 at 60 Hz |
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
  - `1-boot/machine/acpi/Madt.cs` keeps the first I/O APIC only. That is enough for ISA interrupts and for MSI-X devices.
- **Timers.** The TSC frequency comes from Limine, with the PIT as the fallback (`1-boot/machine/time/Tsc.cs`); both exist here.
- **Interrupts.** Devices get MSI-X only (`1-boot/devices/pci/MsiX.cs`). Every device the basics need has it.
- **Drivers.**
  - The host matches virtio devices only (`3-system/common/OsNet.Drivers/Pci/PciDrivers.cs`).
  - It already carries on without a disk (`StorageService` logs and skips) and without a network interface (`NetworkService`: loopback only).
- **Apps.**
  - `4-apps/web/Httpd` is a ramdisk app, and `Apps:Start` starts apps from the kernel command line (`AppManager`).
  - Kestrel's apps are disk apps (`DiskAspNetApp`).
- **Log.** The nucleus log is a 64 KiB ring drained to serial (`1-boot/common/diagnostics/Log.cs`). It is a transmit queue, not a record that a page could serve.
- **Graphics.** The console draws on the firmware framebuffer when there is no virtio-gpu. Vulkan, and so the desktop, exists only through Venus, which only QEMU provides.
- **Image.**
  - The ISO (about 59 MB) is a hybrid image (`common/build/image.targets`: xorriso with an EFI boot partition and a protective MBR), so it can be written to a USB stick as it is.
  - The boot image's code cache is trained on the development machine's CPU (Zen 5); a different CPU may refuse it whole (Tech-Debt E37).
- **Scale tested.** Guests have 512 MiB and at most 8 CPUs. This machine has 24 GiB and 16 threads. Since H1 the device-like machine has the same.

## 2. Goal and success criteria

**Basics first (H0–H3):**

1. The machine boots os.net from a USB stick with only power and an Ethernet cable connected: no keyboard, no disk, no serial port.
2. The host gets a DHCP lease from the LAN's router and answers ping and TCP from the development machine.
3. A browser on the development machine opens the admin page at the device's address and sees the boot log, devices, threads and memory (Remote-Diagnostics-Plan.md).

**Then completely:** every function on the machine either has a driver verified on it, or a recorded decision not to support it.

**Throughout:**

- **Verified on target** (OS-Plan §7). A stage is done only once its gate has passed on this machine. Until then its code keeps a "never run" Tech-Debt item. T23 closes at H1.
- **Windows keeps working.** os.net never writes outside a partition of its own, and firmware settings change only where a stage needs it, recorded in §9.
- **Each stage is testable.** It has a gate on the device and, where QEMU can model the part, a test in an existing tier.

## 3. Options considered

### 3.1 Boot medium

- **A USB stick holding the hybrid ISO. Chosen for H1–H3.** It needs no new build output and leaves the internal disk alone. The cost is moving the stick between machines for every image.
- **Network boot (H4).** The image comes from the development machine, so a new build is one reboot away. It needs a working NIC driver first, so it can't be the first medium.
- **The internal NVMe (H5).** It needs a partition of our own, and a boot entry beside Windows Boot Manager.

### 3.2 The first diagnostic channel

There's no serial port, so the log has to go somewhere else.

- **The framebuffer console, then Ethernet. Recommended.** The framebuffer shows the boot log and panics from the first instruction, as it does in QEMU today. Ethernet becomes the main channel at H2–H3.
- **A USB serial adapter.** It needs xHCI and a USB serial driver, which comes later than the NIC (H6).
- **xHCI's debug capability (DbC).** It needs a special cable and an xHCI driver in the nucleus. Rejected.
- **A PCIe serial card.** A mini PC has no slot for one.

### 3.3 ACPI: reset, power-off and device presence

- **The FADT reset register, plus a narrow reader that finds `\_S5` in the DSDT. Recommended for H1.** Reboot and power-off then work without an AML interpreter. The `_S5` reader handles the common package forms and refuses anything else; refusing means power-off halts, as it does today.
- **A managed AML interpreter in the host (H7).** It is needed for the power button, thermal zones, `_PRT`, and finding devices by `_HID`. It's a large piece of work, but it is IL, written from the ACPI specification, and tested against the device's own tables.
- **uACPI** (MIT, C; named in OS-Plan §5.6). It would be quick, but it is native code that dotnet/runtime doesn't provide, which the project's direction rules out without an explicit decision. Listed for that decision only (§8).

### 3.4 The Ethernet driver

The RTL8125 has no public datasheet.

- **OpenBSD's `rge(4)` (ISC) as the reference. Recommended.** It supports the RTL8125 family, including its PHY setup tables, which can be ported with notices (OS-Plan §5.4). FreeBSD's port of it is a second reading.
- **Linux `r8169`** (GPL) may be read for behaviour only. Its PHY patches come as `linux-firmware` blobs (`rtl_nic/`), which only a decision would add (§8).

### 3.5 The admin page

Remote-Diagnostics-Plan.md decides its server, contents and security. This plan constrains it:

- It must run with the ramdisk only (no disk before H5) and no keyboard.
- Kestrel is a disk app today. So either its closure moves into the ramdisk (a bigger image, and a longer first boot while it is JIT-compiled), or the first server is a small one in the host or a ramdisk app, like `4-apps/web/Httpd`.

### 3.6 Order after the basics

- **The development loop (H4) first.** Every later stage is iterated on the device, and a reboot into a new network image is far cheaper than moving a USB stick.
- **Storage (H5) before USB input (H6). Recommended.**
  - **For:**
    - QEMU models NVMe, so it can be tested in a tier;
    - it is much smaller than xHCI with hubs and HID;
    - it unlocks most of what already exists: the disk apps, Kestrel and the persistent code cache.
  - **Against:** the local shell waits longer. The admin page covers that need.
- **Platform services (H7), then graphics (H8).** Graphics follows GPU-Plan's own order.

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
  - NVMe, and `qemu-xhci` with a hub and USB keyboard and mouse as those stages arrive.

  It catches everything that doesn't need the real device, and it becomes a variant in the matrix tier.
- **Probe, don't assume.** Each legacy device is probed, or declared by firmware, before the nucleus depends on it: the i8042, the UART and the PIT. QEMU's test devices are touched only when the machine is known to be QEMU. The test that decides this is an implementation choice (§8).
- **ACPI says what exists.** Until H7, the FADT flags and the declared `_HID`s decide what is present. Where they disagree, as for the 8042 here, a probe with a timeout settles it.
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
- **Firmware blobs.** None is needed through H6, except possibly the RTL8125's PHY patches (§3.4). The GPU's firmware follows GPU-Plan §4.1.
- **Licences** as OS-Plan §5.4: specifications and permissive sources may be ported; Linux is read for behaviour only.

## 5. Stages

| | Stage | Shows | Gate |
|---|---|---|---|
| H0 | Inventory | the device's facts in §1, complete; firmware settings recorded | Windows part done (§9); Linux live USB |
| H1 | First boot | headless boot from USB to the host on the framebuffer; kernel suites pass on the device; reboot and power-off | the QEMU device-like machine; S83 fixed |
| H2 | Ethernet | RTL8125 driver as `net0`; DHCP lease; ping and TCP from the development machine | H1 |
| H3 | Admin page | Remote-Diagnostics-Plan.md: the boot log, devices, threads and memory in a browser | H2; that plan |
| H4 | Development loop | network boot of a fresh image; an opt-in device tier runs the suites unattended | H3 |
| H5 | Storage | NVMe; GPT; a data partition as `/disk`; the persistent code cache and disk apps; optionally booting from it | H4 |
| H6 | USB and input | xHCI, hubs, HID keyboard and mouse into the input service; the local shell | H4 |
| H7 | Platform services | AML; power button; `_S5` through AML; thermal readings; CPU idle; time (RTC, SNTP) | H5 |
| H8 | Graphics | GPU-Plan's hardware track on the 780M; the desktop on the device | H5, GPU-Plan |
| H9 | Audio | HD Audio controllers and codecs (own plan) | H7 |
| H10 | Wireless | RTL8852BE Wi-Fi and Bluetooth (own plan, or a decision not to) | H6, managed crypto |
| H11 | The rest | USB4 and USB-C display, TPM 2.0, the sensor hub, S0 idle sleep: support or a recorded decision not to | H7 |

**H0: inventory.**

- The Windows part is done (§9).
- A Linux live USB on the device adds what Windows cannot show:
  - the GPU's IP versions (`ip_discovery`);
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

**H2: Ethernet.**

- An RTL8125 driver in the host, following `rge(4)`:
  - reset and MAC setup;
  - PHY setup;
  - receive and transmit descriptor rings in DMA memory;
  - one MSI-X line;
  - link state;
  - the MAC address read from the chip, and never written into docs.
- It plugs into `INetworkInterface`. The existing stack, DHCP and DNS run unchanged.
- QEMU has no model of this chip. The driver's ring and descriptor logic is unit-tested against a fake device; the rest is tested on the device.

**H3: admin page.** A stage of Remote-Diagnostics-Plan.md. This plan needs from it:

- the nucleus and host log from boot, kept in memory rather than only drained to serial;
- the device list, PCI functions and ACPI tables, viewable and downloadable;
- threads, memory and the GC, as the shell's commands show them;
- the last panic surviving a reboot, if it can;
- a reboot command;
- a decision on who may open the page.

**H4: development loop.**

- The device boots new images over the network from the development machine. Candidates are Limine over PXE and TFTP, or UEFI HTTP boot of the ISO; the server side is a C# tool under `common/tools` (§8).
- An opt-in `dotnet build` tier, like the gpu tier, then runs on the device:
  1. it asks the running os.net to reboot;
  2. it serves the image;
  3. it runs the kernel suites;
  4. it collects their verdict over the network instead of serial.
- The system test's shell steps need a network transport for the shell. That transport is shared with Remote-Diagnostics-Plan.md.
- A hang still needs someone at the power button until power control is automated (§8).

**H5: storage.**

- An NVMe driver: one I/O queue pair at first, MSI-X; QEMU's `nvme` device tests it in a tier.
- GPT partitions exposed as bounded block devices.
- A data partition for `/disk`, made by shrinking Windows' volume in Disk Management (a step for the user). FAT32 first, since the VFS already has it.
- With `/disk`:
  - the code cache persists;
  - disk apps run, Kestrel included;
  - the disk suites run on the device.
- Optional: booting from the NVMe instead of the stick (§8).

**H6: USB and input.**

- An xHCI driver for all four controllers:
  - taking ownership from firmware (which also ends any legacy keyboard emulation);
  - port reset and enumeration at USB 2 and USB 3 speeds;
  - control, interrupt and bulk transfers;
  - MSI-X.
- Hub support: this machine's receivers sit behind hubs.
- HID: boot protocol first, then report protocol with a report-descriptor parser (wheels, consumer keys). Keys and pointer events go to the input service (Input-Plan).
- USB mass storage as an option.
- QEMU's `qemu-xhci` with hubs, keyboards, mice and storage tests it in a tier.

**H7: platform services.**

- The AML interpreter (§3.3).
- Power-button and fixed events through the SCI, leading to an orderly shutdown.
- Thermal zones, read only, shown on the admin page.
- CPU idle states beyond `HLT` (MWAIT, or `_CST`).
- A recorded decision on frequency control. Firmware's own policy is the default.
- The real-time clock read with Windows' local-time convention in mind, and SNTP over the network.
- A decision on the IOMMU (AMD-Vi): left as firmware leaves it, or used to confine device DMA.

**H8: graphics.**

- GPU-Plan's hardware track on this iGPU, if §3.7's recommendation is taken. G0–G1 then run on bare metal with the admin page as the bring-up log.
- Until then, the text console on the firmware framebuffer is the display, and the desktop doesn't run on the device.

**H9–H11.**

- Each becomes its own plan when it starts, or a recorded decision not to support it.
- Wireless needs managed ciphers, the same gap as TLS (OS-Plan "Later"). It also needs Realtek firmware for the RTL8852BE.
- S0 idle sleep needs most of H7.

## 6. Risks and failure modes

- **Early hangs leave no trace without a serial port.** Mitigations:
  - the device-like QEMU machine first;
  - the framebuffer log from the first instruction;
  - one change per device run until H4.
- **Firmware differences.** AMI's tables, SMM and timing are new to os.net. Mitigations: every assumption in §1.2 is fixed before the first boot, and the captured tables become unit tests.
- **Pre-boot DMA protection.** If firmware leaves the IOMMU on, DMA fails (H2's receive ring would stay empty). H0 records the setting, and it is turned off if found.
- **Untested scale.** 24 GiB means a GC heap of about 14 GiB, a large frame bitmap and a large direct map; 16 CPUs is twice the most ever tested. The device-like QEMU machine runs the matrix at this size before the device does.
- **The RTL8125 is undocumented.** Link negotiation at 2.5 Gb/s, power saving (ASPM, EEE) and PHY patches follow `rge(4)`. A failure is compared against Linux on the same machine.
- **Writing to the internal disk.** A bug in GPT handling or partition bounds could damage Windows. Mitigations:
  - GPT is read only;
  - bounds are enforced in the block device, not in its callers;
  - write tests run in QEMU first;
  - nothing writes to the NVMe before H5's QEMU tests pass.
- **Coexisting with Windows.**
  - A FAT partition that Windows has mounted under Fast Startup or hibernation can be corrupted by writes from os.net. Mitigation: a partition type Windows doesn't mount, or Fast Startup off (§8).
  - The real-time clock is in local time, so log timestamps and `DateTime.UtcNow` are wrong until H7.
  - Windows updates may reorder the firmware's boot entries.
- **Heat and power.** Until H7, idle is `HLT` only and frequency is firmware's choice. The SMU and the embedded controller keep thermal and fan control; os.net writes no power or clock settings.
- **The admin page on the LAN.** It is unauthenticated until Remote-Diagnostics-Plan.md decides otherwise: trusted LAN only, never forwarded from outside.
- **A hung device needs someone present.** Power control (a switchable socket, Wake-on-LAN) is an H4 decision.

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
  - NVMe (H5) and xHCI with hubs and HID (H6) in their tiers.
- **On the device:**
  - each stage's gate (§5), by hand until H4, then through the device tier;
  - measurements recorded against QEMU's: boot time to the shell, time to a DHCP lease, TCP throughput and round trips, NVMe throughput.

## 8. Open decisions

- **AML:** the narrow `_S5` reader and then a managed interpreter (recommended), or uACPI, which needs an explicit exception to the project's direction.
- ~~**Detecting QEMU,** for its test devices~~: settled in H1 as the implementation choice §4 allows. The CPUID hypervisor bit, then fw_cfg's signature ("QEMU" at port 0x510), touched only under a hypervisor. A command-line flag would need an image per machine (Tech-Debt B8), and the hypervisor bit alone also names other hypervisors.
- **RTL8125 PHY patches:** ported from `rge(4)` (recommended), or taken from `linux-firmware`.
- **The admin server and its security:** Remote-Diagnostics-Plan.md.
- **Network boot:** Limine over PXE and TFTP, or UEFI HTTP boot; the server tool; and power control for a hung device.
- **The data partition:** a type of our own that Windows ignores, or a Windows-visible one with Fast Startup off; how files reach it (built on the development machine and copied over the network, or written from Windows); and whether os.net boots from the NVMe, and from which partition.
- **Order:** storage before USB input (recommended), or the reverse.
- **The GPU's first hardware target:** this 780M on bare metal (recommended in §3.7), or the RX 9070 through passthrough (GPU-Plan §8).
- **H9–H11:** which of audio, wireless, USB4, the TPM and sleep are supported.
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
  - the receivers sit behind hubs (H6 needs hubs);
  - Windows uses the whole disk but leaves 896 GB free (H5 shrinks it).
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
  - 16 of 16 CPUs online; 26624 MiB managed, GC heap 15284 MiB, 9.1 GiB reserve beside it.
  - The boot image's code cache was accepted (2154 methods), as expected on the CPU it was trained on; E37 decides on the device.
  - One finding: `ee.unload_reclaims` exceeded its per-cycle bounds once in three full runs at this scale (Tech-Debt T26).
- **Left for the device:** write the stick, boot each entry, and record what the screen shows (S84, T23).

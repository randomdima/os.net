# GPU device bring-up: the Radeon 780M's sequence from amdgpu

The ordered bring-up of the device's GPU, read out of the Linux amdgpu driver for [GPU-Device-Plan.md](GPU-Device-Plan.md)'s stages R5 and R6 to implement in C#. It is stage R2's result (a desk spike, 2026-12-02); the plan's §10 holds the summary.

- **The device:** Radeon 780M, `1002:1900` rev `BA`, Phoenix family, gfx1103, SOC21 APU. **Its IP versions, read by R1 (2026-12-02, GPU-Device-Plan §1.1, §10):** GC 11.0.1, SDMA 6.0.1, MMHUB 3.0.1, NBIO 7.7.0, OSSSYS 6.0.1, HDP 5.2.1, MP0 13.0.4, MP1 13.0.4, DCN 3.1.4, VCN 4.0.2. This was written before them for the two candidates, GC 11.0.1 and GC 11.0.4; GC 11.0.1's path is the device's, and GC 11.0.4's stays for comparison. MMHUB 3.0.1 was neither candidate's expectation (§1).
- **The source:** Linux **v7.3** (commit `c03c1a14507d`, [tree](https://git.kernel.org/pub/scm/linux/kernel/git/torvalds/linux.git/tree/drivers/gpu/drm/amd?h=v7.3)). Every citation is `file` `function()`, with paths relative to `drivers/gpu/drm/amd/amdgpu/` unless they start with `pm/` or `include/` (those are under `drivers/gpu/drm/amd/`). All the files cited carry AMD's MIT-style permission notice, checked per file; none is GPL.
- **Steps 1 to 17 ran on the device in R5** (GPU-Device-Plan §10, "R5, the driver"); nothing from step 18 on has. R6 ported steps 18-38 and step 41's start, without the queues, and tests them against a model at the desk (GPU-Device-Plan §10, "R6, the engines"); the corrections that porting found are marked *Corrected by R6*. R7 ported the queues of steps 38, 39 and 41 the same way (GPU-Device-Plan §10, "R7, the queues"), marked *Corrected by R7*. Anything not read in the source is marked *unverified* or *inference*. R1's probe has read the firmware's state, the discovery table included (step 3's window; GPU-Device-Plan §10, "R1 on the device" and "R1 completed on the device"), and the answers are in §9.

## 1. Versions, and what differs between the candidates

amdgpu picks one implementation per IP block from the discovery table (`amdgpu_discovery.c` `amdgpu_discovery_set_ip_blocks()`). For this APU:

| Block | Code | GC 11.0.1 path | GC 11.0.4 path |
|---|---|---|---|
| Common (NBIO, doorbells) | `soc21.c`, `nbio_v7_7.c` (NBIO 7.7.0/7.7.1) | same | same |
| Memory (GMC) | `gmc_v11_0.c`, `gfxhub_v3_0.c`; MMHUB by its own version (`gmc_v11_0_set_mmhub_funcs()`): `mmhub_v3_0_1.c` for 3.0.1, `mmhub_v3_3.c` for 3.3.x/3.4.x | `mmhub_v3_0_1.c` (R1: MMHUB 3.0.1) | `mmhub_v3_3.c` (expected) |
| Interrupts (IH) | `ih_v6_0.c` for OSSSYS 6.0.x, `ih_v6_1.c` for 6.1.x | `ih_v6_0.c` (R1: OSSSYS 6.0.1) | by its OSSSYS version |
| Security processor (PSP, MP0) | 13.0.4: `psp_v13_0_4.c`; 13.0.11: `psp_v13_0.c` | `psp_v13_0_4.c` (R1: MP0 13.0.4) | `psp_v13_0.c` (expected) |
| Power firmware (SMU, MP1) | `pm/swsmu/smu13/smu_v13_0_4_ppt.c` for both 13.0.4 and 13.0.11 | same | same |
| Graphics (GC, RLC, CP, IMU) | `gfx_v11_0.c`, `imu_v11_0.c` | same | same |
| Copy engine (SDMA) | `sdma_v6_0.c` | same | same |
| Display (DCN 3.1.4), video (VCN, JPEG), MES | `amdgpu_dm`, `vcn_v4_0.c`, `mes_v11_0.c` | skipped (§2.9) | skipped |

The pairing of PSP and SMU 13.0.4 with GC 11.0.1, and 13.0.11 with GC 11.0.4, is the usual one but the kernel does not encode it. R1's table confirms the first on the device: GC 11.0.1 with MP0 and MP1 13.0.4. It also gives MMHUB 3.0.1, Phoenix1's, where this document had expected 3.3 for both candidates: `mmhub_v3_0_1.c` has the same functions and the same `gart_enable` order as `mmhub_v3_3.c` without the latter's standalone walker and TLS steps, and its own header, whose window registers sit 0x100 dwords lower.

**Differences that matter:**

- **The PSP code file.** 13.0.4 uses `psp_v13_0_4.c` (register header `mp_13_0_4`); 13.0.11 uses `psp_v13_0.c` (header `mp_13_0_2`). The ring protocol is the same in both (`psp_v13_0_4_ring_create()`, `psp_v13_0_ring_create()`), but the headers give the mailbox registers different base indices, so the generator must choose the header by version (§6). `psp_v13_0.c` also carries SPI-ROM update, USB-C firmware and memory-training functions that must never be called (§8).
- **The SMU mailbox registers.** For MP1 13.0.4, `smu_v13_0_4_ppt.c` hand-defines `C2PMSG_66/82/90` with base index 1 (`smu_v13_0_4_init_msg_ctl()`); for 13.0.11 it uses `smu_v13_0_init_msg_ctl()` (`pm/swsmu/smu13/smu_v13_0.c`) with the generic definitions. Same messages, same numbers.
- **The firmware files.** `gc_11_0_1_*` and `gc_11_0_4_*` differ in PFP, ME, MEC and RLC (§5). The PSP TOC and TA files and the IMU file are byte-identical between the two in the host's `linux-firmware` (symlinks).
- **Not different:** golden register settings (`gfx_v11_0_init_golden_registers()`), the RLC autoload status register, the CP's firmware architecture (F32 on both, §2.7), the GFXOFF messages, the reset method (mode 2). Clock- and power-gating flags differ (`soc21.c` `soc21_common_early_init()`), which does not matter while os.net keeps gating off.

## 2. The ordered sequence

amdgpu's order comes from three passes over the IP list (`amdgpu_device.c` `amdgpu_device_ip_init()`): COMMON and GMC `hw_init` early inside the `sw_init` loop; then IH (`amdgpu_device_ip_hw_init_phase1()`); then PSP, which loads all firmware (`amdgpu_device_fw_loading()`); then the rest in list order, SMU before GFX before SDMA (`amdgpu_device_ip_hw_init_phase2()`). The list order is set in `amdgpu_discovery_set_ip_blocks()`. The firmware load type is the PSP's front door by default (`amdgpu_ucode.c` `amdgpu_ucode_get_load_type()`: RLC backdoor autoload only with `fw_load_type=3`, a debug setting).

**BARs:** MMIO registers are BAR 5, doorbells BAR 2, the "VRAM" aperture BAR 0 (`amdgpu_device_init()`, `amdgpu_doorbell_mgr.c`). On an x86-64 APU amdgpu does not use BAR 0 for the carve-out: the CPU maps the carve-out's physical address directly, write-combined (`gmc_v11_0_mc_init()`, `amdgpu_ttm.c` `amdgpu_ttm_init()`). On the device (R1) BAR 0 is 256 MiB, half the carve-out, with no resizable-BAR capability; BAR 2 is 2 MiB and BAR 5 512 KiB. Through the carve-out's own address (`0x640000000` there) the CPU reads 7 to 8 times faster than through BAR 0, so os.net follows amdgpu here.

### 2.1 IP discovery

1. Wait for the platform firmware's init: `MP0_SMN_C2PMSG_33` bit 31, polled up to 2 s. — `amdgpu_discovery.c` `amdgpu_discovery_get_tmr_info()`
2. Read the carve-out size in MiB from `RCC_CONFIG_MEMSIZE` (MMIO dword `0xde3`; these early registers are fixed offsets because the bases are not known yet). Expected 512. — same function
3. The table sits at the top of the carve-out: offset `(memsize << 20) − 64 KiB`, 10 KiB long (`DISCOVERY_TMR_OFFSET`, `DISCOVERY_TMR_SIZE`, `amdgpu_discovery.h`). It is read through the `MM_INDEX`/`MM_INDEX_HI`/`MM_DATA` window (MMIO dwords 0, 6, 1), since nothing is mapped yet. If the signature there is wrong, amdgpu falls back to `DRIVER_SCRATCH_0..2` and then to ACPI's TMR info. — `amdgpu_discovery_get_tmr_info()`, `amdgpu_discovery_read_binary_from_mem()`, `amdgpu_device.c` `amdgpu_device_mm_access()`. **On the device this window is the only way in** (R1): the table's 64 KiB read as all-ones through the CPU at the carve-out's physical address, BAR 0 (256 MiB) ends below them, and the scratch registers are zero. R5's driver reads it through `MM_INDEX`/`MM_DATA`, the first register writes in the sequence; R1's probe already does, with `OsNet.Drivers.Amd`'s `MmIndexWindow` (one lock per GPU, both index registers put back), and read the device's 1,212-byte table so.
4. Check the signature (`0x28211407`, `include/discovery.h`) and the checksums, then walk the tables. — `amdgpu_discovery_init()`, `amdgpu_discovery_table_check()`
5. Every register address is `base[ip][instance][base_index] + offset`, the bases coming from this table (`soc15_common.h` `SOC15_REG_OFFSET`). SOC21 has no static base header, so os.net's generated registers carry (offset, base index) and resolve the base at run time. A register beyond BAR 5 (512 KiB) is reached through NBIO's `PCIE_INDEX2`/`PCIE_DATA2` with its byte address (`amdgpu_reg_access.c` `amdgpu_device_rreg()`, `amdgpu_device_indirect_rreg()`); on the 780M that is four NBIO registers of steps 7 and 16 (R5).
6. The family follows from GC 11.0.1/11.0.4: `AMDGPU_FAMILY_GC_11_0_1`, and the APU flag is set. — `amdgpu_discovery_set_ip_blocks()`

### 2.2 Common: NBIO and doorbells

7. `nbio_v7_7_init_registers()`: PCIe master read-request size mode in `BIF0_PCIE_MST_CTRL_3`, and for NBIO 7.7.0 only one strap bit of function 5 (`STRAP_PME_SUPPORT_DEV0_F5`, bit 23 of `RCC_DEV0_EPF5_STRAP4`), which os.net leaves (R5, §8). — `soc21_common_hw_init()`
8. Remap the HDP flush registers into the MMIO hole (`nbio_v7_7_remap_hdp_registers()`), then enable the doorbell aperture (`nbio_v7_7_enable_doorbell_aperture()`). ASPM programming (`amdgpu_nbio_program_aspm()`) is skipped by os.net.
9. On an x86-64 APU, HDP flushes are skipped: the CPU writes the carve-out through its own cache path. — `amdgpu_device.c` `amdgpu_device_flush_hdp()`

### 2.3 Memory: GMC, MMHUB, VMID 0

10. Read, never write, the frame-buffer window the firmware set: `MMMC_VM_FB_LOCATION_BASE` (the carve-out's GPU address, `<< 24`) and `MMMC_VM_FB_OFFSET` (its physical address in system RAM, `<< 24`). The CPU reaches the carve-out at `FB_OFFSET`; page-table entries that point into it carry `FB_OFFSET + offset`. On the device (R1): GPU `0x8000000000`–`0x801fffffff`, `FB_OFFSET` `0x640000000`. — `mmhub_v3_0_1.c` `mmhub_v3_0_1_get_fb_location()`, `mmhub_v3_0_1_get_mc_fb_offset()` (`mmhub_v3_3.c`'s for 3.3); `gmc_v11_0.c` `gmc_v11_0_vram_gtt_location()`
11. Reserve the carve-out's two ends: at offset 0 the firmware's framebuffer, `viewport height × pitch × 4` from the display registers (read only); at the top the firmware-reserved region from the video BIOS's firmware info, else 64 KiB (it holds the discovery table). — `gmc_v11_0_get_vbios_fb_size()`, `amdgpu_gmc.c` `amdgpu_gmc_init_vga_resv_regions()`, `amdgpu_ttm.c` `amdgpu_ttm_init_fw_resv_region()`
12. A 512 MiB GART placed at the top of the 48-bit GPU address space, its flat table in the carve-out. — `gmc_v11_0_mc_init()`, `gmc_v11_0_gart_init()`
13. MMHUB only, here (`gmc_v11_0_hw_init()` → `mmhub_v3_0_1_gart_enable()` on the device), in this order: VMID 0's table base and range (the GART); the system aperture over the frame-buffer window, with a default page and a protection-fault page; L1 TLB; L2 cache; VMID 0 enabled with `PAGE_TABLE_DEPTH` 0 (flat); identity aperture disabled; VMIDs 1–15; invalidation engines (`mmhub_v3_3_gart_enable()` adds the standalone walker and TLS here, which 3.0.1 does not have); then a TLB flush of VMID 0 (`gmc_v11_0_flush_gpu_tlb()`). The GC's hub is **not** touched here; it waits for GFX (step 33).
14. amdgpu's kernel context is therefore: carve-out through the system aperture (no translation), system memory through the flat GART. AM instead builds one 4-level VMID 0 table (§7). Either fits GPU-Device-Plan §4.4; the system aperture must keep covering the frame-buffer window in both, because the display engine reads the scanout through it (*inference*, §8).

### 2.4 Interrupts: IH 6.x

15. One ring on an APU (no ring 1), 256 KiB, at a GPU address when firmware loads through the PSP (`use_bus_addr` is false then, `MC_SPACE` 4): in GTT, system memory through the GART, with its write-pointer writeback (`amdgpu_ih.c` `amdgpu_ih_ring_init()` allocates in `AMDGPU_GEM_DOMAIN_GTT`). *Corrected by R5:* this said the carve-out. — `ih_v6_0.c` `ih_v6_0_sw_init()`
16. Disable, set NBIO's interrupt control (`nbio_v7_7_ih_control()`: dummy-read address, snoop), enable the ring with its write-pointer writeback, set the IH doorbell range (`AMDGPU_NAVI10_DOORBELL_IH` `0x178`), storm and flood control, then enable. — `ih_v6_0_irq_init()`
17. MSI-X delivery is the PCI layer's; the IH ring is where the client and source IDs are read.

### 2.5 PSP: ring, TMR, firmware

The platform PSP is already running its secure OS (sOS) on an APU. amdgpu loads no sOS: the APU's PSP versions request only `_toc.bin` and `_ta.bin` (`psp_v13_0_4_init_microcode()`, `psp_v13_0_init_microcode()`), so the bootloader steps in `amdgpu_psp.c` `psp_hw_start()` find no component to load, and each would return early anyway while `MP0_SMN_C2PMSG_81` is non-zero (`psp_v13_0_4_is_sos_alive()`). `boot_time_tmr` is false and `autoload_supported` true for both versions (`psp_early_init()`).

18. Buffers: the KM ring, 4 KiB (`psp_ring_init()`); a 1 MiB private firmware buffer, a 4 KiB fence and a 4 KiB command buffer (`psp_sw_init()`); the firmware images (`amdgpu_ucode.c` `amdgpu_ucode_create_bo()`). amdgpu puts the private buffer and the images in system memory through the GART on bare metal; the carve-out works too (`debug_use_vram_fw_buf`). *Corrected by R6:* the ring, the fence and the command buffer are VRAM-or-GTT kernel buffers, and `amdgpu_bo_placement_from_domain()` tries VRAM first, so on an APU they land in the carve-out; R6 follows amdgpu's placement rather than this document's earlier recommendation of the carve-out for everything, since R5's GART exists before the PSP runs.
19. Ring create: wait for `C2PMSG_64` bit 31 (sOS ready); write the ring's GPU address to `C2PMSG_69` (low) and `C2PMSG_70` (high), its size to `C2PMSG_71`, then `PSP_RING_TYPE__KM << 16` (`0x20000`) to `C2PMSG_64`; wait for bit 31. — `psp_v13_0_4_ring_create()` / `psp_v13_0_ring_create()`
20. Submit: a 64-byte frame in the ring (command buffer address, fence address, fence value), then the new write pointer in dwords to `C2PMSG_67`; poll the fence; read the response status from the command buffer. — `psp_ring_cmd_submit()`, `psp_cmd_submit_buf()`
21. `GFX_CMD_ID_LOAD_TOC` (`0x20`) with the TOC copied into the private buffer; the response returns the TMR size. — `psp_load_toc()`, called from `psp_tmr_init()`
22. Allocate the TMR (trusted memory region): that size, 1 MiB aligned, "naturally aligned" preferred by the hardware (`PSP_TMR_ALIGNMENT`); amdgpu lets it land in the carve-out. — `psp_tmr_init()`
23. `GFX_CMD_ID_SETUP_TMR` (`0x5`): GPU address, size, `virt_phy_addr = 1`, and the physical address (`FB_OFFSET`-based). — `psp_prep_tmr_cmd_buf()`, `psp_tmr_load()`
24. `GFX_CMD_ID_LOAD_IP_FW` (`0x6`) once per image, in `AMDGPU_UCODE_ID` order (`amdgpu_ucode.h`) — `psp_load_non_psp_fw()`:
    1. SDMA thread 0 and thread 1 (`GFX_FW_TYPE_SDMA_UCODE_TH0/TH1` 71/72; `sdma_6_0_1.bin` has a v2.0 header);
    2. CP PFP (2), CP ME (1), CP MEC (4) — the F32 images, since the headers are v1.0 (§2.7); the MEC jump table is skipped under autoload (`fw_load_skip_check()`);
    3. (MES and MES KIQ: amdgpu loads them; os.net does not, §2.9);
    4. IMU instruction and data (68/69, both from `gc_11_0_x_imu.bin`; `imu_v11_0.c` `imu_v11_0_init_microcode()`);
    5. RLC: the restore lists, IRAM/DRAM boot, RLC P and V, each one the v2.3 header gives a non-zero size (`amdgpu_rlc.c` `amdgpu_gfx_rlc_init_microcode_v2_1..3()`), then RLC G (8) last.
25. Right after RLC G: `GFX_CMD_ID_AUTOLOAD_RLC` (`0x21`). — `psp_rlc_autoload_start()`
26. amdgpu then loads the rest (VCN, DMCUB), the ASD trusted application (`GFX_CMD_ID_LOAD_ASD`, `psp_asd_initialize()`) and the HDCP and DTM TAs (`psp_load_fw()`). The TA file holds exactly ASD, HDCP and DTM (parsed from its v2 header). os.net loads none of them (§2.9); whether a later PSP command needs ASD is open (§9).
27. No SMU firmware: the APU's PMFW is in the system BIOS and no `smu_13_0_4.bin` exists (`psp_load_smu_fw()` finds none).

### 2.6 SMU: messages

Mailbox: message `C2PMSG_66`, argument `C2PMSG_82`, response `C2PMSG_90`. Protocol: wait for a non-zero response (the previous message done), write 0 to the response, the argument, then the message; poll for non-zero; `1` is OK, `0xFE` unknown, `0xFD` bad prerequisite, `0xFC` busy (`pm/swsmu/smu_cmn.c` `__smu_msg_v1_send()`, `smu_msg_v1_decode_response()`). Message numbers are `pm/swsmu/inc/pmfw_if/smu_v13_0_4_ppsmc.h`.

28. Check the PMFW is up: SMN `0x03B10028` (`MP1_Public` `0x03b00000` OR `smnMP1_V13_0_4_FIRMWARE_FLAGS` `0x3010028`, `pm/swsmu/inc/smu_v13_0.h`; R1 found the address first written here without `MP1_Public`), read through NBIO's PCIe index/data pair, bit `INTERRUPTS_ENABLED`. — `smu_v13_0.c` `smu_v13_0_check_fw_status()`
29. `GetSmuVersion` (`0x02`) and `GetDriverIfVersion` (`0x03`); amdgpu's header says `SMU13_0_4_DRIVER_IF_VERSION` 8 for both MP1 versions, and `smu_cmn_check_fw_version()` only logs both (*corrected by R6*; os.net reads the metrics table only when the interface is 8). — `smu_cmn_check_fw_version()`
30. **`EnableGfxImu` (`0x16`, argument 1).** The PMFW powers the graphics core up through the IMU, which then lets the RLC boot from what the PSP placed in the TMR. Sent in SMU `hw_init`, after the PSP's autoload command and before GFX waits for it. — `pm/swsmu/amdgpu_smu.c` `smu_hw_init()` → `smu_set_gfx_imu_enable()` → `smu_v13_0_set_gfx_power_up_by_imu()`
31. `SetDriverDramAddrHigh/Low` (`0x0D`/`0x0E`): the GPU address of a driver table in the carve-out. Temperatures: `TransferTableSmu2Dram` (`0x0F`, table 7, `SMU_METRICS`), then `GfxTemperature` and `SocTemperature` in centi-°C from `SmuMetrics_t`. — `smu_v13_0_set_driver_table_location()`, `smu_v13_0_4_get_smu_metrics_data()`
32. Not sent by os.net: `PowerUpVcn`/`PowerUpJpeg` (video), `PowerUpIspByTile`, every clock and power-limit message, `AllowGfxOff`, `AllowZstates`, `PrepareMp1ForUnload`. The SMU's `system_features_control(true)` is a no-op for this PMFW (`smu_v13_0_4_system_features_control()`), and SDMA needs no power-up message.

### 2.7 GFX: RLC and CP

The CP firmware on both candidates is **F32**, not RS64: `gc_11_0_x_pfp.bin` has a v1.0 header, and amdgpu enables RS64 only for v2.0 (`gfx_v11_0_init_microcode()`). So `gfx_v11_0_config_gfx_rs64()` is not called; the queue topology is 1 ME with 2 pipes and 2 queues each, 1 MEC with 4 pipes and 4 queues each (`gfx_v11_0_sw_init()`).

33. Wait for the RLC autoload: `CP_STAT == 0` and `RLC_RLCS_BOOTLOAD_STATUS.BOOTLOAD_COMPLETE` (offset `0x4e7e`, base index 1: hand-defined in `gfx_v11_0.c` as `regRLC_RLCS_BOOTLOAD_STATUS_gc_11_0_1`). — `gfx_v11_0_wait_for_rlc_autoload_complete()`
34. GC hub: `gfxhub_v3_0` `gart_enable` (VMID 0 on the GC side, mirroring step 13), then TLB flush. — `gfx_v11_0_gfxhub_enable()`
35. Golden registers: `golden_settings_gc_11_0_1` (both candidates), then `golden_settings_gc_11_0`. — `gfx_v11_0_init_golden_registers()`
36. Constants: `SH_MEM_CONFIG`/`SH_MEM_BASES` per VMID, address config. — `gfx_v11_0_constants_init()`
37. RLC with PSP loading: only the clear-state buffer (`RLC_CSIB_*`) and the save/restore machine enable; no RLC stop/start. R6 enables the save/restore machine and leaves the clear-state buffer to the graphics ring (R10), its user with the RLC's power-gating restore, which stays off (§3). — `gfx_v11_0_rlc_resume()`, `gfx_v11_0_init_csb()`, `gfx_v11_0_rlc_enable_srm()`
38. CP: doorbell ranges (`CP_RB_DOORBELL_RANGE_*`, `CP_MEC_DOORBELL_RANGE_*`), unhalt ME/PFP and MEC. R6 unhalts MEC's first micro engine, then ME and PFP, and awaits `CP_STAT` 0, as amdgpu's asynchronous-ring path does before any queue; the doorbell ranges come with R7's queues. — `gfx_v11_0_cp_resume()`, `gfx_v11_0_cp_set_doorbell_range()`, `gfx_v11_0_cp_compute_enable()`, `gfx_v11_0_cp_gfx_enable()`
39. Queues. amdgpu v7.3 maps its queues through MES's KIQ (`adev->enable_mes_kiq` is forced on for GC 11, `amdgpu_discovery_set_mes_ip_blocks()`). Without MES the same file still holds both direct paths os.net needs:
    - a compute queue by writing its HQD registers under `GRBM_GFX_CNTL` selection: `gfx_v11_0_kiq_init_register()` with the MQD from `gfx_v11_0_compute_mqd_init()` (`include/v11_structs.h` `struct v11_compute_mqd`); doorbell `AMDGPU_NAVI10_DOORBELL_MEC_RING0` `0x3`;
    - the graphics ring by writing `CP_RB0_*` directly: `gfx_v11_0_cp_gfx_resume()` (the path when `amdgpu_async_gfx_ring` is 0); doorbell `AMDGPU_NAVI10_DOORBELL_GFX_RING0` `0x8B`.
40. Ring tests (a scratch write through the ring). — `amdgpu_ring_test_helper()`

### 2.8 SDMA 6.0

41. Unhalt the engine (`SDMA0_F32_CNTL`), enable context-empty interrupts, then per instance: semaphore timer, `SDMA0_QUEUE0_RB_*` base, read/write pointers and their writeback addresses, doorbell offset (`AMDGPU_NAVI10_DOORBELL_sDMA_ENGINE0` `0x100`, as the ring's dword index `0x200`) and enable, `IB_CNTL`; NBIO's SDMA doorbell range (`nbio_v7_7_sdma_doorbell_range()`). — `sdma_v6_0.c` `sdma_v6_0_start()`, `sdma_v6_0_gfx_resume_instance()`. *Corrected by R7:* the doorbell range is in NBIO's PCIe port space, written through the RSMU index/data pair (`WREG32_PCIE_PORT`), not the `PCIE_INDEX2` pair of step 5; and step 39's compute queue is bound as amdgpu binds its KIQ, with `cp_hqd_active` 1 in the MQD, since `gfx_v11_0_kiq_init_register()` activates the queue from it.
42. SDMA registers live in the GC's register space (`sdma_v6_0_get_reg_offset()`); the instance count comes from discovery.

### 2.9 What os.net skips

- **MES** (`mes_v11_0.c`, `gc_11_0_x_mes_2.bin`, `mes1.bin`): kernel queues are bound directly (GPU-Device-Plan §3.6). AM runs GFX11 discrete parts without MES. Whether this RLC firmware boots and runs without MES on the APU is open (§9).
- **Display (DM, DCN 3.1.4, DMCUB):** the firmware's scanout is kept. No DMCUB load through the PSP, no DC init.
- **VCN 4.0.2 and JPEG:** no firmware, no power-up messages.
- **TAs:** ASD, HDCP, DTM, RAS, RAP, secure display.
- **Late init:** clock gating, power gating and `AllowGfxOff` (`amdgpu_device_ip_late_init()`), until GPU-Device-Plan §7's power stage.

## 3. GFXOFF and power gating

- **Before the core is up.** The graphics core is powered by the PMFW through the IMU on `EnableGfxImu` (step 30), after the PSP has staged the RLC firmware. amdgpu touches no GC register, not even the GC's hub, before step 33's autoload wait: GMC's `hw_init` programs MMHUB only. os.net follows the same rule: nothing in GC (including SDMA's registers and any GC scratch register) is read or written before step 33. That the core is unpowered at boot under the firmware's display is an *inference* R1 can check (§9).
- **GFXOFF at init.** amdgpu sends no `DisallowGfxOff` during init. It starts with `gfx_off_req_count = 1`, meaning "disallowed" (`amdgpu_device_init()`), and sends `AllowGfxOff` only from a delayed work after late init (`amdgpu_device_delay_enable_gfx_off()`). Later GC accesses from outside the GFX path take a reference first (`amdgpu_gfx.c` `amdgpu_gfx_off_ctrl()`, e.g. `gfx_v11_0_soft_reset()`, `gfx_v11_ip_dump()`). The messages are `AllowGfxOff` `0x19` and `DisallowGfxOff` `0x1A`, gated on `PP_GFXOFF_MASK` (`smu_v13_0_gfx_off_control()`).
- **For os.net:** never send `AllowGfxOff` until the power stage. After an in-place reload whose previous instance may have allowed it, send `DisallowGfxOff` before touching GC; amdgpu sends it routinely at run time, so it is a safe message.
- **Power gating:** RLC power gating is enabled by amdgpu only in late init (`gfx_v11_0_set_powergating_state()` → `gfx_v11_cntl_pg()`); skipping late init leaves it off.

## 4. Reset, and a GPU someone already initialised

- **Method: mode 2.** `soc21.c` `soc21_asic_reset_method()` returns `AMD_RESET_METHOD_MODE2` for MP1 13.0.4 and 13.0.11. Mode 2 is one SMU message, `GfxDeviceDriverReset` (`0x11`) with argument `SMU_RESET_MODE_2` (2) (`smu_v13_0_4_mode2_reset()`). No PSP involvement; the PSP's mode-1 reset does not exist for these versions (neither PSP file has `mode1_reset`).
- **amdgpu's recovery around it** (`amdgpu_device.c` `amdgpu_device_gpu_recover()`): suspend every IP block (GFX unmaps queues and halts the CP), reset, then resume. *Corrected by R6:* on an APU with an IMU, `amdgpu_device_ip_suspend_phase2()` skips the PSP's suspend during a reset, so the ring and the TMR stay, and "RLC Autoload automatically also gets loaded from here based on PMFW -> PSP message during re-init sequence"; `psp_suspend()` (ASD unloaded, `DESTROY_TMR`, the ring stopped) runs on a suspend or shutdown, not on this reset; SMU's `EnableGfxImu` is not resent during a reset (`smu_set_gfx_imu_enable()` returns early when `amdgpu_in_reset()`), so the PMFW brings the core back by itself (*inference* from that guard).
- **A GPU initialised by a previous instance.** amdgpu does not detect it on an APU: `soc21_need_reset_on_init()` returns false for every APU, and the sOS is always alive there. amdgpu relies on the previous instance having shut down cleanly: `amdgpu_drv.c` `amdgpu_pci_shutdown()` runs a full suspend on reboot or kexec (queues unmapped, CP halted, PSP `DESTROY_TMR` (`0x7`) and `DESTROY_RINGS` (`0x30000` in `C2PMSG_64`), `PrepareMp1ForUnload` (`0x0C`)). The last comes from `smu_disable_dpms()` through `smu_v13_0_4_system_features_control(false)`, before the PSP's suspend (MP1 13.0.4 has no `set_mp1_state`); the RLC is left running on an APU with an IMU. os.net's stop is this without `PrepareMp1ForUnload` (§8); R6.
- **For os.net's in-place reload:**
  - a clean reload runs the same teardown before jumping;
  - a reload after a crash cannot, so the new instance resets: if the PSP shows a live ring (`C2PMSG_71` non-zero, AM's test), send `DESTROY_RINGS` first; then `GfxDeviceDriverReset` (mode 2); then the full sequence from step 18. Whether `SETUP_TMR` succeeds while the old TMR is still registered, or needs `DESTROY_TMR` on a fresh ring first, is open (§9); R6 tries it;
  - the "initialised by os.net" marker of GPU-Device-Plan §4.3 cannot live in a GC scratch register (AM's `SCRATCH_REG7`): GC is not readable before step 33. It belongs in os.net's own reload hand-off or the crash record, or in a register outside GC (*recommendation*). R6 puts it on the reload's command line (`Gpu.Amd.Previous=stopped|unclean`, written after the driver's stop) and reads the PSP's `C2PMSG_71` beside it (GPU-Device-Plan §4.3).
- **Does the display survive a mode-2 reset?** Unknown from the source: amdgpu suspends and resumes the display around every reset, so it never relies on DCN surviving. The display engine sits outside GC on this SoC, and mode 2 is the GFX-level reset, which suggests it survives (*inference*). R4, repeated after R6, measures it.

## 5. Firmware

From `amd-gpu-firmware` 20261124 on the development host, `/lib/firmware/amdgpu/*.bin.xz`; sizes and SHA-256 are of the decompressed files. The kernel requests them by IP version (`amdgpu_ucode.c` `amdgpu_ucode_ip_version_decode()`).

**Loaded by os.net** (all through the PSP front door, step 24; the TOC by step 21):

| File | Bytes | SHA-256 | Header, version |
|---|---|---|---|
| `psp_13_0_4_toc.bin` (→ `psp_13_0_11_toc.bin`) | 2560 | `11e3529d748e2b6b204681183360a6ead80665b8deda996dfcf35973f789fc3d` | v1.0 |
| `gc_11_0_1_pfp.bin` | 263424 | `449c72cae1c57838185197ad4003aeee7ccbdba892a28bb2624d9e85f57a2df1` | v1.0 (F32), 111 |
| `gc_11_0_1_me.bin` | 263424 | `62c5e749ad848941e5d8b85f66eeb2b969ee82919724dfd94dbf6e354be8befc` | v1.0, 103 |
| `gc_11_0_1_mec.bin` | 268160 | `b0a4006b3934adc1d7996e6d901206dea37203b4839debe4a5ed4e393a615cbb` | v1.0, 70 |
| `gc_11_0_1_rlc.bin` | 157040 | `5f07dc1f0a75ecd9cb56d805ea869184a50ed9e43d811ebf833b8906534650ef` | v2.3, 140 |
| `gc_11_0_1_imu.bin` (= `gc_11_0_4_imu.bin`) | 132352 | `ac71f4eec713fc35b4a1fe27531e3eb04edd81eeac2cef64df01ac50d8510805` | v1.0 |
| `gc_11_0_4_pfp.bin` | 263424 | `e475f7e1afd6d475c164f109446bdb76c37bb02db45b945fe17ceb7a80cd984f` | v1.0 (F32), 111 |
| `gc_11_0_4_me.bin` | 263424 | `e310c7293da21f8042fb60b867cc97107191e21104e1a73523fa7bc3f1176e5f` | v1.0, 103 |
| `gc_11_0_4_mec.bin` | 268160 | `9b73415db92b185450ff769db4f66636794343e9f968335d62fea6c8142f5e38` | v1.0, 70 |
| `gc_11_0_4_rlc.bin` | 159152 | `257ced82d7bec41249b06592ee0c44fb8f9262de2c6af9c52dc6f6a8a702063e` | v2.3, 35 |
| `sdma_6_0_1.bin` | 34560 | `708c2c2c45262c98ebe8e34e32c3f1ce8eb5b007bab560c9ea9b576a8e4d6768` | v2.0, 24 |

- **Per candidate:** GC 11.0.1 takes the `psp_13_0_4` TOC, `gc_11_0_1_*` and `sdma_6_0_1`; GC 11.0.4 the `psp_13_0_11` TOC (the same bytes), `gc_11_0_4_*` and, *unverified*, `sdma_6_0_1`. **The device is GC 11.0.1 with SDMA 6.0.1 (R1),** so its manifest is the first: `psp_13_0_4_toc.bin`, `gc_11_0_1_{pfp,me,mec,rlc,imu}.bin` and `sdma_6_0_1.bin`. Six files either way, about 1.1 MB.
- **Present but not loaded:** `psp_13_0_x_ta.bin` (254976 bytes, `f4a2687e…c72a7944`; ASD, HDCP, DTM), `gc_11_0_1_mes_2.bin` (266976, `962f56c7…21414c1392`), `gc_11_0_1_mes1.bin` (235600, `3a8b60ea…54b24db8`), `gc_11_0_4_mes_2.bin` (266976, `c6f3be38…79e986`), `gc_11_0_4_mes1.bin` (234928, `a213a350…508347`), `dcn_3_1_4_dmcub.bin` (350624, `454d3eb7…fe49a8516`), `vcn_4_0_2.bin` (403856, `5633a521…1d832053c`). If §9's ASD question turns out "needed", the TA file joins the manifest.
- **No SMU file:** the PMFW comes with the system BIOS.
- **Licence:** `LICENSE.amdgpu` (`/usr/share/licenses/amd-gpu-firmware/`, AMD, 2024): redistribution in binary form only, with the notice reproduced; **no reverse engineering, decompilation or disassembly**; export-control notice. So the files stay out of the repository (GPU-Device-Plan §4.2), the device image reproduces the notice, and os.net reads only the container headers amdgpu itself parses, never the microcode.

## 6. Register and packet sources

| Source | Covers | Lacks | Licence |
|---|---|---|---|
| Kernel `include/asic_reg/` headers: `gc/gc_11_0_0_{offset,sh_mask}.h` (both candidates; GC registers include SDMA's), `mmhub/mmhub_3_0_1_*` (the device, R1) or `mmhub/mmhub_3_3_0_*`, `nbio/nbio_7_7_0_*`, `oss/osssys_6_0_0_*` or `osssys_6_1_0_*` (they differ: `IH_RB_BASE` is `0x81` vs `0x83`), `mp/mp_13_0_4_*` or `mp/mp_13_0_2_*`, `hdp/hdp_6_0_0_*`, `dcn/dcn_3_1_4_*`, `smuio/*`; `include/soc21_enum.h` | every block, every field (`regX`, `regX_BASE_IDX`, `X__F__SHIFT`, `X__F_MASK`) | absolute bases (only the discovery table has them); field-to-enum links; a handful of registers defined in `.c` files (`regRLC_RLCS_BOOTLOAD_STATUS_gc_11_0_1`, the SMU mailbox for 13.0.4, `DAGB*_3_3` in `mmhub_v3_3.c`); NBIO and DCN are large (27 MB together), so the generator needs an allowlist | AMD MIT-style text in each file; only `dcn_3_1_4_*` carries an SPDX tag (MIT) |
| Mesa `src/amd/registers/gfx11.json` (Mesa `f321d5d998a7`) | 1728 GC registers a user-mode driver writes (context, SH, uconfig, perf counters), fields, 89 enums, absolute offsets | everything a kernel driver needs: no `CP_HQD_*`, RLC, `CP_ME_CNTL`/`CP_MEC_CNTL`, and no MMHUB, NBIO, OSSSYS, MP0, MP1, SDMA, HDP or DCN; it is generated from the kernel's GC headers by `parse_kernel_headers.py` | no notice in the file; Mesa's `src/amd` is MIT (*unverified* in this checkout) |
| Mesa `src/amd/packets/cp_pm4_table_data_gfx11.json` | every PM4 type-3 packet's bit fields per engine (PFP, ME, MEC) | KIQ/MES packets (`SET_RESOURCES`, `MAP_QUEUES`, `UNMAP_QUEUES`, `QUERY_STATUS`) | MIT (notice in the file) |
| Kernel `nvd.h` (PM4 for GFX10/11) | opcodes, field macros, the KIQ packets | field widths; dword layout only in comments | MIT-style |
| Kernel `sdma_v6_0_0_pkt_open.h` | every SDMA packet, fully regular (`_offset`, `_mask`, `_shift`, builders) | — | MIT-style |
| Kernel `include/v11_structs.h` | MQDs (compute, graphics, SDMA), one field per dword with its offset | — | MIT-style |
| Kernel `psp_gfx_if.h`, `include/discovery.h`, `pm/swsmu/inc/pmfw_if/smu_v13_0_4_ppsmc.h`, `smu13_driver_if_v13_0_4.h` | PSP commands and firmware types, the discovery table's structs, SMU messages and tables | real C types: ported by hand | MIT-style |

**Recommendation (a split):** registers from the kernel's `asic_reg` headers, picked per block by the discovery version and emitted as (offset, base index) pairs; PM4 packets from Mesa's `cp_pm4_table_data_gfx11.json` plus the four KIQ packets from `nvd.h`; SDMA packets from `sdma_v6_0_0_pkt_open.h`; MQDs from `v11_structs.h`; PSP, discovery and SMU interfaces ported by hand with their notices. `gfx11.json` serves only as a cross-check of the generated GC offsets (Mesa's `parse_kernel_headers.py` hard-codes GC's bases as `0x1260, 0xA000, 0x1C000, 0x2402C00` dwords).

**Built in R5** (GPU-Device-Plan §10, "R5, the generator"): `3-system/graphics/tools/AmdGen` emits all of these except the KIQ packets, which the direct queue route (step 39) never sends.

## 7. What tinygrad's AM adds, and what it doesn't

AM (tinygrad `730db17cbfc4`, `tinygrad/runtime/support/am/amdev.py`, `ip.py`; MIT) brings up discrete GFX11 and GFX12 parts without amdgpu.

**Still useful here:**

- one VMID 0 with a 4-level table (`PDB2` → `PTB`, 48-bit) over both hubs, with GFX10/11 PTE flags (`VALID`, fragment, read/write/execute, `MTYPE` UC, `PDE_PTE` for large leaves, `SYSTEM|SNOOPED` for host pages); TLB invalidation on engine 17 with the MMHUB semaphore; FB location read, not written (`AM_GMC`);
- a compute queue programmed straight into the HQD registers from a `v11_compute_mqd` (header `0xC0310800`), no KIQ and no MES (`AM_GFX.setup_ring`); SDMA queue registers written directly (`AM_SDMA`);
- the PSP ring protocol and its "ring already exists" check (`C2PMSG_71` non-zero → `DESTROY_RINGS`), useful for the crash-reload case (§4);
- IH rings polled from the host, with MSI only as a wake-up; UTCL2 fault and SQ interrupt decoding.

**Does not apply to the APU:**

- loading the sOS through the PSP bootloader (KDB, SYS_DRV, SOS): the platform's sOS is already running;
- loading SMU firmware, `SetDriverDramAddr`/`EnableAllSmuFeatures` with the discrete message numbers, DPM clock limits, power limits: the APU's PMFW is the BIOS's, and its message numbers differ;
- the mode-1 reset through the SMU (or its debug mailbox): the APU uses mode 2;
- VRAM through BAR 0 and discovery read from VRAM's end through it: the carve-out is system RAM reached at `FB_OFFSET`, and its PTEs need `FB_OFFSET + offset`, not AM's offset 0;
- the RS64 CP path (`CP_MEC_RS64_PRGRM_CNTR_START`, RS64 MEC images with stacks): this APU's CP firmware is F32 (§2.7);
- no `EnableGfxImu` in AM, and no GFXOFF handling at all: both come from amdgpu (§2.6, §3);
- the boot marker in `SCRATCH_REG7`: not readable before the core is up (§4).

## 8. Risks found

**The platform PSP (it also serves the CPU's firmware):**

- The only commands os.net sends are: ring create (`0x20000`), `DESTROY_RINGS`, `LOAD_TOC`, `SETUP_TMR`, `LOAD_IP_FW` with the types of step 24, `AUTOLOAD_RLC`, and `DESTROY_TMR` on teardown. Everything else is out, by a closed list in the code.
- `psp_v13_0.c`, the file MP0 13.0.11 uses (not the device's: R1 read 13.0.4), also holds `psp_v13_0_update_spirom()` and `psp_v13_0_vbflash_status()` (SPI-ROM update), `psp_v13_0_load_usbc_pd_fw()` (USB-C controller firmware), `psp_v13_0_memory_training()` and boot-config commands (`psp_boot_config_set()`). They write flash or change the platform's boot. They are never ported.
- The TMR becomes PSP-protected memory. It must come out of the carve-out allocator and never be reused while registered (after a crash too). CPU access to it after `SETUP_TMR` may fault (*unverified*).
- The PCI function `1022:15c7` at 64:00.2 is the PSP's own crypto/TEE mailbox for the CPU side (fTPM and the like). The GPU driver never touches it.
- A command the sOS rejects is logged and stops the sequence (GPU-Device-Plan §4.3); no retry with other parameters.

**The firmware's scanout:**

- Step 13 reprograms MMHUB's system aperture, TLBs and L2 while the GOP's scanout is being read through MMHUB. amdgpu does the same between GMC init and DC init with the firmware's picture still up. **On the device (R5) the scanout went on**, with the aperture narrowed from the firmware's `0x200000ffffff` to the frame buffer's top; R4's flip re-run with the driver running is owed.
- The carve-out allocator must keep the firmware framebuffer at offset 0 (step 11) and the top reservation: on the device the top 2 MiB, where the firmware's DMCUB has its mailbox, trace, state and data windows (R4). Loading DMCUB again or resetting it would overwrite them; R4 only reads its registers.
- Loading DMCUB through the PSP or initialising DC would restart the display engine: both are skipped.
- `AllowZstates`, `PrepareMp1ForUnload` and display-clock messages could let the PMFW power down or reclock the display: never sent.
- A mode-2 reset: DCN survival unknown (§4).
- NBIO 7.7.0's strap write touches function 5's straps (step 7): harmless by amdgpu's practice. R1 read NBIO 7.7.0, so it applies to the device. **R5 leaves it out:** it withdraws power-management events (`STRAP_PME_SUPPORT_DEV0_F5`) from another function, which os.net neither drives nor puts to sleep.

**The SoC:** a hung GC or a bad MMHUB entry can stall the data fabric and the CPU with it (GPU-Device-Plan §4.3, A6's watchdog first).

## 9. Open questions

**R1 reads.** Answered on the device (2026-12-02), all by reads but for step 3's window, whose index registers the probe puts back (GPU-Device-Plan §9, §10):

1. **Answered:** GC 11.0.1, MP0 13.0.4, MP1 13.0.4, SDMA 6.0.1 (one instance, no SDMA1), OSSSYS 6.0.1, NBIO 7.7.0, MMHUB 3.0.1, HDP 5.2.1, SMUIO 13.0.7, DCN 3.1.4; one instance of each.
2. **Answered:** `RCC_CONFIG_MEMSIZE` 512; `MP0_SMN_C2PMSG_33` bit 31 set. The signature at `memsize − 64 KiB` is not readable by the CPU (all-ones), only through the window.
3. **Answered:** `FB_LOCATION` `0x8000000000`–`0x801fffffff`, `FB_OFFSET` `0x640000000`: the physical address R1 had found from the UEFI map, inside a reserved entry of it; BAR 0 maps the first 256 MiB. The firmware leaves MMHUB's L2 cache and VMID 0 off.
4. **Answered:** `C2PMSG_81` non-zero (sOS alive; its value moves), `C2PMSG_64` `0x80c00000` (ready), `C2PMSG_71` 0 (no ring).
5. **Answered:** the firmware-flags word at SMN `0x03B10028` is `0x1` (the PMFW is up); the mailbox reads message 0, argument 0, `C2PMSG_90` 1: no driver message since power-on, and ready. `GetSmuVersion` is a write, so it waits for R6.
6. Whether GC answers at boot: `GRBM_STATUS`, `CP_STAT`, `RLC_RLCS_BOOTLOAD_STATUS`. **Not read, on the evidence:** no SMU message (so no `EnableGfxImu`) and no PSP ring (so no RLC firmware) since power-on, so the core is unpowered by every sign outside it (§3), and a read could hang the fabric. R6 reads it after step 30.
7. **Answered:** pipe 0 scans out `0x8000000000`, carve-out offset 0 (the GOP framebuffer, BAR 0 + 0), linear ARGB8888, `PITCH` 2559 (2560 pixels: DC writes the pitch less one), viewport 2560×1440, on OTG0 (2720×1481 total, 59.99 Hz); pipes 1–3 blank. Step 11's framebuffer reservation is therefore `1440 × 2560 × 4` bytes at offset 0.
8. **Answered:** BAR 0 256 MiB, BAR 2 2 MiB, BAR 5 512 KiB. Still owed: the video BIOS's firmware-reserved size (from VFCT's image, which no capability reaches yet). **R4 found more at the top than the 64 KiB default** (GPU-Device-Plan §10): the firmware started the display microcontroller (DMCUB), whose windows lie at carve-out offsets `0x1fe00000`–`0x1fe70000`, so step 11 reserves the carve-out's top 2 MiB (`0x1fe00000` up) until the video BIOS's own figure is read.

**R6 settles on the device:** whether the RLC boots and the CP runs without MES firmware; whether ASD must be loaded before anything later works; `SETUP_TMR` after a crash (with or without `DESTROY_TMR`); the display across a mode-2 reset.

# Realtek RTL8125 (ported from OpenBSD's rge(4))

The RTL8125 driver of [Hardware-Plan.md](../../../../common/Hardware-Plan.md) H3. Realtek publishes no datasheet, so the chip's setup is ported from OpenBSD's `rge(4)`, as Hardware-Plan.md §3.4 recommends. Linux's `r8169` was read for behaviour only, never copied.

## Source

- `sys/dev/pci/if_rge.c` revision 1.50 and `sys/dev/pci/if_rgereg.h` revision 1.22, both of 2026/11/20 (OpenBSD `src` commit `8e1a11b4a983e2230d2ffeb4a0ef67e237d8e5f5`).
- Licence: ISC, copyright Kevin Lo. The notice is at the top of every file here that was ported (`Rtl8125Chip.cs`, `Rtl8125Chip.Phy.cs`, `Rtl8125Rings.cs`, `Rtl8125Variant.cs`). `Rtl8125Port.cs` and `Rtl8125.cs` are os.net's own.

## What was ported

- **Identification:** the variant from TxConfig's revision bits (`rge_attach`).
- **Registers:** the MAC, PHY and PCIe-PHY indirect registers and CSI, with their handshakes.
- **Setup:** reset, leaving out-of-band mode, PHY power, `rge_hw_init`, `rge_init` for one queue.
- **PHY setup:** per variant (`rge_phy_config_mac_r25`, `_r25b`, `_r25d_1`, `_r25d_2`) and the PCIe PHY tables of `if_rgereg.h`.
- **Rings:** the descriptor formats and ownership rules.
- **Padding:** the RTL8125A/B short-PTP-frame workaround (`rge_tx_offload`).
- **The tally counters:** the chip's DMA dump of `struct rge_stats` (`rge_kstat_read`), which the shell's `net` shows as `chip …` beside the driver's own counters. They count from power-on: a MAC reset, and so a reload, does not clear them.

The RTL8126 and RTL8127, which `rge` also drives under other PCI IDs, are left out.

## What was not ported: the microcode

`rge` loads MAC and PHY patches (`rge_mac_config_mcu`, `rge_phy_config_mcu`). Since 2026-10-13 they live in `sys/dev/microcode/rge/rgemcode.h`, installed as `/etc/firmware/rge-*`. Before that, the same tables sat in `if_rgereg.h` under the file's ISC header.

OpenBSD's own split put them under Realtek's notice, with its `rge-license`: "Copyright (c) 2011-2013, Realtek Semiconductor Corporation. Permission is hereby granted for the distribution of this firmware data in hexadecimal or equivalent format, provided this copyright notice is accompanying it."

That grants redistribution only. It is not an open-source licence with no further conditions (OS-Plan.md §5.4), and it is the same terms as `linux-firmware`'s `rtl_nic` files. So whether os.net carries them is the user's decision (Hardware-Plan.md §8).

Until that decision:

- The driver clears the MAC MCU's breakpoints, as `rge` does before loading, and loads nothing.
- The PHY runs whatever code it has: its ROM, or a patch firmware or another OS loaded since power-on.
- The driver logs the PHY's code version beside the version `rge`'s patch would leave.

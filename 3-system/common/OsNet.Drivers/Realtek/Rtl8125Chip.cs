// Ported from OpenBSD's rge(4) (README.md here): if_rge.c 1.50, if_rgereg.h 1.22.
//
// Copyright (c) 2019, 2020, 2023-2026
//	Kevin Lo <kevlo@openbsd.org>
//
// Permission to use, copy, modify, and distribute this software for any
// purpose with or without fee is hereby granted, provided that the above
// copyright notice and this permission notice appear in all copies.
//
// THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES
// WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF
// MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR
// ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES
// WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
// ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF
// OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.

using System;
using System.Buffers.Binary;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Realtek
{
    /// <summary>The function's PCI configuration space, as far as the chip's setup writes it.</summary>
    public interface IPciConfiguration
    {
        uint Read32(int offset);
        void Write32(int offset, uint value);
    }

    /// <summary>
    /// An RTL8125's registers and its setup, ported from rge(4): the MAC's, the PHY's and the PCIe PHY's indirect
    /// registers, reset, leaving out-of-band mode, PHY setup per variant, and <c>rge_init</c>'s programming of the rings,
    /// filters and interrupts. No microcode is loaded: rge's MAC and PHY patch tables are Realtek's, under a licence that
    /// only permits redistribution (Hardware-Plan.md §8), so the chip runs the code it has.
    /// </summary>
    /// <remarks>Not thread-safe: the indirect registers are an address write and a data read. Its owner serialises calls.</remarks>
    public sealed partial class Rtl8125Chip
    {
        // Registers (if_rgereg.h).
        internal const uint Mac0 = 0x0000, Mac4 = 0x0004, Mar0 = 0x0008, Mar4 = 0x000c, TallyLow = 0x0010, TallyHigh = 0x0014;
        internal const uint TxDescriptorsLow = 0x0020, TxDescriptorsHigh = 0x0024;
        internal const uint IntConfig0 = 0x0034, Command = 0x0037, InterruptMask = 0x0038, InterruptStatus = 0x003c;
        internal const uint TxConfig = 0x0040, RxConfig = 0x0044, TimerCount = 0x0048, EepromCommand = 0x0050;
        internal const uint Config1 = 0x0052, Config2 = 0x0053, Config3 = 0x0054, Config5 = 0x0056, TxDescriptorFetch = 0x0057;
        internal const uint TimerInterrupt0 = 0x0058, TimerInterrupt1 = 0x005c, TimerInterrupt2 = 0x008c, TimerInterrupt3 = 0x00f4;
        internal const uint CsiData = 0x0064, CsiAddress = 0x0068, PhyStatus = 0x006c, PowerManagement = 0x006f;
        internal const uint PcieOcp = 0x0080, TxStart = 0x0090, MacOcp = 0x00b0, PhyOcp = 0x00b8;
        internal const uint Dllpr = 0x00d0, TwiCommand = 0x00d2, McuCommand = 0x00d3, RxMaxSize = 0x00da, CPlusCommand = 0x00e0;
        internal const uint InterruptModeration = 0x00e2, RxDescriptorsLow = 0x00e4, RxDescriptorsHigh = 0x00e8, Ppsw = 0x00f2;
        internal const uint InterruptMitigation0 = 0x0a00, BackupMac0 = 0x19e0, BackupMac4 = 0x19e4;
        internal const uint RssControl = 0x4500, RxQueueControl = 0x4800, EeeTxIdleTimer = 0x6048;

        internal const byte CommandTxEnable = 0x04, CommandRxEnable = 0x08, CommandReset = 0x10, CommandStopRequest = 0x80;
        internal const byte EepromWriteConfig = 0xc0;
        internal const uint RxAcceptAll = 0x01, RxAcceptMine = 0x02, RxAcceptMulticast = 0x04, RxAcceptBroadcast = 0x08, RxAcceptRunt = 0x10, RxAcceptErrors = 0x20;
        internal const uint OcpBusy = 0x80000000, TallyDump = 0x08;

        // Interrupt status bits (RGE_ISR_*); the set enabled is rge's RGE_INTRS, without timer moderation.
        public const uint InterruptRxOk = 0x0001, InterruptRxError = 0x0002, InterruptTxOk = 0x0004, InterruptTxError = 0x0008;
        /// <summary>Status only, not enabled: the chip found no free receive descriptor, or its receive FIFO overflowed.</summary>
        public const uint InterruptRxUnavailable = 0x0010, InterruptRxFifoOverflow = 0x0040;
        public const uint InterruptLinkChange = 0x0020, InterruptTxUnavailable = 0x0080, InterruptPcsTimeout = 0x4000, InterruptSystemError = 0x8000;
        public const uint Interrupts = InterruptRxOk | InterruptRxError | InterruptTxOk | InterruptTxError | InterruptLinkChange
            | InterruptTxUnavailable | InterruptPcsTimeout | InterruptSystemError;

        // Clause 22 registers through the PHY's OCP window (<c>rge_write_phy</c>).
        private const ushort MiiControl = 0, MiiAdvertise = 4, MiiGigabitControl = 9;
        private const ushort ControlReset = 0x8000, ControlAutoNegotiate = 0x1000, ControlRestartNegotiation = 0x0200;
        private const ushort Advertise10 = 0x0020, Advertise10Full = 0x0040, Advertise100 = 0x0080, Advertise100Full = 0x0100;
        private const ushort AdvertisePause = 0x0400, AdvertiseAsymmetricPause = 0x0800;
        private const ushort Advertise1000Full = 0x0200, Advertise1000Half = 0x0100;
        /// <summary>2.5GBASE-T in PHY OCP 0xa5d4.</summary>
        private const ushort Advertise2500Full = 0x0080;

        /// <summary>rge's jumbo frame length, the most the receiver takes; longer frames than a buffer span descriptors.</summary>
        internal const int MaxFrameBytes = 16384;
        private const int JumboMtu = MaxFrameBytes - 14 - 4 - 4;

        private readonly IRegisterSpace _registers;
        private readonly Action<int> _delayMicroseconds;

        /// <param name="delayMicroseconds">Waits that long (rge's <c>DELAY</c>); a test's device answers at once and passes a no-op.</param>
        public Rtl8125Chip(IRegisterSpace registers, Action<int> delayMicroseconds)
        {
            _registers = registers;
            _delayMicroseconds = delayMicroseconds;
            TxConfigAtStart = registers.Read32(TxConfig);
            Variant = Rtl8125Variants.Identify(TxConfigAtStart);
        }

        public Rtl8125Variant Variant { get; }

        /// <summary>TxConfig as found, which holds the MAC version.</summary>
        public uint TxConfigAtStart { get; }

        /// <summary>The PHY code version read during the last PHY setup (PHY SRAM 0x801e).</summary>
        public ushort PhyCodeVersion { get; private set; }

        /// <summary>Waits for the PHY's MCU patch mode that timed out (<c>rge_patch_phy_mcu</c>); rge only prints them.</summary>
        public int PatchModeTimeouts { get; private set; }

        // ---- indirect registers ----

        public ushort ReadMacOcp(ushort register)
        {
            _registers.Write32(MacOcp, (uint)(register >> 1) << 16);
            return (ushort)_registers.Read32(MacOcp);
        }

        public void WriteMacOcp(ushort register, ushort value) => _registers.Write32(MacOcp, (uint)(register >> 1) << 16 | value | OcpBusy);

        /// <summary>A read's busy bit is set by the chip when the data is there; a write's is cleared when it is done.</summary>
        public ushort ReadPhyOcp(ushort register)
        {
            _registers.Write32(PhyOcp, (uint)(register >> 1) << 16);
            uint value = 0;
            for (int i = 0; i < 20000; i++)
            {
                Delay(1);
                value = _registers.Read32(PhyOcp);
                if ((value & OcpBusy) != 0)
                    break;
            }
            return (ushort)value;
        }

        public void WritePhyOcp(ushort register, ushort value)
        {
            _registers.Write32(PhyOcp, (uint)(register >> 1) << 16 | value | OcpBusy);
            for (int i = 0; i < 20000; i++)
            {
                Delay(1);
                if ((_registers.Read32(PhyOcp) & OcpBusy) == 0)
                    break;
            }
        }

        /// <summary>The OCP address of clause 22 register <paramref name="register"/> of the internal PHY.</summary>
        internal static ushort PhyRegister(ushort register) => (ushort)(((0x0a40 + register / 8) << 4) + (register % 8 << 1));

        public ushort ReadPhy(ushort register) => ReadPhyOcp(PhyRegister(register));

        public void WritePhy(ushort register, ushort value) => WritePhyOcp(PhyRegister(register), value);

        /// <summary>The PCIe PHY (<c>rge_write_ephy</c>).</summary>
        public void WriteEphy(ushort register, ushort value)
        {
            _registers.Write32(PcieOcp, (uint)(register & 0x7f) << 16 | OcpBusy | value);
            for (int i = 0; i < 20000; i++)
            {
                Delay(1);
                if ((_registers.Read32(PcieOcp) & OcpBusy) == 0)
                    break;
            }
            Delay(20);
        }

        public ushort ReadEphy(ushort register)
        {
            _registers.Write32(PcieOcp, (uint)(register & 0x7f) << 16);
            uint value = 0;
            for (int i = 0; i < 20000; i++)
            {
                Delay(1);
                value = _registers.Read32(PcieOcp);
                if ((value & OcpBusy) != 0)
                    break;
            }
            Delay(20);
            return (ushort)value;
        }

        /// <summary>The function's configuration space through the chip (<c>rge_write_csi</c>), all four bytes enabled.</summary>
        public void WriteCsi(uint register, uint value)
        {
            _registers.Write32(CsiData, value);
            _registers.Write32(CsiAddress, (register & 0xfff) | 0xfu << 12 | OcpBusy);
            for (int i = 0; i < 20000; i++)
            {
                Delay(1);
                if ((_registers.Read32(CsiAddress) & OcpBusy) == 0)
                    break;
            }
            Delay(20);
        }

        public uint ReadCsi(uint register)
        {
            _registers.Write32(CsiAddress, (register & 0xfff) | 0xfu << 12);
            for (int i = 0; i < 20000; i++)
            {
                Delay(1);
                if ((_registers.Read32(CsiAddress) & OcpBusy) != 0)
                    break;
            }
            Delay(20);
            return _registers.Read32(CsiData);
        }

        private void SetMac(ushort register, ushort bits) => WriteMacOcp(register, (ushort)(ReadMacOcp(register) | bits));
        private void ClearMac(ushort register, ushort bits) => WriteMacOcp(register, (ushort)(ReadMacOcp(register) & ~bits));
        private void ModifyMac(ushort register, ushort clear, ushort set) => WriteMacOcp(register, (ushort)(ReadMacOcp(register) & ~clear | set));
        private void SetPhy(ushort register, ushort bits) => WritePhyOcp(register, (ushort)(ReadPhyOcp(register) | bits));
        private void ClearPhy(ushort register, ushort bits) => WritePhyOcp(register, (ushort)(ReadPhyOcp(register) & ~bits));
        private void ModifyPhy(ushort register, ushort clear, ushort set) => WritePhyOcp(register, (ushort)(ReadPhyOcp(register) & ~clear | set));
        private void SetEphy(ushort register, ushort bits) => WriteEphy(register, (ushort)(ReadEphy(register) | bits));
        private void ClearEphy(ushort register, ushort bits) => WriteEphy(register, (ushort)(ReadEphy(register) & ~bits));
        private void Set8(uint register, byte bits) => _registers.Write8(register, (byte)(_registers.Read8(register) | bits));
        private void Clear8(uint register, byte bits) => _registers.Write8(register, (byte)(_registers.Read8(register) & ~bits));
        private void Clear16(uint register, ushort bits) => _registers.Write16(register, (ushort)(_registers.Read16(register) & ~bits));
        private void Set16(uint register, ushort bits) => _registers.Write16(register, (ushort)(_registers.Read16(register) | bits));
        private void Clear32(uint register, uint bits) => _registers.Write32(register, _registers.Read32(register) & ~bits);

        private void Delay(int microseconds) => _delayMicroseconds(microseconds);

        // ---- the station address ----

        /// <summary>
        /// The station address (<c>rge_get_macaddr</c>): the MAC registers, then the backup registers at 0x19e0 that rge
        /// prefers, unless they hold no unicast address; it is written back to the MAC registers.
        /// </summary>
        public byte[] ReadMacAddress()
        {
            var address = new byte[6];
            for (int i = 0; i < 6; i++)
                address[i] = _registers.Read8(Mac0 + (uint)i);
            uint backupLow = _registers.Read32(BackupMac0);
            ushort backupHigh = _registers.Read16(BackupMac4);
            byte[] backup = [(byte)backupLow, (byte)(backupLow >> 8), (byte)(backupLow >> 16), (byte)(backupLow >> 24), (byte)backupHigh, (byte)(backupHigh >> 8)];
            if (IsUnicast(backup))
                address = backup;
            SetMacAddress(address);
            return address;
        }

        internal static bool IsUnicast(ReadOnlySpan<byte> address)
            => (address[0] & 1) == 0 && address.IndexOfAnyExcept((byte)0) >= 0;

        public void SetMacAddress(ReadOnlySpan<byte> address)
        {
            Set8(EepromCommand, EepromWriteConfig);
            _registers.Write32(Mac0, (uint)(address[3] << 24 | address[2] << 16 | address[1] << 8 | address[0]));
            _registers.Write32(Mac4, (uint)(address[5] << 8 | address[4]));
            Clear8(EepromCommand, EepromWriteConfig);
        }

        // ---- reset and setup ----

        /// <summary>Stops the receiver and transmitter and resets the MAC (<c>rge_reset</c>).</summary>
        /// <returns>False if the reset never completed.</returns>
        public bool Reset()
        {
            Clear32(RxConfig, RxAcceptAll | RxAcceptMine | RxAcceptMulticast | RxAcceptBroadcast | RxAcceptRunt | RxAcceptErrors);
            Set8(Ppsw, 0x08);                                   // the RXDV gate
            Set8(Command, CommandStopRequest);
            Delay(200);
            for (int i = 0; i < 3000; i++)
            {
                Delay(50);
                if ((_registers.Read8(McuCommand) & 0x30) == 0x30)     // both FIFOs empty
                    break;
            }
            if (Variant != Rtl8125Variant.Rtl8125A)
            {
                for (int i = 0; i < 3000; i++)
                {
                    Delay(50);
                    if ((_registers.Read16(InterruptModeration) & 0x0103) == 0x0103)
                        break;
                }
            }
            _registers.Write8(Command, (byte)(_registers.Read8(Command) & (CommandTxEnable | CommandRxEnable)));
            _registers.Write8(Command, CommandReset);
            for (int i = 0; i < 100; i++)
            {
                Delay(100);
                if ((_registers.Read8(Command) & CommandReset) == 0)
                    return true;
            }
            return false;
        }

        /// <summary>Interrupts off and acknowledged, the timers cleared, then <see cref="Reset"/> (<c>rge_hw_reset</c>).</summary>
        public bool HardwareReset()
        {
            _registers.Write32(InterruptMask, 0);
            _registers.Write32(InterruptStatus, _registers.Read32(InterruptStatus));
            ClearTimers();
            return Reset();
        }

        private void ClearTimers()
        {
            _registers.Write32(TimerInterrupt0, 0);
            _registers.Write32(TimerInterrupt1, 0);
            _registers.Write32(TimerInterrupt2, 0);
            _registers.Write32(TimerInterrupt3, 0);
        }

        /// <summary>Takes the chip from firmware's out-of-band management (<c>rge_exit_oob</c>).</summary>
        private bool ExitOutOfBand()
        {
            WriteMacOcp(0xc0bc, 0x00ff);                        // RealWoW off
            if (!Reset())
                return false;
            Clear8(McuCommand, 0x80);
            ClearMac(0xe8de, 0x4000);
            WaitForTwi();
            WriteMacOcp(0xc0aa, 0x07d0);
            WriteMacOcp(0xc0a6, 0x01b5);
            WriteMacOcp(0xc01e, 0x5555);
            WaitForTwi();
            if ((ReadMacOcp(0xd42c) & 0x0100) != 0)
            {
                for (int i = 0; i < 100; i++)
                {
                    if ((ReadPhyOcp(0xa420) & 0x0007) == 2)
                        break;
                    Delay(1000);
                }
                ClearMac(0xd42c, 0x0100);
                if (Variant != Rtl8125Variant.Rtl8125A)
                    ClearPhy(0xa466, 0x0001);
                ClearPhy(0xa468, 0x000a);
            }
            return true;
        }

        private void WaitForTwi()
        {
            for (int i = 0; i < 10; i++)
            {
                Delay(100);
                if ((_registers.Read16(TwiCommand) & 0x0200) != 0)
                    break;
            }
        }

        private void PhyPowerOn()
        {
            Set8(PowerManagement, 0xc0);
            WritePhy(MiiControl, ControlAutoNegotiate);
            for (int i = 0; i < 100; i++)
            {
                if ((ReadPhyOcp(0xa420) & 0x0007) == 3)
                    break;
                Delay(1000);
            }
        }

        private void DisableAspmAndClockRequest()
        {
            bool unlock = (_registers.Read8(EepromCommand) & EepromWriteConfig) != EepromWriteConfig;
            if (unlock)
                Set8(EepromCommand, EepromWriteConfig);
            Clear8(Config2, 0x80);
            Clear8(Config5, 0x01);
            if (unlock)
                Clear8(EepromCommand, EepromWriteConfig);
        }

        /// <summary>
        /// <c>rge_hw_init</c>: power saving off and the MAC MCU's breakpoints cleared, which is how rge starts before
        /// loading its MAC patch; the patch itself is left out (the class remarks).
        /// </summary>
        private void HardwareInit()
        {
            DisableAspmAndClockRequest();
            Clear8(0xf1, 0x80);
            ClearMac(0xd40a, 0x0010);                           // UPS off
            DisableAspmAndClockRequest();
            WriteMacOcp(0xfc48, 0);
            for (ushort register = 0xfc28; register < 0xfc48; register += 2)
                WriteMacOcp(register, 0);
            Delay(3000);
            WriteMacOcp(0xfc26, 0);
            if (Variant == Rtl8125Variant.Rtl8125A && ReadPhyOcp(0xc416) != 0x0500)
            {
                PatchPhyMcu(true);
                WritePhyOcp(0xc416, 0);
                WritePhyOcp(0xc416, 0x0500);
                PatchPhyMcu(false);
            }
            WriteCsi(0x108, ReadCsi(0x108) | 0x00100000);       // PCIe uncorrectable error status
        }

        private void PatchPhyMcu(bool set)
        {
            if (set)
                SetPhy(0xb820, 0x0010);
            else
                ClearPhy(0xb820, 0x0010);
            for (int i = 0; i < 1000; i++)
            {
                if (((ReadPhyOcp(0xb800) & 0x0040) != 0) == set)
                    return;
                Delay(100);
            }
            PatchModeTimeouts++;
        }

        /// <summary>
        /// Brings the chip up on rings at <paramref name="rxDescriptors"/> and <paramref name="txDescriptors"/> (bus
        /// addresses, already filled) with <paramref name="macAddress"/>: <c>rge_init</c> for one queue, without VLAN
        /// stripping or multicast groups, then autonegotiation of every speed up to 2.5 Gb/s and interrupts enabled.
        /// </summary>
        /// <returns>Null when up; else what failed.</returns>
        public string Start(ReadOnlySpan<byte> macAddress, ulong rxDescriptors, ulong txDescriptors, IPciConfiguration configuration)
        {
            if (!Variant.IsSupported())
                throw new NotSupportedException($"{Variant.DisplayName()} is not driven");
            Stop();
            SetMacAddress(macAddress);
            if (!ExitOutOfBand())
                return "the reset did not complete";
            PhyPowerOn();
            HardwareInit();
            if (!HardwareReset())
                return "the reset did not complete";
            if (!ConfigurePhy())
                return "the PHY reset did not complete";

            Set8(EepromCommand, EepromWriteConfig);
            Clear8(0xf1, 0x80);
            DisableAspmAndClockRequest();
            _registers.Write16(EeeTxIdleTimer, JumboMtu + 14 + 32);
            _registers.Write32(RxDescriptorsLow, (uint)rxDescriptors);
            _registers.Write32(RxDescriptorsHigh, (uint)(rxDescriptors >> 32));
            _registers.Write32(TxDescriptorsLow, (uint)txDescriptors);
            _registers.Write32(TxDescriptorsHigh, (uint)(txDescriptors >> 32));
            _registers.Write32(RxConfig, Variant switch
            {
                Rtl8125Variant.Rtl8125A => 0x41000700u,
                Rtl8125Variant.Rtl8125B => 0x41000c00u,
                _ => 0x41200c00u,
            });
            _registers.Write32(TxConfig, 0x03000700);
            configuration.Write32(0x70c, configuration.Read32(0x70c) & ~0x3f000000u | 0x27000000);
            if (!Variant.IsRtl8125D())
                _registers.Write16(0x0382, 0x221b);
            _registers.Write32(RssControl, 0);
            _registers.Write16(RxQueueControl, (ushort)(_registers.Read16(RxQueueControl) & ~0x001c));    // one queue
            Clear8(Config1, 0x10);                              // speed down off
            WriteMacOcp(0xc140, 0xffff);
            WriteMacOcp(0xc142, 0xffff);
            SetMac(0xeb58, 0x0001);                             // descriptor format 1
            ModifyMac(0xe614, 0x0700, Variant == Rtl8125Variant.Rtl8125B ? (ushort)0x0200 : (ushort)0x0300);
            ClearMac(0xe63e, 0x0c00);                           // one transmit queue
            ModifyMac(0xe63e, 0x0030, 0x0020);
            ClearMac(0xc0b4, 0x0001);
            SetMac(0xc0b4, 0x0001);
            SetMac(0xc0b4, 0x000c);
            ModifyMac(0xeb6a, 0x00ff, 0x0033);
            ModifyMac(0xeb50, 0x03e0, 0x0040);
            ClearMac(0xe056, 0x00f0);
            _registers.Write8(TxDescriptorFetch, 0x10);
            ClearMac(0xe040, 0x1000);
            ModifyMac(0xea1c, 0x0003, 0x0001);
            WriteMacOcp(0xe0c0, Variant.IsRtl8125D() ? (ushort)0x4403 : (ushort)0x4000);
            SetMac(0xe052, 0x0060);
            ClearMac(0xe052, 0x0088);
            ModifyMac(0xd430, 0x0fff, 0x045f);
            Set8(Dllpr, 0x40 | 0x80);                          // PFM, 10M power saving
            Set8(Ppsw, 0x40);
            if (Variant == Rtl8125Variant.Rtl8125A)
                Set8(McuCommand, 0x01);
            if (!Variant.IsRtl8125D())
                ClearMac(0xe080, 0x0002);                       // EEE plus off
            ClearMac(0xea1c, 0x0004);
            SetMac(0xeb54, 0x0001);                             // clear the TCAM
            Delay(1);
            ClearMac(0xeb54, 0x0001);
            Clear16(0x1880, 0x0030);
            if (Variant != Rtl8125Variant.Rtl8125A)
                Clear8(IntConfig0, 0x01);
            ClearTimers();
            int mitigations = Variant == Rtl8125Variant.Rtl8125B ? 32 : 64;
            for (int i = 0; i < mitigations; i++)
                _registers.Write32(InterruptMitigation0 + (uint)i * 4, 0);
            SetMac(0xc0ac, 0x1f80);
            WriteMacOcp(0xe098, 0xc302);
            ClearMac(0xe032, 0x0003);
            WriteCsi(0x98, ReadCsi(0x98) & ~0x0000ff00u);
            Delay(20);
            if (Variant.IsRtl8125D())
                ModifyMac(0xe092, 0x00ff, 0x0008);
            else
                ClearMac(0xe092, 0x00ff);
            Set16(CPlusCommand, 0x0020);                        // receive checksum
            _registers.Read16(CPlusCommand);
            _registers.Write16(RxMaxSize, Variant.IsRtl8125D() ? (ushort)(MaxFrameBytes | 0x8000) : (ushort)MaxFrameBytes);
            Clear8(Ppsw, 0x08);                                 // the RXDV gate
            uint filter = _registers.Read32(RxConfig) & ~(RxAcceptAll | RxAcceptMulticast);
            _registers.Write32(RxConfig, filter | RxAcceptMine | RxAcceptBroadcast | RxAcceptMulticast);
            _registers.Write32(Mar0, 0);                        // no multicast groups
            _registers.Write32(Mar4, 0);
            DisableAspmAndClockRequest();
            Clear8(EepromCommand, EepromWriteConfig);
            Delay(10);
            Negotiate();
            _registers.Write8(Command, CommandTxEnable | CommandRxEnable);
            _registers.Write32(InterruptMask, Interrupts);
            _registers.Write32(TimerInterrupt0, 0);
            _registers.Write16(InterruptModeration, 0);
            return null;
        }

        /// <summary>Advertises every speed to 2.5 Gb/s with pause, and restarts autonegotiation (<c>rge_ifmedia_upd</c>, auto).</summary>
        private void Negotiate()
        {
            ClearPhy(0xa428, 0x0200);                           // Gigabit Lite off
            ClearPhy(0xa5ea, 0x0001);
            ushort advertise2500 = (ushort)(ReadPhyOcp(0xa5d4) | Advertise2500Full);
            WritePhy(MiiAdvertise, Advertise100Full | Advertise100 | Advertise10Full | Advertise10 | AdvertiseAsymmetricPause | AdvertisePause);
            WritePhy(MiiGigabitControl, Advertise1000Full | Advertise1000Half);
            WritePhyOcp(0xa5d4, advertise2500);
            WritePhy(MiiControl, ControlReset | ControlAutoNegotiate | ControlRestartNegotiation);
        }

        /// <summary>Receive filters off and the MAC reset (<c>rge_stop</c>'s part on the chip).</summary>
        public void Stop()
        {
            Clear32(RxConfig, RxAcceptAll | RxAcceptMine | RxAcceptMulticast | RxAcceptBroadcast | RxAcceptRunt | RxAcceptErrors);
            HardwareReset();
            ClearMac(0xc0ac, 0x1f80);
        }

        // ---- running ----

        /// <summary>Masks interrupts and takes and acknowledges their status (<c>rge_intr</c>'s start).</summary>
        public uint TakeInterrupts()
        {
            _registers.Write32(InterruptMask, 0);
            uint status = _registers.Read32(InterruptStatus);
            if (status != 0)
                _registers.Write32(InterruptStatus, status);
            return status;
        }

        public void EnableInterrupts() => _registers.Write32(InterruptMask, Interrupts);

        /// <summary>Tells the chip that transmit descriptors are ready.</summary>
        public void StartTransmit() => _registers.Write16(TxStart, 0x0001);

        public LinkStatus Link => LinkStatus.FromPhyStatus(_registers.Read16(PhyStatus));

        /// <summary>
        /// Has the chip write its tally counters (<see cref="Rtl8125Tally"/>) by DMA to <paramref name="physical"/>, 64-byte
        /// aligned, and waits up to 10 ms for it (<c>rge_kstat_read</c>).
        /// </summary>
        /// <returns>False if the receiver is off or the chip did not finish.</returns>
        public bool DumpTally(ulong physical)
        {
            byte command = _registers.Read8(Command);
            if ((command & CommandRxEnable) == 0 || command == 0xff)
                return false;
            _registers.Write32(TallyHigh, (uint)(physical >> 32));
            _registers.Read8(Command);
            _registers.Write32(TallyLow, (uint)physical);
            _registers.Write32(TallyLow, (uint)physical | TallyDump);
            for (int i = 0; i < 1000; i++)
            {
                if ((_registers.Read32(TallyLow) & TallyDump) == 0)
                    return true;
                Delay(10);
            }
            return false;
        }
    }

    /// <summary>The chip's tally counters as it dumps them (<c>struct rge_stats</c>, little-endian, 64 bytes).</summary>
    /// <remarks>The narrow ones wrap: <see cref="RxMissed"/> at 65536.</remarks>
    public readonly record struct Rtl8125Tally(ulong TxOk, ulong RxOk, ulong TxErrors, uint RxErrors, ushort RxMissed,
        ushort FrameAlignmentErrors, ulong RxUnicast, ulong RxBroadcast, uint RxMulticast, ushort TxAborted, ushort TxUnderrun)
    {
        public const int Bytes = 64;

        public static Rtl8125Tally Parse(ReadOnlySpan<byte> dump) => new(
            BinaryPrimitives.ReadUInt64LittleEndian(dump),
            BinaryPrimitives.ReadUInt64LittleEndian(dump[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(dump[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(dump[24..]),
            BinaryPrimitives.ReadUInt16LittleEndian(dump[28..]),
            BinaryPrimitives.ReadUInt16LittleEndian(dump[30..]),
            BinaryPrimitives.ReadUInt64LittleEndian(dump[40..]),
            BinaryPrimitives.ReadUInt64LittleEndian(dump[48..]),
            BinaryPrimitives.ReadUInt32LittleEndian(dump[56..]),
            BinaryPrimitives.ReadUInt16LittleEndian(dump[60..]),
            BinaryPrimitives.ReadUInt16LittleEndian(dump[62..]));
    }

    /// <summary>The link as the PHY status register reports it (<c>RGE_PHYSTAT_*</c>).</summary>
    public readonly record struct LinkStatus(bool Up, int SpeedMbps, bool FullDuplex, bool RxPause, bool TxPause)
    {
        public static LinkStatus FromPhyStatus(ushort status)
        {
            if ((status & 0x0002) == 0)
                return default;
            int speed = (status & 0x0004) != 0 ? 10 : (status & 0x0008) != 0 ? 100 : (status & 0x0010) != 0 ? 1000
                : (status & 0x0400) != 0 ? 2500 : (status & 0x1000) != 0 ? 5000 : (status & 0x4000) != 0 ? 10000 : 0;
            bool full = (status & 0x0001) != 0 || speed >= 1000;
            return new LinkStatus(true, speed, full, (status & 0x0020) != 0, (status & 0x0040) != 0);
        }

        public override string ToString() => !Up ? "link down"
            : $"link up, {SpeedMbps} Mb/s, {(FullDuplex ? "full" : "half")} duplex"
              + (RxPause || TxPause ? $", flow control {(RxPause ? "rx" : "")}{(RxPause && TxPause ? "/" : "")}{(TxPause ? "tx" : "")}" : "");
    }
}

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

namespace OsNet.Drivers.Realtek
{
    /// <summary>
    /// The PCIe PHY and the Ethernet PHY setup per variant (<c>rge_ephy_config</c>, <c>rge_phy_config</c> and
    /// <c>rge_phy_config_mac_r25*</c>), in rge's order, each without its first step, <c>rge_phy_config_mcu</c>: loading
    /// the PHY patch, which is Realtek's data (Hardware-Plan.md §8).
    /// </summary>
    public sealed partial class Rtl8125Chip
    {
        private static readonly (ushort Register, ushort Value)[] PcieRtl8125A =
        [
            (0x0004, 0xd000), (0x000a, 0x8653), (0x0023, 0xab66), (0x0020, 0x9455), (0x0021, 0x99ff), (0x0029, 0xfe04),
            (0x0044, 0xd000), (0x004a, 0x8653), (0x0063, 0xab66), (0x0060, 0x9455), (0x0061, 0x99ff), (0x0069, 0xfe04),
        ];

        private static readonly (ushort Register, ushort Value)[] PcieRtl8125B =
        [
            (0x000b, 0xa908), (0x001e, 0x20eb), (0x0022, 0x0023), (0x0002, 0x60c2), (0x0029, 0xff00), (0x004b, 0xa908),
            (0x005e, 0x28eb), (0x0062, 0x0023), (0x0042, 0x60c2), (0x0069, 0xff00),
        ];

        private void ConfigurePcie()
        {
            switch (Variant)
            {
                case Rtl8125Variant.Rtl8125A:
                    foreach ((ushort register, ushort value) in PcieRtl8125A)
                        WriteEphy(register, value);
                    WriteEphy(0x002a, (ushort)(ReadEphy(0x002a) & ~0x7000 | 0x3000));
                    ClearEphy(0x0019, 0x0040);
                    SetEphy(0x001b, 0x0e00);
                    ClearEphy(0x001b, 0x7000);
                    WriteEphy(0x0002, 0x6042);
                    WriteEphy(0x0006, 0x0014);
                    WriteEphy(0x006a, (ushort)(ReadEphy(0x006a) & ~0x7000 | 0x3000));
                    ClearEphy(0x0059, 0x0040);
                    SetEphy(0x005b, 0x0e00);
                    ClearEphy(0x005b, 0x7000);
                    WriteEphy(0x0042, 0x6042);
                    WriteEphy(0x0046, 0x0014);
                    break;
                case Rtl8125Variant.Rtl8125B:
                    foreach ((ushort register, ushort value) in PcieRtl8125B)
                        WriteEphy(register, value);
                    break;
            }
        }

        /// <returns>False if the PHY's reset did not complete within 2.5 s.</returns>
        private bool ConfigurePhy()
        {
            ConfigurePcie();
            WritePhy(MiiAdvertise, (ushort)(ReadPhy(MiiAdvertise) & ~(Advertise100Full | Advertise100 | Advertise10Full | Advertise10)));
            WritePhy(MiiGigabitControl, (ushort)(ReadPhy(MiiGigabitControl) & ~(Advertise1000Full | Advertise1000Half)));
            ClearPhy(0xa5d4, Advertise2500Full);
            WritePhy(MiiControl, ControlReset | ControlAutoNegotiate | ControlRestartNegotiation);
            bool reset = false;
            for (int i = 0; i < 2500 && !reset; i++)
            {
                reset = (ReadPhy(MiiControl) & ControlReset) == 0;
                if (!reset)
                    Delay(1000);
            }
            if (!reset)
                return false;

            WritePhyOcp(0xa436, 0x801e);
            PhyCodeVersion = ReadPhyOcp(0xa438);

            switch (Variant)
            {
                case Rtl8125Variant.Rtl8125A:
                    ConfigurePhy8125A();
                    break;
                case Rtl8125Variant.Rtl8125B:
                    ConfigurePhy8125B();
                    break;
                case Rtl8125Variant.Rtl8125D1:
                    ConfigurePhy8125D1();
                    break;
                case Rtl8125Variant.Rtl8125D2:
                    ConfigurePhy8125D2();
                    break;
            }

            ClearPhy(0xa5b4, 0x8000);
            ClearMac(0xe040, 0x0003);                           // EEE off
            if (Variant == Rtl8125Variant.Rtl8125A)
            {
                ClearMac(0xeb62, 0x0006);
                ClearPhy(0xa432, 0x0010);
            }
            else
            {
                SetPhy(0xa432, 0x0010);
            }
            ClearPhy(0xa5d0, 0x0006);
            ClearPhy(0xa6d4, 0x0001);
            ClearPhy(0xa6d8, 0x0010);
            ClearPhy(0xa428, 0x0080);
            ClearPhy(0xa4a2, 0x0200);
            ClearMac(0xe052, 0x0001);                           // advanced EEE off
            ClearPhy(0xa442, 0x3000);
            ClearPhy(0xa430, 0x8000);
            return true;
        }

        private static readonly ushort[] Rtl8125AA438 =
            [0x0043, 0x00a7, 0x00d6, 0x00ec, 0x00f6, 0x00fb, 0x00fd, 0x00ff, 0x00bb, 0x0058, 0x0029, 0x0013, 0x0009, 0x0004, 0x0002];

        private static readonly ushort[] Rtl8125AB88E =
        [
            0xc091, 0x6e12, 0xc092, 0x1214, 0xc094, 0x1516, 0xc096, 0x171b, 0xc098, 0x1b1c, 0xc09a, 0x1f1f, 0xc09c, 0x2021,
            0xc09e, 0x2224, 0xc0a0, 0x2424, 0xc0a2, 0x2424, 0xc0a4, 0x2424, 0xc018, 0x0af2, 0xc01a, 0x0d4a, 0xc01c, 0x0f26,
            0xc01e, 0x118d, 0xc020, 0x14f3, 0xc022, 0x175a, 0xc024, 0x19c0, 0xc026, 0x1c26, 0xc089, 0x6050, 0xc08a, 0x5f6e,
            0xc08c, 0x6e6e, 0xc08e, 0x6e6e, 0xc090, 0x6e12,
        ];

        private void ConfigurePhy8125A()
        {
            SetPhy(0xad4e, 0x0010);
            ModifyPhy(0xad16, 0x03ff, 0x03ff);
            ModifyPhy(0xad32, 0x003f, 0x0006);
            ClearPhy(0xac08, 0x1000);
            ClearPhy(0xac08, 0x0100);
            ModifyPhy(0xacc0, 0x0003, 0x0002);
            ModifyPhy(0xad40, 0x00e0, 0x0040);
            ModifyPhy(0xad40, 0x0007, 0x0004);
            ClearPhy(0xac14, 0x0080);
            ClearPhy(0xac80, 0x0300);
            ModifyPhy(0xac5e, 0x0007, 0x0002);
            WritePhyOcp(0xad4c, 0x00a8);
            WritePhyOcp(0xac5c, 0x01ff);
            ModifyPhy(0xac8a, 0x00f0, 0x0030);
            WritePhyOcp(0xb87c, 0x8157);
            ModifyPhy(0xb87e, 0xff00, 0x0500);
            WritePhyOcp(0xb87c, 0x8159);
            ModifyPhy(0xb87e, 0xff00, 0x0700);
            WritePhyOcp(0xb87c, 0x80a2);
            WritePhyOcp(0xb87e, 0x0153);
            WritePhyOcp(0xb87c, 0x809c);
            WritePhyOcp(0xb87e, 0x0153);

            WritePhyOcp(0xa436, 0x81b3);
            foreach (ushort value in Rtl8125AA438)
                WritePhyOcp(0xa438, value);
            for (int i = 0; i < 26; i++)
                WritePhyOcp(0xa438, 0);
            WritePhyOcp(0xa436, 0x8257);
            WritePhyOcp(0xa438, 0x020f);
            WritePhyOcp(0xa436, 0x80ea);
            WritePhyOcp(0xa438, 0x7843);

            PatchPhyMcu(true);
            ClearPhy(0xb896, 0x0001);
            ClearPhy(0xb892, 0xff00);
            for (int i = 0; i < Rtl8125AB88E.Length; i += 2)
            {
                WritePhyOcp(0xb88e, Rtl8125AB88E[i]);
                WritePhyOcp(0xb890, Rtl8125AB88E[i + 1]);
            }
            SetPhy(0xb896, 0x0001);
            PatchPhyMcu(false);

            SetPhy(0xd068, 0x2000);
            WritePhyOcp(0xa436, 0x81a2);
            SetPhy(0xa438, 0x0100);
            ModifyPhy(0xb54c, 0xff00, 0xdb00);
            ClearPhy(0xa454, 0x0001);
            SetPhy(0xa5d4, 0x0020);
            ClearPhy(0xad4e, 0x0010);
            ClearPhy(0xa86a, 0x0001);
            SetPhy(0xa442, 0x0800);
            SetPhy(0xa424, 0x0008);
        }

        private void ConfigurePhy8125B()
        {
            SetPhy(0xa442, 0x0800);
            ModifyPhy(0xac46, 0x00f0, 0x0090);
            ModifyPhy(0xad30, 0x0003, 0x0001);
            WritePhyOcp(0xb87c, 0x80f5);
            WritePhyOcp(0xb87e, 0x760e);
            WritePhyOcp(0xb87c, 0x8107);
            WritePhyOcp(0xb87e, 0x360e);
            WritePhyOcp(0xb87c, 0x8551);
            ModifyPhy(0xb87e, 0xff00, 0x0800);
            ModifyPhy(0xbf00, 0xe000, 0xa000);
            ModifyPhy(0xbf46, 0x0f00, 0x0300);
            for (int i = 0; i < 10; i++)
            {
                WritePhyOcp(0xa436, (ushort)(0x8044 + i * 6));
                WritePhyOcp(0xa438, 0x2417);
            }
            SetPhy(0xa4ca, 0x0040);
            ModifyPhy(0xbf84, 0xe000, 0xa000);
            WritePhyOcp(0xa436, 0x8170);
            ModifyPhy(0xa438, 0x2700, 0xd800);
            SetPhy(0xa424, 0x0008);
        }

        private void ConfigurePhy8125D1()
        {
            SetPhy(0xa442, 0x0800);

            PatchPhyMcu(true);
            SetPhy(0xbf96, 0x8000);
            ModifyPhy(0xbf94, 0x0007, 0x0005);
            ModifyPhy(0xbf8e, 0x3c00, 0x2800);
            ModifyPhy(0xbcd8, 0xc000, 0x4000);
            SetPhy(0xbcd8, 0xc000);
            ModifyPhy(0xbcd8, 0xc000, 0x4000);
            ModifyPhy(0xbc80, 0x001f, 0x0004);
            SetPhy(0xbc82, 0xe000);
            SetPhy(0xbc82, 0x1c00);
            ModifyPhy(0xbc80, 0x001f, 0x0005);
            ModifyPhy(0xbc82, 0x00e0, 0x0040);
            SetPhy(0xbc82, 0x001c);
            ClearPhy(0xbcd8, 0xc000);
            ModifyPhy(0xbcd8, 0xc000, 0x8000);
            ClearPhy(0xbcd8, 0xc000);
            ClearPhy(0xbd70, 0x0100);
            SetPhy(0xa466, 0x0002);
            WritePhyOcp(0xa436, 0x836a);
            ClearPhy(0xa438, 0xff00);
            PatchPhyMcu(false);

            WritePhyOcp(0xb87c, 0x832c);
            ModifyPhy(0xb87e, 0xff00, 0x0500);
            ModifyPhy(0xb106, 0x0700, 0x0100);
            ModifyPhy(0xb206, 0x0700, 0x0200);
            ModifyPhy(0xb306, 0x0700, 0x0300);
            WritePhyOcp(0xb87c, 0x80cb);
            ModifyPhy(0xb87e, 0xff00, 0x0300);
            WritePhyOcp(0xbcf4, 0x0000);
            WritePhyOcp(0xbcf6, 0x0000);
            WritePhyOcp(0xbc12, 0x0000);
            WritePhyOcp(0xb87c, 0x844d);
            ModifyPhy(0xb87e, 0xff00, 0x0200);

            WritePhyOcp(0xb87c, 0x8feb);
            ModifyPhy(0xb87e, 0xff00, 0x0100);
            WritePhyOcp(0xb87c, 0x8fe9);
            ModifyPhy(0xb87e, 0xff00, 0x0600);

            ModifyPhy(0xac7e, 0x01fc, 0x00b4);
            WritePhyOcp(0xb87c, 0x8105);
            ModifyPhy(0xb87e, 0xff00, 0x7a00);
            WritePhyOcp(0xb87c, 0x8117);
            ModifyPhy(0xb87e, 0xff00, 0x3a00);
            WritePhyOcp(0xb87c, 0x8103);
            ModifyPhy(0xb87e, 0xff00, 0x7400);
            WritePhyOcp(0xb87c, 0x8115);
            ModifyPhy(0xb87e, 0xff00, 0x3400);
            ClearPhy(0xad40, 0x0030);
            ModifyPhy(0xad66, 0x000f, 0x0007);
            ModifyPhy(0xad68, 0xf000, 0x8000);
            ModifyPhy(0xad68, 0x0f00, 0x0500);
            ModifyPhy(0xad68, 0x000f, 0x0002);
            ModifyPhy(0xad6a, 0xf000, 0x7000);
            WritePhyOcp(0xac50, 0x01e8);
            WritePhyOcp(0xa436, 0x81fa);
            ModifyPhy(0xa438, 0xff00, 0x5400);
            ModifyPhy(0xa864, 0x00f0, 0x00c0);
            ModifyPhy(0xa42c, 0x00ff, 0x0002);
            WritePhyOcp(0xa436, 0x80e1);
            ModifyPhy(0xa438, 0xff00, 0x0f00);
            WritePhyOcp(0xa436, 0x80de);
            ModifyPhy(0xa438, 0xf000, 0x0700);
            SetPhy(0xa846, 0x0080);
            WritePhyOcp(0xa436, 0x80ba);
            WritePhyOcp(0xa438, 0x8a04);
            WritePhyOcp(0xa436, 0x80bd);
            ModifyPhy(0xa438, 0xff00, 0xca00);
            WritePhyOcp(0xa436, 0x80b7);
            ModifyPhy(0xa438, 0xff00, 0xb300);
            WritePhyOcp(0xa436, 0x80ce);
            WritePhyOcp(0xa438, 0x8a04);
            WritePhyOcp(0xa436, 0x80d1);
            ModifyPhy(0xa438, 0xff00, 0xca00);
            WritePhyOcp(0xa436, 0x80cb);
            ModifyPhy(0xa438, 0xff00, 0xbb00);
            WritePhyOcp(0xa436, 0x80a6);
            WritePhyOcp(0xa438, 0x4909);
            WritePhyOcp(0xa436, 0x80a8);
            WritePhyOcp(0xa438, 0x05b8);
            WritePhyOcp(0xa436, 0x8200);
            ModifyPhy(0xa438, 0xff00, 0x5800);
            WritePhyOcp(0xa436, 0x8ff1);
            WritePhyOcp(0xa438, 0x7078);
            WritePhyOcp(0xa436, 0x8ff3);
            WritePhyOcp(0xa438, 0x5d78);
            WritePhyOcp(0xa436, 0x8ff5);
            WritePhyOcp(0xa438, 0x7862);
            WritePhyOcp(0xa436, 0x8ff7);
            ModifyPhy(0xa438, 0xff00, 0x1400);

            WritePhyOcp(0xa436, 0x814c);
            WritePhyOcp(0xa438, 0x8455);
            WritePhyOcp(0xa436, 0x814e);
            WritePhyOcp(0xa438, 0x84a6);
            WritePhyOcp(0xa436, 0x8163);
            ModifyPhy(0xa438, 0xff00, 0x0600);
            WritePhyOcp(0xa436, 0x816a);
            ModifyPhy(0xa438, 0xff00, 0x0500);
            WritePhyOcp(0xa436, 0x8171);
            ModifyPhy(0xa438, 0xff00, 0x1f00);

            ModifyPhy(0xbc3a, 0x000f, 0x0006);
            for (int i = 0; i < 10; i++)
            {
                WritePhyOcp(0xa436, (ushort)(0x8064 + i * 3));
                ClearPhy(0xa438, 0x0700);
            }
            ModifyPhy(0xbfa0, 0xff70, 0x5500);
            WritePhyOcp(0xbfa2, 0x9d00);
            WritePhyOcp(0xa436, 0x8165);
            ModifyPhy(0xa438, 0x0700, 0x0200);

            WritePhyOcp(0xa436, 0x8019);
            SetPhy(0xa438, 0x0100);
            WritePhyOcp(0xa436, 0x8fe3);
            WritePhyOcp(0xa438, 0x0005);
            WritePhyOcp(0xa438, 0x0000);
            WritePhyOcp(0xa438, 0x00ed);
            WritePhyOcp(0xa438, 0x0502);
            WritePhyOcp(0xa438, 0x0b00);
            WritePhyOcp(0xa438, 0xd401);
            ModifyPhy(0xa438, 0xff00, 0x2900);

            WritePhyOcp(0xa436, 0x8018);
            ModifyPhy(0xa438, 0xff00, 0x1700);

            WritePhyOcp(0xa436, 0x815b);
            ModifyPhy(0xa438, 0xff00, 0x1700);

            ClearPhy(0xa4e0, 0x8000);
            ClearPhy(0xa5d4, 0x0020);
            ClearPhy(0xa654, 0x0800);
            SetPhy(0xa430, 0x1001);
            SetPhy(0xa442, 0x0080);
        }

        private void ConfigurePhy8125D2()
        {
            SetPhy(0xa442, 0x0800);

            PatchPhyMcu(true);
            ModifyPhy(0xbcd8, 0xc000, 0x4000);
            SetPhy(0xbcd8, 0xc000);
            ModifyPhy(0xbcd8, 0xc000, 0x4000);
            ModifyPhy(0xbc80, 0x001f, 0x0004);
            SetPhy(0xbc82, 0xe000);
            SetPhy(0xbc82, 0x1c00);
            ModifyPhy(0xbc80, 0x001f, 0x0005);
            ModifyPhy(0xbc82, 0x00e0, 0x0040);
            SetPhy(0xbc82, 0x001c);
            ClearPhy(0xbcd8, 0xc000);
            ModifyPhy(0xbcd8, 0xc000, 0x8000);
            ClearPhy(0xbcd8, 0xc000);
            PatchPhyMcu(false);

            ModifyPhy(0xac7e, 0x01fc, 0x00b4);
            WritePhyOcp(0xb87c, 0x8105);
            ModifyPhy(0xb87e, 0xff00, 0x7a00);
            WritePhyOcp(0xb87c, 0x8117);
            ModifyPhy(0xb87e, 0xff00, 0x3a00);
            WritePhyOcp(0xb87c, 0x8103);
            ModifyPhy(0xb87e, 0xff00, 0x7400);
            WritePhyOcp(0xb87c, 0x8115);
            ModifyPhy(0xb87e, 0xff00, 0x3400);
            WritePhyOcp(0xb87c, 0x8feb);
            ModifyPhy(0xb87e, 0xff00, 0x0500);
            WritePhyOcp(0xb87c, 0x8fea);
            ModifyPhy(0xb87e, 0xff00, 0x0700);
            WritePhyOcp(0xb87c, 0x80d6);
            ModifyPhy(0xb87e, 0xff00, 0xef00);
            ClearPhy(0xa5d4, 0x0020);
            ClearPhy(0xa654, 0x0800);
            ClearPhy(0xa448, 0x0400);
            ClearPhy(0xa586, 0x0400);
            SetPhy(0xa430, 0x1001);
            SetPhy(0xa442, 0x0080);
        }
    }
}

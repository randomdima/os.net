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
    /// <summary>The chip behind a Realtek 2.5 GbE function, as its MAC version names it (rge(4)'s <c>rge_mac_type</c>).</summary>
    public enum Rtl8125Variant
    {
        /// <summary>A MAC version rge(4) does not know.</summary>
        Unknown,
        /// <summary>RTL8125A, MAC version 0x609 (rge's MAC_R25).</summary>
        Rtl8125A,
        /// <summary>RTL8125B, 0x641 (MAC_R25B).</summary>
        Rtl8125B,
        /// <summary>RTL8125D, 0x688 (MAC_R25D_1).</summary>
        Rtl8125D1,
        /// <summary>RTL8125D, 0x689 (MAC_R25D_2).</summary>
        Rtl8125D2,
        /// <summary>RTL8126 (5 GbE), 0x649 or 0x64a: rge drives it, this driver does not.</summary>
        Rtl8126,
        /// <summary>RTL8127 (10 GbE), 0x6c9: rge drives it, this driver does not.</summary>
        Rtl8127,
    }

    public static class Rtl8125Variants
    {
        /// <summary>TxConfig's hardware revision bits (<c>RGE_TXCFG_HWREV</c>).</summary>
        public const uint HardwareRevisionMask = 0x7cf00000;

        /// <summary>The variant whose MAC version <paramref name="txConfig"/>'s revision bits name (<c>rge_attach</c>).</summary>
        public static Rtl8125Variant Identify(uint txConfig) => (txConfig & HardwareRevisionMask) switch
        {
            0x60900000 => Rtl8125Variant.Rtl8125A,
            0x64100000 => Rtl8125Variant.Rtl8125B,
            0x68800000 => Rtl8125Variant.Rtl8125D1,
            0x68900000 => Rtl8125Variant.Rtl8125D2,
            0x64900000 or 0x64a00000 => Rtl8125Variant.Rtl8126,
            0x6c900000 => Rtl8125Variant.Rtl8127,
            _ => Rtl8125Variant.Unknown,
        };

        /// <summary>The MAC version as Realtek and Linux print it: 0x641 for an RTL8125B.</summary>
        public static uint MacVersion(uint txConfig) => (txConfig & HardwareRevisionMask) >> 20;

        public static bool IsSupported(this Rtl8125Variant variant)
            => variant is Rtl8125Variant.Rtl8125A or Rtl8125Variant.Rtl8125B or Rtl8125Variant.Rtl8125D1 or Rtl8125Variant.Rtl8125D2;

        public static bool IsRtl8125D(this Rtl8125Variant variant) => variant is Rtl8125Variant.Rtl8125D1 or Rtl8125Variant.Rtl8125D2;

        public static string DisplayName(this Rtl8125Variant variant) => variant switch
        {
            Rtl8125Variant.Rtl8125A => "RTL8125A",
            Rtl8125Variant.Rtl8125B => "RTL8125B",
            Rtl8125Variant.Rtl8125D1 or Rtl8125Variant.Rtl8125D2 => "RTL8125D",
            Rtl8125Variant.Rtl8126 => "RTL8126",
            Rtl8125Variant.Rtl8127 => "RTL8127",
            _ => "unknown",
        };

        /// <summary>
        /// The PHY code version rge(4) leaves in PHY SRAM 0x801e after loading its PHY patch (<c>RGE_MAC_*_RCODE_VER</c>);
        /// a PHY that reports it already runs that patch (loaded by firmware, or by another OS since power-on).
        /// </summary>
        public static ushort PatchedPhyCodeVersion(this Rtl8125Variant variant) => variant switch
        {
            Rtl8125Variant.Rtl8125A => 0x0b33,
            Rtl8125Variant.Rtl8125B => 0x0b99,
            Rtl8125Variant.Rtl8125D1 => 0x0027,
            Rtl8125Variant.Rtl8125D2 => 0x0031,
            _ => 0,
        };
    }
}

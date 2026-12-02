using System;

namespace OsNet.Drivers.Amd.Interrupts
{
    /// <summary>
    /// One interrupt vector from the IH ring: 32 bytes, decoded as <c>amdgpu_ih.c</c> <c>amdgpu_ih_decode_iv_helper()</c>
    /// does for Vega and later.
    /// </summary>
    public readonly struct IvEntry
    {
        public const int Bytes = 32;

        public uint ClientId { get; init; }
        public uint SourceId { get; init; }
        public uint RingId { get; init; }
        public uint Vmid { get; init; }
        /// <summary>Set when <see cref="Vmid"/> is MMHUB's, clear when it is the graphics hub's.</summary>
        public bool VmidSource { get; init; }
        /// <summary>The IH's 48-bit timestamp.</summary>
        public ulong Timestamp { get; init; }
        public bool TimestampSource { get; init; }
        public uint Pasid { get; init; }
        public uint NodeId { get; init; }
        public uint Data0 { get; init; }
        public uint Data1 { get; init; }
        public uint Data2 { get; init; }
        public uint Data3 { get; init; }

        public static IvEntry Decode(ReadOnlySpan<uint> dw) => new()
        {
            ClientId = dw[0] & 0xFF,
            SourceId = (dw[0] >> 8) & 0xFF,
            RingId = (dw[0] >> 16) & 0xFF,
            Vmid = (dw[0] >> 24) & 0xF,
            VmidSource = (dw[0] >> 31) != 0,
            Timestamp = dw[1] | (ulong)(dw[2] & 0xFFFF) << 32,
            TimestampSource = (dw[2] >> 31) != 0,
            Pasid = dw[3] & 0xFFFF,
            NodeId = (dw[3] >> 16) & 0xFF,
            Data0 = dw[4],
            Data1 = dw[5],
            Data2 = dw[6],
            Data3 = dw[7],
        };

        public override string ToString()
            => $"client 0x{ClientId:x2} ({IhClient.Name(ClientId)}) source 0x{SourceId:x2} ring {RingId} vmid {Vmid} timestamp {Timestamp} data 0x{Data0:x8} 0x{Data1:x8} 0x{Data2:x8} 0x{Data3:x8}";
    }

    /// <summary>The IH's client IDs on SOC21 (<c>soc15_ih_clientid.h</c> <c>enum soc21_ih_clientid</c>).</summary>
    public static class IhClient
    {
        public const uint Ih = 0x00, Athub = 0x02, Bif = 0x03, Dcn = 0x04, Isp = 0x05, Mp3 = 0x06, Rlc = 0x07, Gfx = 0x0a, Imu = 0x0b,
            Vcn1 = 0x0e, Thm = 0x0f, Vcn = 0x10, Vpe1 = 0x11, Vmc = 0x12, GrbmCp = 0x14, RomSmuio = 0x16, Df = 0x17, Vpe = 0x18,
            Pwr = 0x19, Lsdma = 0x1a, Utcl2 = 0x1b, Mp0 = 0x1e, Mp1 = 0x1f;

        public static string Name(uint client) => client switch
        {
            Ih => "IH", Athub => "ATHUB", Bif => "BIF", Dcn => "DCN", Isp => "ISP", Mp3 => "MP3", Rlc => "RLC", Gfx => "GFX",
            Imu => "IMU", Vcn1 => "VCN1", Thm => "THM", Vcn => "VCN", Vpe1 => "VPE1", Vmc => "VMC", GrbmCp => "GRBM_CP",
            RomSmuio => "ROM_SMUIO", Df => "DF", Vpe => "VPE", Pwr => "PWR", Lsdma => "LSDMA", Utcl2 => "UTCL2", Mp0 => "MP0",
            Mp1 => "MP1", _ => "?",
        };
    }
}

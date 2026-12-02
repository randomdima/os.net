using OsNet.Drivers.Amd.Discovery;

namespace OsNet.Drivers.Amd.Registers
{
    /// <summary>
    /// The registers GPU-Device-Plan.md R1's probe reads, copied by hand from Linux v7.3's headers, each cited to its line
    /// (paths under <c>drivers/gpu/drm/amd/</c>; every file AMD's MIT-style licence).
    /// </summary>
    /// <remarks>
    /// GPU-Device-Plan.md §4.1 wants registers generated from those headers, not written by hand. The generator is R5's
    /// (Tech-Debt S101); until then this file is the one place offsets are typed in, kept to what the probe reads. Names
    /// are the headers' without the <c>reg</c> prefix. Offsets and bases are in dwords.
    /// </remarks>
    public static class ProbeRegisters
    {
        /// <summary>Fixed offsets amdgpu reads before it knows any base ("consistent across all the SOCs").</summary>
        public static class Fixed
        {
            /// <summary>The carve-out's size in MiB. <c>amdgpu/amdgpu_discovery.c:142</c>.</summary>
            public const uint RCC_CONFIG_MEMSIZE = 0xde3;
            /// <summary>Bit 31: the platform firmware's init is done. <c>amdgpu/amdgpu_discovery.c:143</c>.</summary>
            public const uint MP0_SMN_C2PMSG_33 = 0x16061;
            /// <summary><c>amdgpu/amdgpu_discovery.c:141</c>.</summary>
            public const uint IP_DISCOVERY_VERSION = 0x16A00;
            /// <summary>The discovery table's place when it is not at the default offset. <c>amdgpu/amdgpu_discovery.c:148-150</c>.</summary>
            public const uint DRIVER_SCRATCH_0 = 0x94, DRIVER_SCRATCH_1 = 0x95, DRIVER_SCRATCH_2 = 0x96;
        }

        /// <summary>The PSP's mailbox (MP0 13.0.4: <c>include/asic_reg/mp/mp_13_0_4_offset.h</c>).</summary>
        public static class Mp0V13_0_4
        {
            public static readonly Register MP0_SMN_C2PMSG_33 = new("MP0_SMN_C2PMSG_33", HardwareId.Mp0, 1, 0x0061);    // :33
            /// <summary>Bit 31: the secure OS is ready for a ring command.</summary>
            public static readonly Register MP0_SMN_C2PMSG_64 = new("MP0_SMN_C2PMSG_64", HardwareId.Mp0, 1, 0x0080);    // :95
            /// <summary>The KM ring's size; non-zero while a ring exists.</summary>
            public static readonly Register MP0_SMN_C2PMSG_71 = new("MP0_SMN_C2PMSG_71", HardwareId.Mp0, 1, 0x0087);    // :109
            /// <summary>Non-zero while the secure OS is alive (<c>psp_v13_0_4_is_sos_alive()</c>).</summary>
            public static readonly Register MP0_SMN_C2PMSG_81 = new("MP0_SMN_C2PMSG_81", HardwareId.Mp0, 1, 0x0091);    // :129
        }

        /// <summary>The same for MP0 13.0.11, which <c>psp_v13_0.c</c> drives with <c>include/asic_reg/mp/mp_13_0_2_offset.h</c>: base index 0.</summary>
        public static class Mp0V13_0_2
        {
            public static readonly Register MP0_SMN_C2PMSG_33 = new("MP0_SMN_C2PMSG_33", HardwareId.Mp0, 0, 0x0061);    // :33
            public static readonly Register MP0_SMN_C2PMSG_64 = new("MP0_SMN_C2PMSG_64", HardwareId.Mp0, 0, 0x0080);    // :95
            public static readonly Register MP0_SMN_C2PMSG_71 = new("MP0_SMN_C2PMSG_71", HardwareId.Mp0, 0, 0x0087);    // :109
            public static readonly Register MP0_SMN_C2PMSG_81 = new("MP0_SMN_C2PMSG_81", HardwareId.Mp0, 0, 0x0091);    // :129
        }

        /// <summary>
        /// The SMU's mailbox: message, argument, response. For MP1 13.0.4 <c>pm/swsmu/smu13/smu_v13_0_4_ppt.c:46-53</c> (base
        /// index 1); for 13.0.11 <c>pm/swsmu/smu13/smu_v13_0.c:65-72</c> (base index 0).
        /// </summary>
        public static Register MP1_SMN_C2PMSG_66(int baseIndex) => new("MP1_SMN_C2PMSG_66", HardwareId.Mp1, baseIndex, 0x0282);
        public static Register MP1_SMN_C2PMSG_82(int baseIndex) => new("MP1_SMN_C2PMSG_82", HardwareId.Mp1, baseIndex, 0x0292);
        public static Register MP1_SMN_C2PMSG_90(int baseIndex) => new("MP1_SMN_C2PMSG_90", HardwareId.Mp1, baseIndex, 0x029a);

        /// <summary>
        /// The PMFW's flags word on the SMN (bit 0: interrupts enabled, the PMFW is up), for MP1 13.0.4 and 13.0.11:
        /// <c>MP1_Public | smnMP1_V13_0_4_FIRMWARE_FLAGS</c>, <c>pm/swsmu/inc/smu_v13_0.h:33,38</c>; the check is
        /// <c>pm/swsmu/smu13/smu_v13_0.c</c> <c>smu_v13_0_check_fw_status()</c>.
        /// </summary>
        public const uint SmnMp1FirmwareFlags = 0x03b00000 | 0x3010028;

        /// <summary>The memory hub's frame-buffer window and apertures (MMHUB 3.3: <c>include/asic_reg/mmhub/mmhub_3_3_0_offset.h</c>).</summary>
        public static class Mmhub
        {
            /// <summary>Bits 23:0, the carve-out's physical address &gt;&gt; 24 (<c>mmhub_v3_3_get_mc_fb_offset()</c>).</summary>
            public static readonly Register MMMC_VM_FB_OFFSET = new("MMMC_VM_FB_OFFSET", HardwareId.Mmhub, 1, 0x09d7);                        // :1246
            /// <summary>Bits 23:0, the carve-out's GPU address &gt;&gt; 24 (<c>mmhub_v3_3_get_fb_location()</c>).</summary>
            public static readonly Register MMMC_VM_FB_LOCATION_BASE = new("MMMC_VM_FB_LOCATION_BASE", HardwareId.Mmhub, 1, 0x09ec);          // :1290
            public static readonly Register MMMC_VM_FB_LOCATION_TOP = new("MMMC_VM_FB_LOCATION_TOP", HardwareId.Mmhub, 1, 0x09ed);            // :1292
            public static readonly Register MMMC_VM_AGP_TOP = new("MMMC_VM_AGP_TOP", HardwareId.Mmhub, 1, 0x09ee);                            // :1294
            public static readonly Register MMMC_VM_AGP_BOT = new("MMMC_VM_AGP_BOT", HardwareId.Mmhub, 1, 0x09ef);                            // :1296
            public static readonly Register MMMC_VM_AGP_BASE = new("MMMC_VM_AGP_BASE", HardwareId.Mmhub, 1, 0x09f0);                          // :1298
            /// <summary>Bits 29:0, the system aperture's ends &gt;&gt; 18 (<c>mmhub_v3_3_init_system_aperture_regs()</c>).</summary>
            public static readonly Register MMMC_VM_SYSTEM_APERTURE_LOW_ADDR = new("MMMC_VM_SYSTEM_APERTURE_LOW_ADDR", HardwareId.Mmhub, 1, 0x09f1);   // :1300
            public static readonly Register MMMC_VM_SYSTEM_APERTURE_HIGH_ADDR = new("MMMC_VM_SYSTEM_APERTURE_HIGH_ADDR", HardwareId.Mmhub, 1, 0x09f2); // :1302
            public static readonly Register MMMC_VM_MX_L1_TLB_CNTL = new("MMMC_VM_MX_L1_TLB_CNTL", HardwareId.Mmhub, 1, 0x09f3);              // :1304
            public static readonly Register MMVM_L2_CNTL = new("MMVM_L2_CNTL", HardwareId.Mmhub, 1, 0x0800);                                  // :654
            public static readonly Register MMVM_CONTEXT0_CNTL = new("MMVM_CONTEXT0_CNTL", HardwareId.Mmhub, 1, 0x0840);                      // :738

            /// <summary><c>FB_BASE</c>, <c>FB_TOP</c>, <c>FB_OFFSET</c>, <c>AGP_*</c>: bits 23:0 (<c>mmhub_3_3_0_sh_mask.h:6351-6465</c>).</summary>
            public const uint Address24Mask = 0x00FFFFFF;
            /// <summary><c>LOGICAL_ADDR</c>: bits 29:0 (<c>mmhub_3_3_0_sh_mask.h:6468</c>).</summary>
            public const uint ApertureMask = 0x3FFFFFFF;
        }

        /// <summary>The display engine (DCN 3.1.4: <c>include/asic_reg/dcn/dcn_3_1_4_offset.h</c>, fields from <c>dcn_3_1_4_sh_mask.h</c>), all base index 2.</summary>
        public static class Dcn
        {
            public const int Pipes = 4;
            /// <summary>Dwords from one HUBP's (and HUBPREQ's) registers to the next: <c>HUBP1_DCHUBP_CNTL</c> 0x6cf − <c>HUBP0_DCHUBP_CNTL</c> 0x5f3 (:3432, :3726, :4020, :4314).</summary>
            public const uint HubpStride = 0xdc;
            /// <summary>Dwords from one OTG's registers to the next: <c>OTG1_OTG_CONTROL</c> 0x1bc1 − <c>OTG0_OTG_CONTROL</c> 0x1b41 (:7856, :8068, :8280, :8492).</summary>
            public const uint OtgStride = 0x80;

            /// <summary>Power-gating domain status of pipe n's HUBP and DPP; bits 31:30 <c>DOMAIN_PGFSM_PWR_STATUS</c>, 0 when powered (sh_mask :9984).</summary>
            public static Register DOMAIN_PG_STATUS(int pipe) => new($"DOMAIN{pipe}_PG_STATUS", HardwareId.Dmu, 2, 0x0081 + (uint)pipe * 2);   // :1718-1731
            public const int PgStatusShift = 30;

            /// <summary>DCHUBBUB's view of the frame-buffer window, bits 23:0 &lt;&lt; 24 (sh_mask :16056, :16062).</summary>
            public static readonly Register DCN_VM_FB_LOCATION_BASE = new("DCN_VM_FB_LOCATION_BASE", HardwareId.Dmu, 2, 0x0475);   // :2928
            public static readonly Register DCN_VM_FB_LOCATION_TOP = new("DCN_VM_FB_LOCATION_TOP", HardwareId.Dmu, 2, 0x0476);     // :2930
            public static readonly Register DCN_VM_FB_OFFSET = new("DCN_VM_FB_OFFSET", HardwareId.Dmu, 2, 0x0477);                 // :2932

            /// <summary>Bit 0 <c>HUBP_BLANK_EN</c>, bits 7:4 <c>HUBP_VTG_SEL</c> (the OTG it follows) (sh_mask :17297, :17301).</summary>
            public static readonly Register HUBP0_DCHUBP_CNTL = new("HUBP0_DCHUBP_CNTL", HardwareId.Dmu, 2, 0x05f3);                           // :3432
            /// <summary>Bits 6:0 <c>SURFACE_PIXEL_FORMAT</c> (sh_mask :17198).</summary>
            public static readonly Register HUBP0_DCSURF_SURFACE_CONFIG = new("HUBP0_DCSURF_SURFACE_CONFIG", HardwareId.Dmu, 2, 0x05e5);       // :3406
            /// <summary>Bits 4:0 <c>SW_MODE</c>: 0 is linear (sh_mask :17216).</summary>
            public static readonly Register HUBP0_DCSURF_TILING_CONFIG = new("HUBP0_DCSURF_TILING_CONFIG", HardwareId.Dmu, 2, 0x05e7);         // :3410
            /// <summary>X bits 13:0, Y bits 29:16 (sh_mask :17225).</summary>
            public static readonly Register HUBP0_DCSURF_PRI_VIEWPORT_START = new("HUBP0_DCSURF_PRI_VIEWPORT_START", HardwareId.Dmu, 2, 0x05e9);         // :3412
            /// <summary>Width bits 13:0, height bits 29:16 (sh_mask :17230).</summary>
            public static readonly Register HUBP0_DCSURF_PRI_VIEWPORT_DIMENSION = new("HUBP0_DCSURF_PRI_VIEWPORT_DIMENSION", HardwareId.Dmu, 2, 0x05ea); // :3414
            /// <summary>Bits 13:0 <c>PITCH</c>, in pixels (sh_mask :17389).</summary>
            public static readonly Register HUBPREQ0_DCSURF_SURFACE_PITCH = new("HUBPREQ0_DCSURF_SURFACE_PITCH", HardwareId.Dmu, 2, 0x0607);                 // :3450
            public static readonly Register HUBPREQ0_DCSURF_PRIMARY_SURFACE_ADDRESS = new("HUBPREQ0_DCSURF_PRIMARY_SURFACE_ADDRESS", HardwareId.Dmu, 2, 0x060a); // :3456
            /// <summary>Bits 15:0 (sh_mask :17405).</summary>
            public static readonly Register HUBPREQ0_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH = new("HUBPREQ0_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH", HardwareId.Dmu, 2, 0x060b); // :3458
            public static readonly Register HUBPREQ0_DCSURF_SURFACE_CONTROL = new("HUBPREQ0_DCSURF_SURFACE_CONTROL", HardwareId.Dmu, 2, 0x061a);             // :3488
            public static readonly Register HUBPREQ0_DCSURF_FLIP_CONTROL = new("HUBPREQ0_DCSURF_FLIP_CONTROL", HardwareId.Dmu, 2, 0x061b);                   // :3490

            /// <summary>Bit 0 <c>OTG_MASTER_EN</c>: the timing generator runs (sh_mask :31413).</summary>
            public static readonly Register OTG0_OTG_CONTROL = new("OTG0_OTG_CONTROL", HardwareId.Dmu, 2, 0x1b41);                         // :7856
            /// <summary>Bits 14:0, the total minus one (sh_mask :31249).</summary>
            public static readonly Register OTG0_OTG_H_TOTAL = new("OTG0_OTG_H_TOTAL", HardwareId.Dmu, 2, 0x1b2a);                         // :7812
            /// <summary>Start bits 14:0, end bits 30:16 (sh_mask :31252).</summary>
            public static readonly Register OTG0_OTG_H_BLANK_START_END = new("OTG0_OTG_H_BLANK_START_END", HardwareId.Dmu, 2, 0x1b2b);     // :7814
            public static readonly Register OTG0_OTG_V_TOTAL = new("OTG0_OTG_V_TOTAL", HardwareId.Dmu, 2, 0x1b2f);                         // :7822
            public static readonly Register OTG0_OTG_V_BLANK_START_END = new("OTG0_OTG_V_BLANK_START_END", HardwareId.Dmu, 2, 0x1b36);     // :7836
            public static readonly Register OTG0_OTG_STATUS = new("OTG0_OTG_STATUS", HardwareId.Dmu, 2, 0x1b49);                           // :7866
            /// <summary>Vertical count bits 14:0, horizontal bits 30:16 (sh_mask :31463).</summary>
            public static readonly Register OTG0_OTG_STATUS_POSITION = new("OTG0_OTG_STATUS_POSITION", HardwareId.Dmu, 2, 0x1b4a);         // :7868
            /// <summary>Bits 23:0, frames since the OTG started (sh_mask :31471).</summary>
            public static readonly Register OTG0_OTG_STATUS_FRAME_COUNT = new("OTG0_OTG_STATUS_FRAME_COUNT", HardwareId.Dmu, 2, 0x1b4c);   // :7872
        }

        /// <summary>
        /// The graphics core (GC 11.0: <c>include/asic_reg/gc/gc_11_0_0_offset.h</c>): read only on request, since the core
        /// may be unpowered before the SMU's <c>EnableGfxImu</c> (GPU-Device-Bringup.md §3).
        /// </summary>
        public static class Gc
        {
            public static readonly Register GRBM_STATUS = new("GRBM_STATUS", HardwareId.Gc, 0, 0x0da4);    // :1846
            public static readonly Register CP_STAT = new("CP_STAT", HardwareId.Gc, 0, 0x0f40);            // :1970
            /// <summary>Defined in <c>amdgpu/gfx_v11_0.c:62-63</c>, not in the header.</summary>
            public static readonly Register RLC_RLCS_BOOTLOAD_STATUS = new("RLC_RLCS_BOOTLOAD_STATUS", HardwareId.Gc, 1, 0x4e7e);
        }
    }
}

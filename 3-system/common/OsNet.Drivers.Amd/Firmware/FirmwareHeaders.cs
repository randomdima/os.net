using System.Runtime.InteropServices;

#pragma warning disable IDE1006 // amdgpu's field names, so each reads against the C struct

// The container headers of amdgpu's firmware files, ported by hand from the kernel's
// drivers/gpu/drm/amd/amdgpu/amdgpu_ucode.h (Linux v7.3, AMD, MIT-style licence): only the ones the files of
// GPU-Device-Bringup.md §5 carry. Each struct nests its predecessor first, as the C does, and is read little-endian in
// place. Only these headers are read; the microcode behind them is never interpreted (LICENSE.amdgpu).
namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary><c>struct common_firmware_header</c>: the start of every file.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CommonFirmwareHeader
    {
        /// <summary>The whole file: header and images.</summary>
        public uint size_bytes;
        public uint header_size_bytes;
        public ushort header_version_major;
        public ushort header_version_minor;
        public ushort ip_version_major;
        public ushort ip_version_minor;
        public uint ucode_version;
        public uint ucode_size_bytes;
        /// <summary>From the start of the file.</summary>
        public uint ucode_array_offset_bytes;
        /// <remarks>
        /// Not a zlib CRC-32 of the ucode array in any candidate's file (GPU-Device-Plan.md §10, R6), and amdgpu never
        /// checks it; the manifest's SHA-256 is the check.
        /// </remarks>
        public uint crc32;
    }

    /// <summary><c>struct gfx_firmware_header_v1_0</c>: the F32 CP's PFP, ME and MEC.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GfxFirmwareHeaderV1_0
    {
        public CommonFirmwareHeader header;
        public uint ucode_feature_version;
        /// <summary>In dwords, from the ucode array.</summary>
        public uint jt_offset;
        /// <summary>In dwords.</summary>
        public uint jt_size;
    }

    /// <summary><c>struct rlc_firmware_header_v2_0</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RlcFirmwareHeaderV2_0
    {
        public CommonFirmwareHeader header;
        public uint ucode_feature_version;
        public uint jt_offset;
        public uint jt_size;
        public uint save_and_restore_offset;
        public uint clear_state_descriptor_offset;
        public uint avail_scratch_ram_locations;
        public uint reg_restore_list_size;
        public uint reg_list_format_start;
        public uint reg_list_format_separate_start;
        public uint starting_offsets_start;
        public uint reg_list_format_size_bytes;
        public uint reg_list_format_array_offset_bytes;
        public uint reg_list_size_bytes;
        public uint reg_list_array_offset_bytes;
        public uint reg_list_format_separate_size_bytes;
        public uint reg_list_format_separate_array_offset_bytes;
        public uint reg_list_separate_size_bytes;
        public uint reg_list_separate_array_offset_bytes;
    }

    /// <summary><c>struct rlc_firmware_header_v2_1</c>: the save/restore lists.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RlcFirmwareHeaderV2_1
    {
        public RlcFirmwareHeaderV2_0 v2_0;
        public uint reg_list_format_direct_reg_list_length;
        public uint save_restore_list_cntl_ucode_ver;
        public uint save_restore_list_cntl_feature_ver;
        public uint save_restore_list_cntl_size_bytes;
        public uint save_restore_list_cntl_offset_bytes;
        public uint save_restore_list_gpm_ucode_ver;
        public uint save_restore_list_gpm_feature_ver;
        public uint save_restore_list_gpm_size_bytes;
        public uint save_restore_list_gpm_offset_bytes;
        public uint save_restore_list_srm_ucode_ver;
        public uint save_restore_list_srm_feature_ver;
        public uint save_restore_list_srm_size_bytes;
        public uint save_restore_list_srm_offset_bytes;
    }

    /// <summary><c>struct rlc_firmware_header_v2_2</c>: the RLC's IRAM and DRAM images.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RlcFirmwareHeaderV2_2
    {
        public RlcFirmwareHeaderV2_1 v2_1;
        public uint rlc_iram_ucode_size_bytes;
        public uint rlc_iram_ucode_offset_bytes;
        public uint rlc_dram_ucode_size_bytes;
        public uint rlc_dram_ucode_offset_bytes;
    }

    /// <summary><c>struct rlc_firmware_header_v2_3</c>: RLC P and RLC V.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RlcFirmwareHeaderV2_3
    {
        public RlcFirmwareHeaderV2_2 v2_2;
        public uint rlcp_ucode_version;
        public uint rlcp_ucode_feature_version;
        public uint rlcp_ucode_size_bytes;
        public uint rlcp_ucode_offset_bytes;
        public uint rlcv_ucode_version;
        public uint rlcv_ucode_feature_version;
        public uint rlcv_ucode_size_bytes;
        public uint rlcv_ucode_offset_bytes;
    }

    /// <summary><c>struct sdma_firmware_header_v2_0</c>: SDMA 6's context (thread 0) and control (thread 1) images.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SdmaFirmwareHeaderV2_0
    {
        public CommonFirmwareHeader header;
        public uint ucode_feature_version;
        /// <summary>Starts at the ucode array.</summary>
        public uint ctx_ucode_size_bytes;
        public uint ctx_jt_offset;
        public uint ctx_jt_size;
        /// <summary>From the start of the file.</summary>
        public uint ctl_ucode_offset;
        public uint ctl_ucode_size_bytes;
        public uint ctl_jt_offset;
        public uint ctl_jt_size;
    }

    /// <summary><c>struct imu_firmware_header_v1_0</c>: the IMU's instruction and data images.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ImuFirmwareHeaderV1_0
    {
        public CommonFirmwareHeader header;
        public uint imu_iram_ucode_size_bytes;
        /// <remarks>amdgpu ignores it: the instructions start at the ucode array, the data right after them.</remarks>
        public uint imu_iram_ucode_offset_bytes;
        public uint imu_dram_ucode_size_bytes;
        /// <remarks>Ignored by amdgpu likewise.</remarks>
        public uint imu_dram_ucode_offset_bytes;
    }

    /// <summary><c>struct psp_fw_legacy_bin_desc</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PspFwLegacyBinDesc
    {
        public uint fw_version;
        public uint offset_bytes;
        public uint size_bytes;
    }

    /// <summary><c>struct psp_firmware_header_v1_0</c>, which the PSP's TOC file starts with (<c>psp_init_toc_microcode()</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PspFirmwareHeaderV1_0
    {
        public CommonFirmwareHeader header;
        /// <summary>For a TOC, only <c>fw_version</c> is read: the TOC's feature version.</summary>
        public PspFwLegacyBinDesc sos;
    }
}

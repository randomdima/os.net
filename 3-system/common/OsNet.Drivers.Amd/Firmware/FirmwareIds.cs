namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>
    /// The firmware images amdgpu hands the PSP, by <c>enum AMDGPU_UCODE_ID</c> (amdgpu_ucode.h, Linux v7.3, MIT): only the
    /// ones the candidates' files hold. The values are amdgpu's, because the PSP loads in this order
    /// (<c>psp_load_non_psp_fw()</c> walks the enum), RLC G last.
    /// </summary>
    public enum UcodeId
    {
        SdmaUcodeTh0 = 9,
        SdmaUcodeTh1 = 10,
        CpPfp = 13,
        CpMe = 14,
        CpMec1 = 26,
        /// <summary>Never loaded on these APUs: the PSP's autoload takes the MEC's jump table itself (<c>fw_load_skip_check()</c>).</summary>
        CpMec1Jt = 27,
        ImuI = 34,
        ImuD = 35,
        RlcRestoreListCntl = 41,
        RlcRestoreListGpmMem = 42,
        RlcRestoreListSrmMem = 43,
        RlcIram = 44,
        RlcDram = 45,
        RlcP = 48,
        RlcV = 49,
        RlcG = 50,
    }

    /// <summary>
    /// <c>GFX_CMD_ID_LOAD_IP_FW</c>'s firmware types (<c>enum psp_gfx_fw_type</c>, psp_gfx_if.h, Linux v7.3, MIT), as
    /// <c>psp_get_fw_type()</c> maps each <see cref="UcodeId"/>; <see cref="Toc"/> is the TOC's own.
    /// </summary>
    public enum PspFirmwareType : uint
    {
        CpMe = 1,
        CpPfp = 2,
        CpMec = 4,
        CpMecMe1 = 5,
        RlcV = 7,
        RlcG = 8,
        RlcRestoreListGpmMem = 20,
        RlcRestoreListSrmMem = 21,
        RlcRestoreListSrmCntl = 22,
        Toc = 24,
        RlcP = 25,
        RlcIram = 26,
        RlcDramBoot = 48,
        ImuI = 68,
        ImuD = 69,
        SdmaUcodeTh0 = 71,
        SdmaUcodeTh1 = 72,
    }
}

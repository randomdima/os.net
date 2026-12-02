using System;
using OsNet.Drivers.Amd.Discovery;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>What a firmware file is, which decides how its header is read.</summary>
    public enum FirmwareKind
    {
        /// <summary>The PSP's table of contents (<c>psp_*_toc.bin</c>), sent with <c>LOAD_TOC</c>.</summary>
        PspToc,
        CpPfp,
        CpMe,
        CpMec,
        Rlc,
        Imu,
        Sdma,
    }

    /// <summary>
    /// amdgpu's firmware file names, derived from IP versions as <c>amdgpu_ucode_ip_version_decode()</c> does
    /// (amdgpu_ucode.c, Linux v7.3): <c>gc_11_0_1_pfp.bin</c>, <c>psp_13_0_4_toc.bin</c>, <c>sdma_6_0_1.bin</c>. Paths are
    /// relative to the firmware directory, as in linux-firmware.
    /// </summary>
    /// <remarks>
    /// No legacy names (<c>amdgpu_ucode_legacy_naming()</c>) or kicker variants (<c>amdgpu_is_kicker_fw()</c>) apply to
    /// these IP versions or to the 780M's <c>1002:1900</c>.
    /// </remarks>
    public static class FirmwareNames
    {
        public const string Directory = "amdgpu";

        /// <summary>The discovery block whose version names a kind's file.</summary>
        public static HardwareId Block(FirmwareKind kind) => kind switch
        {
            FirmwareKind.PspToc => HardwareId.Mp0,
            FirmwareKind.Sdma => HardwareId.Sdma0,
            _ => HardwareId.Gc,
        };

        /// <summary>The file amdgpu requests for <paramref name="kind"/> on a block of <paramref name="version"/>.</summary>
        public static string For(FirmwareKind kind, IpVersion version)
        {
            string prefix = Block(kind) switch
            {
                HardwareId.Mp0 => "psp",
                HardwareId.Sdma0 => "sdma",
                _ => "gc",
            };
            // SDMA instance 0's file has no suffix (amdgpu_sdma_init_microcode()).
            string suffix = kind switch
            {
                FirmwareKind.PspToc => "_toc",
                FirmwareKind.CpPfp => "_pfp",
                FirmwareKind.CpMe => "_me",
                FirmwareKind.CpMec => "_mec",
                FirmwareKind.Rlc => "_rlc",
                FirmwareKind.Imu => "_imu",
                _ => "",
            };
            return $"{Directory}/{prefix}_{version.Major}_{version.Minor}_{version.Revision}{suffix}.bin";
        }

        /// <summary>The kind and version a name of <see cref="For"/>'s form stands for; false for any other name.</summary>
        public static bool TryParse(string path, out FirmwareKind kind, out IpVersion version)
        {
            kind = default;
            version = default;
            string prefix = Directory + "/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || !path.EndsWith(".bin", StringComparison.Ordinal))
                return false;
            string[] parts = path[prefix.Length..^".bin".Length].Split('_');
            if (parts.Length is < 4 or > 5
                || !int.TryParse(parts[1], out int major) || !int.TryParse(parts[2], out int minor) || !int.TryParse(parts[3], out int revision))
                return false;
            string suffix = parts.Length == 5 ? parts[4] : null;
            FirmwareKind? found = (parts[0], suffix) switch
            {
                ("psp", "toc") => FirmwareKind.PspToc,
                ("gc", "pfp") => FirmwareKind.CpPfp,
                ("gc", "me") => FirmwareKind.CpMe,
                ("gc", "mec") => FirmwareKind.CpMec,
                ("gc", "rlc") => FirmwareKind.Rlc,
                ("gc", "imu") => FirmwareKind.Imu,
                ("sdma", null) => FirmwareKind.Sdma,
                _ => null,
            };
            if (found == null)
                return false;
            kind = found.Value;
            version = new IpVersion(major, minor, revision);
            return For(kind, version) == path;
        }
    }
}

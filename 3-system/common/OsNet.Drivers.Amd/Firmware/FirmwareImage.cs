using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>One image <c>GFX_CMD_ID_LOAD_IP_FW</c> sends: its bytes are <see cref="Length"/> from <see cref="Offset"/> in its file.</summary>
    public readonly record struct FirmwareRegion(UcodeId Id, PspFirmwareType Type, int Offset, int Length);

    /// <summary>
    /// A firmware file with its container header read and checked as amdgpu reads it, and the images it holds for the PSP
    /// (<see cref="Regions"/>), found as <c>amdgpu_ucode_init_single_fw()</c> finds them under PSP loading.
    /// </summary>
    /// <remarks>
    /// Checked beyond amdgpu, so a wrong or damaged file stops here and never reaches the PSP: the header version is one
    /// this reads, the header is as large as its struct, and every image lies inside the file after the header.
    /// </remarks>
    public sealed class FirmwareImage
    {
        private FirmwareImage(string name, FirmwareKind kind, ReadOnlyMemory<byte> bytes, CommonFirmwareHeader header,
                              uint featureVersion, IReadOnlyList<FirmwareRegion> regions)
        {
            Name = name;
            Kind = kind;
            Bytes = bytes;
            Header = header;
            FeatureVersion = featureVersion;
            Regions = regions;
        }

        public string Name { get; }

        public FirmwareKind Kind { get; }

        public ReadOnlyMemory<byte> Bytes { get; }

        public CommonFirmwareHeader Header { get; }

        public string HeaderVersion => $"{Header.header_version_major}.{Header.header_version_minor}";

        /// <summary>The header's <c>ucode_feature_version</c>; for a TOC its <c>sos.fw_version</c>; 0 for the IMU, whose header has none.</summary>
        public uint FeatureVersion { get; }

        /// <summary>The common header's ucode array: what <c>GFX_CMD_ID_LOAD_TOC</c> sends for a TOC (<c>psp_init_toc_microcode()</c>).</summary>
        public ReadOnlyMemory<byte> Payload => Bytes.Slice((int)Header.ucode_array_offset_bytes, (int)Header.ucode_size_bytes);

        /// <summary>The images for <c>GFX_CMD_ID_LOAD_IP_FW</c>, in <see cref="UcodeId"/> order; none for a TOC.</summary>
        public IReadOnlyList<FirmwareRegion> Regions { get; }

        public ReadOnlyMemory<byte> Of(FirmwareRegion region) => Bytes.Slice(region.Offset, region.Length);

        /// <exception cref="InvalidDataException">The file is not a <paramref name="kind"/> file this reads.</exception>
        public static FirmwareImage Parse(string name, FirmwareKind kind, ReadOnlyMemory<byte> bytes)
        {
            ReadOnlySpan<byte> file = bytes.Span;
            if (file.Length < Unsafe.SizeOf<CommonFirmwareHeader>())
                throw new InvalidDataException($"{name}: {file.Length} bytes, shorter than a firmware header");
            CommonFirmwareHeader header = MemoryMarshal.Read<CommonFirmwareHeader>(file);
            // amdgpu_ucode_validate(): the only check amdgpu makes.
            if (header.size_bytes != file.Length)
                throw new InvalidDataException($"{name}: the header says {header.size_bytes} bytes, the file has {file.Length}");
            var regions = new List<FirmwareRegion>();
            int fileLength = file.Length;
            void Add(UcodeId id, PspFirmwareType type, long offset, long length)
            {
                // fw_load_skip_check(): an empty image is not sent.
                if (length != 0)
                    regions.Add(new FirmwareRegion(id, type, Within(name, header, fileLength, offset, length, id.ToString()), (int)length));
            }
            uint offset = header.ucode_array_offset_bytes;
            uint size = header.ucode_size_bytes;
            Within(name, header, fileLength, offset, size, "the ucode array");
            uint feature;
            switch (kind)
            {
                case FirmwareKind.PspToc:
                {
                    // psp_init_toc_microcode() reads a v1 header whatever its minor version.
                    var toc = Read<PspFirmwareHeaderV1_0>(name, file, header, 1, null);
                    feature = toc.sos.fw_version;
                    break;
                }
                case FirmwareKind.CpPfp or FirmwareKind.CpMe or FirmwareKind.CpMec:
                {
                    if (header.header_version_major == 2)
                        throw new InvalidDataException($"{name}: an RS64 CP image (header 2.{header.header_version_minor}); os.net drives the F32 CP only (GPU-Device-Bringup.md §2.7)");
                    var cp = Read<GfxFirmwareHeaderV1_0>(name, file, header, 1, 0);
                    feature = cp.ucode_feature_version;
                    if (kind == FirmwareKind.CpPfp)
                        Add(UcodeId.CpPfp, PspFirmwareType.CpPfp, offset, size);
                    else if (kind == FirmwareKind.CpMe)
                        Add(UcodeId.CpMe, PspFirmwareType.CpMe, offset, size);
                    else
                    {
                        long jumpTable = cp.jt_size * 4L;
                        if (jumpTable > size)
                            throw new InvalidDataException($"{name}: a jump table of {jumpTable} bytes in a ucode array of {size}");
                        Add(UcodeId.CpMec1, PspFirmwareType.CpMec, offset, size - jumpTable);
                        Add(UcodeId.CpMec1Jt, PspFirmwareType.CpMecMe1, offset + cp.jt_offset * 4L, jumpTable);
                    }
                    break;
                }
                case FirmwareKind.Rlc:
                    feature = ParseRlc(name, file, header, Add);
                    break;
                case FirmwareKind.Imu:
                {
                    // imu_v11_0_init_microcode(), amdgpu_ucode_init_single_fw(): data right after the instructions.
                    var imu = Read<ImuFirmwareHeaderV1_0>(name, file, header, 1, 0);
                    feature = 0;
                    Add(UcodeId.ImuI, PspFirmwareType.ImuI, offset, imu.imu_iram_ucode_size_bytes);
                    Add(UcodeId.ImuD, PspFirmwareType.ImuD, (long)offset + imu.imu_iram_ucode_size_bytes, imu.imu_dram_ucode_size_bytes);
                    break;
                }
                case FirmwareKind.Sdma:
                {
                    // amdgpu_sdma_init_microcode(): a v2 header holds two threads, both loaded.
                    var sdma = Read<SdmaFirmwareHeaderV2_0>(name, file, header, 2, 0);
                    feature = sdma.ucode_feature_version;
                    Add(UcodeId.SdmaUcodeTh0, PspFirmwareType.SdmaUcodeTh0, offset, sdma.ctx_ucode_size_bytes);
                    Add(UcodeId.SdmaUcodeTh1, PspFirmwareType.SdmaUcodeTh1, sdma.ctl_ucode_offset, sdma.ctl_ucode_size_bytes);
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
            regions.Sort((a, b) => a.Id.CompareTo(b.Id));
            return new FirmwareImage(name, kind, bytes, header, feature, regions);
        }

        /// <summary>
        /// amdgpu_gfx_rlc_init_microcode(): v2.0's RLC G, then what each later minor version adds when its size is
        /// non-zero. Minor versions 4 and 5 (tap delays, a second RLC) are refused: no candidate's file has them.
        /// </summary>
        private static uint ParseRlc(string name, ReadOnlySpan<byte> file, CommonFirmwareHeader header, Action<UcodeId, PspFirmwareType, long, long> add)
        {
            if (header.header_version_major != 2 || header.header_version_minor > 3)
                throw new InvalidDataException($"{name}: RLC header {header.header_version_major}.{header.header_version_minor}, not 2.0-2.3");
            var v2_0 = Read<RlcFirmwareHeaderV2_0>(name, file, header, 2, null);
            int minor = header.header_version_minor;
            if (minor >= 1)
            {
                var v2_1 = Read<RlcFirmwareHeaderV2_1>(name, file, header, 2, null);
                add(UcodeId.RlcRestoreListCntl, PspFirmwareType.RlcRestoreListSrmCntl, v2_1.save_restore_list_cntl_offset_bytes, v2_1.save_restore_list_cntl_size_bytes);
                add(UcodeId.RlcRestoreListGpmMem, PspFirmwareType.RlcRestoreListGpmMem, v2_1.save_restore_list_gpm_offset_bytes, v2_1.save_restore_list_gpm_size_bytes);
                add(UcodeId.RlcRestoreListSrmMem, PspFirmwareType.RlcRestoreListSrmMem, v2_1.save_restore_list_srm_offset_bytes, v2_1.save_restore_list_srm_size_bytes);
            }
            if (minor >= 2)
            {
                var v2_2 = Read<RlcFirmwareHeaderV2_2>(name, file, header, 2, null);
                add(UcodeId.RlcIram, PspFirmwareType.RlcIram, v2_2.rlc_iram_ucode_offset_bytes, v2_2.rlc_iram_ucode_size_bytes);
                add(UcodeId.RlcDram, PspFirmwareType.RlcDramBoot, v2_2.rlc_dram_ucode_offset_bytes, v2_2.rlc_dram_ucode_size_bytes);
            }
            if (minor == 3)
            {
                var v2_3 = Read<RlcFirmwareHeaderV2_3>(name, file, header, 2, null);
                add(UcodeId.RlcP, PspFirmwareType.RlcP, v2_3.rlcp_ucode_offset_bytes, v2_3.rlcp_ucode_size_bytes);
                add(UcodeId.RlcV, PspFirmwareType.RlcV, v2_3.rlcv_ucode_offset_bytes, v2_3.rlcv_ucode_size_bytes);
            }
            add(UcodeId.RlcG, PspFirmwareType.RlcG, header.ucode_array_offset_bytes, header.ucode_size_bytes);
            return v2_0.ucode_feature_version;
        }

        /// <summary>The header as <typeparamref name="T"/>, which the version must be (a null minor takes any) and the header as long as.</summary>
        private static T Read<T>(string name, ReadOnlySpan<byte> file, CommonFirmwareHeader header, int major, int? minor) where T : struct
        {
            if (header.header_version_major != major || (minor != null && header.header_version_minor != minor))
                throw new InvalidDataException($"{name}: header {header.header_version_major}.{header.header_version_minor}, expected {major}.{(minor == null ? "x" : minor)}");
            int size = Unsafe.SizeOf<T>();
            if (header.header_size_bytes < size || file.Length < size)
                throw new InvalidDataException($"{name}: a header of {header.header_size_bytes} bytes, shorter than its {size}-byte struct");
            return MemoryMarshal.Read<T>(file);
        }

        private static int Within(string name, CommonFirmwareHeader header, int fileLength, long offset, long length, string what)
        {
            if (offset < header.header_size_bytes || length < 0 || offset + length > fileLength)
                throw new InvalidDataException($"{name}: {what} at {offset}, {length} bytes, is not between the header's {header.header_size_bytes} bytes and the file's end ({fileLength})");
            return (int)offset;
        }
    }
}

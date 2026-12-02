using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace OsNet.Drivers.Amd.Discovery
{
    /// <summary>An IP block's version: major.minor.revision, with SOC21's variant and sub-revision (zero before table version 3).</summary>
    public readonly record struct IpVersion(int Major, int Minor, int Revision, int Variant = 0, int SubRevision = 0)
    {
        public override string ToString() => $"{Major}.{Minor}.{Revision}";
    }

    /// <summary>One instance of an IP block on a die: its version and its register bases, in dwords.</summary>
    public sealed record IpBlock(int Die, HardwareId Id, int Instance, IpVersion Version, int Harvest, IReadOnlyList<uint> Bases)
    {
        public string Name => Enum.IsDefined(Id) ? Id.ToString().ToUpperInvariant() : $"HW{(int)Id}";
    }

    /// <summary>
    /// The GPU's IP discovery table (the "binary" amdgpu reads from the top of the carve-out): which IP blocks the chip has,
    /// their versions and register bases, and the graphics core's shape. Parsed and checked as amdgpu does.
    /// </summary>
    /// <remarks>
    /// Layout from the kernel's <c>include/discovery.h</c>; the checks and the walk from <c>amdgpu/amdgpu_discovery.c</c>
    /// (<c>amdgpu_discovery_init()</c>, <c>amdgpu_discovery_table_check()</c>, <c>amdgpu_discovery_reg_base_init()</c>),
    /// Linux v7.3; both AMD, MIT-style licence. Little-endian throughout.
    /// </remarks>
    public sealed class IpDiscoveryTable
    {
        public const uint BinarySignature = 0x28211407;
        public const uint IpTableSignature = 0x53445049;         // "IPDS"
        public const uint GcTableId = 0x4347;                    // "GC"
        public const uint HarvestTableSignature = 0x56524148;    // "HARV"
        public const uint VcnTableId = 0x004E4356;               // "VCN"

        /// <summary>Where amdgpu finds the table: this far below the carve-out's end (<c>DISCOVERY_TMR_OFFSET</c>).</summary>
        public const int OffsetFromTop = 64 << 10;
        /// <summary>The bytes amdgpu reads there (<c>DISCOVERY_TMR_SIZE</c>); the table is shorter.</summary>
        public const int ReservedBytes = 10 << 10;

        private const int IpDiscovery = 0, Gc = 1, Harvest = 2, Vcn = 3;
        private const int HarvestTableBytes = 8 + 32 * 4;

        private static readonly string[] GcV1Fields =
        [
            "num_se", "num_wgp0_per_sa", "num_wgp1_per_sa", "num_rb_per_se", "num_gl2c", "num_gprs", "num_max_gs_thds",
            "gs_table_depth", "gsprim_buff_depth", "parameter_cache_depth", "double_offchip_lds_buffer", "wave_size",
            "max_waves_per_simd", "max_scratch_slots_per_cu", "lds_size", "num_sc_per_se", "num_sa_per_se", "num_packer_per_sc",
            "num_gl2a", "num_tcp_per_sa", "num_sdp_interface", "num_tcps", "num_tcp_per_wpg", "tcp_l1_size", "num_sqc_per_wgp",
            "l1_instruction_cache_size_per_sqc", "l1_data_cache_size_per_sqc", "gl1c_per_sa", "gl1c_size_per_instance",
            "gl2c_per_gpu", "tcp_size_per_cu", "tcp_cache_line_size", "instruction_cache_size_per_sqc",
            "instruction_cache_line_size", "scalar_data_cache_size_per_sqc", "scalar_data_cache_line_size", "tcc_size",
            "tcc_cache_line_size",
        ];

        private static readonly string[] GcV2Fields =
        [
            "num_se", "num_cu_per_sh", "num_sh_per_se", "num_rb_per_se", "num_tccs", "num_gprs", "num_max_gs_thds",
            "gs_table_depth", "gsprim_buff_depth", "parameter_cache_depth", "double_offchip_lds_buffer", "wave_size",
            "max_waves_per_simd", "max_scratch_slots_per_cu", "lds_size", "num_sc_per_se", "num_packer_per_sc",
            "num_tcp_per_sh", "tcp_size_per_cu", "num_sdp_interface", "num_cu_per_sqc", "instruction_cache_size_per_sqc",
            "scalar_data_cache_size_per_sqc", "tcc_size",
        ];

        private IpDiscoveryTable()
        {
        }

        /// <summary>The binary header's version.</summary>
        public int VersionMajor { get; private init; }
        public int VersionMinor { get; private init; }

        /// <summary>The table's own length (<c>binary_size</c>): what is worth keeping of the bytes read.</summary>
        public int Length { get; private init; }

        /// <summary>The IP list's version (<c>ip_discovery_header.version</c>): 3 and up carry variants and sub-revisions.</summary>
        public int IpListVersion { get; private init; }

        public IReadOnlyList<IpBlock> Blocks { get; private init; }

        /// <summary>The graphics core's shape from the GC table, field by field as <c>gc_info_v*</c> names them; empty without one.</summary>
        public IReadOnlyList<KeyValuePair<string, uint>> GcInfo { get; private init; }

        /// <summary>"major.minor" of the GC table, or null without one.</summary>
        public string GcInfoVersion { get; private init; }

        /// <summary>Blocks the harvest table says are fused off.</summary>
        public IReadOnlyList<(HardwareId Id, int Instance)> Harvested { get; private init; }

        /// <summary>The VCN table's instances with their fuse bits (codecs disabled); empty without one.</summary>
        public IReadOnlyList<(int Instance, uint Fuses)> VcnInstances { get; private init; }

        /// <summary>The first <paramref name="instance"/> of <paramref name="id"/> on any die; null if there is none.</summary>
        public IpBlock Find(HardwareId id, int instance = 0)
        {
            foreach (IpBlock block in Blocks)
            {
                if (block.Id == id && block.Instance == instance)
                    return block;
            }
            return null;
        }

        public int Count(HardwareId id)
        {
            int count = 0;
            foreach (IpBlock block in Blocks)
                count += block.Id == id ? 1 : 0;
            return count;
        }

        /// <summary>Whether <paramref name="data"/> starts like a discovery table, before any checksum.</summary>
        public static bool HasSignature(ReadOnlySpan<byte> data)
            => data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == BinarySignature;

        /// <exception cref="InvalidDataException">A signature, checksum or bound is wrong: what amdgpu refuses, and why.</exception>
        public static IpDiscoveryTable Parse(ReadOnlySpan<byte> data)
        {
            if (!HasSignature(data))
                throw new InvalidDataException("no discovery table: the binary signature is wrong");
            int major = U16(data, 4);
            int length = U16(data, 10);
            if (length < 12 || length > data.Length)
                throw new InvalidDataException($"the table claims {length} bytes, {data.Length} were read");
            if (Sum(data[10..length]) != U16(data, 8))           // everything after the checksum field
                throw new InvalidDataException("the binary checksum is wrong");
            ReadOnlySpan<byte> table = data[..length];

            int tableCount, listOffset;
            switch (major)
            {
                case 0 or 1:
                    tableCount = 6;
                    listOffset = 12;
                    break;
                case 2:
                    tableCount = U16(table, 12);
                    listOffset = 16;
                    break;
                default:
                    throw new InvalidDataException($"binary header version {major} is unknown");
            }

            (int ipOffset, ushort ipChecksum) = TableInfo(table, tableCount, listOffset, IpDiscovery);
            Check(table, ipOffset, 8, IpTableSignature, U16(table, ipOffset + 6), ipChecksum, "IP discovery");
            List<IpBlock> blocks = ParseBlocks(table, ipOffset, out int listVersion);

            (int gcOffset, ushort gcChecksum) = TableInfo(table, tableCount, listOffset, Gc);
            string gcVersion = null;
            var gcInfo = new List<KeyValuePair<string, uint>>();
            if (gcOffset != 0)
            {
                Check(table, gcOffset, 12, GcTableId, U16(table, gcOffset + 8), gcChecksum, "GC");
                int gcMajor = U16(table, gcOffset + 4);
                gcVersion = $"{gcMajor}.{U16(table, gcOffset + 6)}";
                string[] names = gcMajor == 1 ? GcV1Fields : gcMajor == 2 ? GcV2Fields : [];
                int fields = Math.Min(names.Length, ((int)U32(table, gcOffset + 8) - 12) / 4);
                for (int i = 0; i < fields; i++)
                    gcInfo.Add(new KeyValuePair<string, uint>(names[i], U32(table, gcOffset + 12 + i * 4)));
            }

            (int harvestOffset, ushort harvestChecksum) = TableInfo(table, tableCount, listOffset, Harvest);
            var harvested = new List<(HardwareId, int)>();
            if (harvestOffset != 0)
            {
                Check(table, harvestOffset, 8, HarvestTableSignature, HarvestTableBytes, harvestChecksum, "harvest");
                for (int i = 0; i < 32; i++)
                {
                    int entry = harvestOffset + 8 + i * 4;
                    if (U16(table, entry) == 0)
                        break;
                    harvested.Add(((HardwareId)U16(table, entry), table[entry + 2]));
                }
            }

            (int vcnOffset, ushort vcnChecksum) = TableInfo(table, tableCount, listOffset, Vcn);
            var vcn = new List<(int, uint)>();
            if (vcnOffset != 0)
            {
                Check(table, vcnOffset, 12, VcnTableId, (int)U32(table, vcnOffset + 8), vcnChecksum, "VCN");
                uint instances = Math.Min(U32(table, vcnOffset + 12), 4u);
                for (int i = 0; i < instances; i++)
                    vcn.Add(((int)U32(table, vcnOffset + 16 + i * 16), U32(table, vcnOffset + 20 + i * 16)));
            }

            return new IpDiscoveryTable
            {
                VersionMajor = major,
                VersionMinor = U16(table, 6),
                Length = length,
                IpListVersion = listVersion,
                Blocks = blocks,
                GcInfo = gcInfo,
                GcInfoVersion = gcVersion,
                Harvested = harvested,
                VcnInstances = vcn,
            };
        }

        /// <summary>Table <paramref name="id"/>'s place and checksum in the binary header's list; offset 0 when it is absent.</summary>
        private static (int Offset, ushort Checksum) TableInfo(ReadOnlySpan<byte> table, int tableCount, int listOffset, int id)
            => id < tableCount && listOffset + id * 8 + 8 <= table.Length ? (U16(table, listOffset + id * 8), U16(table, listOffset + id * 8 + 2)) : (0, (ushort)0);

        /// <summary>The dies' IP lists (<c>amdgpu_discovery_reg_base_init()</c>).</summary>
        private static List<IpBlock> ParseBlocks(ReadOnlySpan<byte> table, int offset, out int version)
        {
            version = U16(table, offset + 4);
            int dies = U16(table, offset + 12);
            bool wideBases = version >= 4 && (table[offset + 78] & 1) != 0;
            if (dies > 16)
                throw new InvalidDataException($"{dies} dies");
            var blocks = new List<IpBlock>();
            for (int die = 0; die < dies; die++)
            {
                int dieOffset = U16(table, offset + 14 + die * 4 + 2);
                Need(table, dieOffset, 4, "a die header");
                if (U16(table, dieOffset) != die)
                    throw new InvalidDataException($"die {die}'s header says die {U16(table, dieOffset)}");
                int count = U16(table, dieOffset + 2);
                int ip = dieOffset + 4;
                for (int i = 0; i < count; i++)
                {
                    Need(table, ip, 8, "an IP entry");
                    var id = (HardwareId)U16(table, ip);
                    int bases = table[ip + 3];
                    int baseBytes = wideBases ? 8 : 4;
                    Need(table, ip + 8, bases * baseBytes, "an IP entry's bases");
                    int revision = table[ip + 6];
                    if (id == HardwareId.Vcn)
                        revision &= 0x3F;           // bits 7:6 say whether encode or decode is disabled
                    byte packed = table[ip + 7];
                    IpVersion ipVersion = version >= 3
                        ? new IpVersion(table[ip + 4], table[ip + 5], revision, packed >> 4, packed & 0xF)
                        : new IpVersion(table[ip + 4], table[ip + 5], revision);
                    var addresses = new uint[bases];
                    for (int b = 0; b < bases; b++)
                        addresses[b] = wideBases ? (uint)BinaryPrimitives.ReadUInt64LittleEndian(table[(ip + 8 + b * 8)..]) & 0x3FFFFFFF : U32(table, ip + 8 + b * 4);
                    blocks.Add(new IpBlock(die, id, table[ip + 2], ipVersion, version >= 3 ? 0 : packed & 0xF, addresses));
                    ip += 8 + bases * baseBytes;
                }
            }
            return blocks;
        }

        private static void Check(ReadOnlySpan<byte> table, int offset, int headerBytes, uint signature, int bytes, ushort checksum, string name)
        {
            Need(table, offset, headerBytes, $"the {name} table's header");
            uint found = U32(table, offset);
            if (found != signature)
                throw new InvalidDataException($"the {name} table's signature is 0x{found:x8}, not 0x{signature:x8}");
            Need(table, offset, bytes, $"the {name} table");
            if (Sum(table.Slice(offset, bytes)) != checksum)
                throw new InvalidDataException($"the {name} table's checksum is wrong");
        }

        private static void Need(ReadOnlySpan<byte> table, int offset, int bytes, string what)
        {
            if (offset <= 0 || bytes < 0 || offset + bytes > table.Length)
                throw new InvalidDataException($"{what} lies outside the table");
        }

        /// <summary>amdgpu's checksum: the bytes' sum, kept to 16 bits.</summary>
        private static ushort Sum(ReadOnlySpan<byte> bytes)
        {
            ushort sum = 0;
            foreach (byte b in bytes)
                sum += b;
            return sum;
        }

        private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
        private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    }
}

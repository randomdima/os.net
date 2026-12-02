using System.Buffers.Binary;
using System.IO;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Kernel.HostTests
{
    /// <summary>The AMD driver's IP discovery parser (GPU-Device-Plan.md R1), on a table built here.</summary>
    public class AmdDiscoveryTests
    {
        /// <summary>
        /// A version-1 binary with one die and its IP list (list version 3, so variants and sub-revisions count): GC 11.0.1
        /// with two bases, two SDMA-less blocks, and checksums as amdgpu computes them.
        /// </summary>
        private static byte[] BuildTable(bool corruptChecksum = false)
        {
            byte[] table = new byte[512];
            const int ipOffset = 0x40;
            BinaryPrimitives.WriteUInt32LittleEndian(table, IpDiscoveryTable.BinarySignature);
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(12), ipOffset);          // table_list[IP_DISCOVERY].offset

            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(ipOffset), IpDiscoveryTable.IpTableSignature);
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(ipOffset + 4), 3);
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(ipOffset + 12), 1);      // num_dies
            const int die = ipOffset + 80;
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(ipOffset + 16), die);    // die_info[0].die_offset
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(die + 2), 3);            // num_ips
            int ip = die + 4;
            ip = Ip(table, ip, HardwareId.Gc, 0, 11, 0, 1, 0x00, [0x1260, 0xA000]);
            ip = Ip(table, ip, HardwareId.Mp1, 0, 13, 0, 4, 0x21, [0x16000, 0x243FC00]);
            ip = Ip(table, ip, HardwareId.Dmu, 0, 3, 1, 4, 0x00, [0x12, 0xC0, 0x34C0]);
            int ipEnd = ip;
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(ipOffset + 6), (ushort)(ipEnd - ipOffset));   // its size
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(14), Sum(table.AsSpan(ipOffset, ipEnd - ipOffset)));
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(10), (ushort)ipEnd);                        // binary_size
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(8), (ushort)(Sum(table.AsSpan(10, ipEnd - 10)) + (corruptChecksum ? 1 : 0)));
            return table;
        }

        private static int Ip(byte[] table, int at, HardwareId id, byte instance, byte major, byte minor, byte revision, byte packed, uint[] bases)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(at), (ushort)id);
            table[at + 2] = instance;
            table[at + 3] = (byte)bases.Length;
            table[at + 4] = major;
            table[at + 5] = minor;
            table[at + 6] = revision;
            table[at + 7] = packed;
            for (int i = 0; i < bases.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at + 8 + i * 4), bases[i]);
            return at + 8 + bases.Length * 4;
        }

        private static ushort Sum(System.ReadOnlySpan<byte> bytes)
        {
            ushort sum = 0;
            foreach (byte b in bytes)
                sum += b;
            return sum;
        }

        [Fact]
        public void ParsesBlocksVersionsAndBases()
        {
            IpDiscoveryTable table = IpDiscoveryTable.Parse(BuildTable());

            Assert.Equal(3, table.IpListVersion);
            Assert.Equal(3, table.Blocks.Count);
            IpBlock gc = table.Find(HardwareId.Gc);
            Assert.Equal(new IpVersion(11, 0, 1), gc.Version);
            Assert.Equal([0x1260u, 0xA000u], gc.Bases);
            IpBlock mp1 = table.Find(HardwareId.Mp1);
            Assert.Equal(new IpVersion(13, 0, 4, Variant: 2, SubRevision: 1), mp1.Version);
            Assert.Equal("MP1", mp1.Name);
            Assert.Equal(1, table.Count(HardwareId.Dmu));
            Assert.Null(table.Find(HardwareId.Sdma0));
            Assert.Null(table.GcInfoVersion);
            Assert.Empty(table.Harvested);
        }

        [Fact]
        public void RefusesWhatAmdgpuRefuses()
        {
            Assert.Throws<InvalidDataException>(() => IpDiscoveryTable.Parse(BuildTable(corruptChecksum: true)));
            byte[] unsigned = BuildTable();
            unsigned[0] ^= 1;
            Assert.False(IpDiscoveryTable.HasSignature(unsigned));
            Assert.Throws<InvalidDataException>(() => IpDiscoveryTable.Parse(unsigned));
            byte[] cut = BuildTable();
            Assert.Throws<InvalidDataException>(() => IpDiscoveryTable.Parse(cut.AsSpan(0, 100)));
        }

        /// <summary>The table above, parsed: GC 11.0.1, MP1 13.0.4 and DCN 3.1.4.</summary>
        public IpDiscoveryTable TableWithGcMp1AndDcn() => IpDiscoveryTable.Parse(BuildTable());

        [Fact]
        public void RegistersResolveAgainstTheirBlocksBases()
        {
            IpDiscoveryTable table = TableWithGcMp1AndDcn();
            // base 2 of DMU (0x34C0) + OTG1_OTG_CONTROL (0x1bc1), in bytes
            Register otg1 = DcnRegisters.For(table.Find(HardwareId.Dmu)).OTG_OTG_CONTROL(1);
            Assert.Equal((0x34C0u + 0x1bc1u) * 4, otg1.ByteOffset);
            Assert.Null(RegisterReader.Unreachable(otg1, 512 << 10));
            // GC's base 1 (0xA000) + RLC_RLCS_BOOTLOAD_STATUS (0x4e7e) lies beyond a 128 KiB BAR.
            Register bootload = GcRegisters.For(table.Find(HardwareId.Gc)).RLC_RLCS_BOOTLOAD_STATUS;
            Assert.Contains("beyond the 128 KiB", RegisterReader.Unreachable(bootload, 128 << 10));
            Assert.Contains("absent", RegisterReader.Unreachable(Register.Absent, 512 << 10));
        }
    }
}

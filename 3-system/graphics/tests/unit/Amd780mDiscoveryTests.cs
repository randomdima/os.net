using System.Collections.Generic;
using System.IO;
using System.Linq;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The device's own IP discovery table (<c>780m-ip-discovery.bin</c>, read on the Radeon 780M through
    /// <c>MM_INDEX</c>/<c>MM_DATA</c> on 2026-12-02, GPU-Device-Plan.md R1) through the parser and the generated registers.
    /// </summary>
    /// <remarks>
    /// The bytes are as read: the IP list's <c>id</c> (0x637E1687) reads as Unix time 2022-11-23 12:48:07 UTC, the
    /// firmware's build stamp, and nothing in the table identifies the unit.
    /// </remarks>
    public class Amd780mDiscoveryTests
    {
        private static IpDiscoveryTable Table()
        {
            using Stream stream = typeof(Amd780mDiscoveryTests).Assembly.GetManifestResourceStream("780m-ip-discovery.bin");
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return IpDiscoveryTable.Parse(bytes.ToArray());
        }

        [Fact]
        public void TheDevicesTableParsesWithItsChecksums()
        {
            IpDiscoveryTable table = Table();

            Assert.Equal((1, 1), (table.VersionMajor, table.VersionMinor));
            Assert.Equal(1212, table.Length);
            Assert.Equal(3, table.IpListVersion);
            Assert.Empty(table.Harvested);
            Assert.Empty(table.VcnInstances);
            Assert.Equal("1.2", table.GcInfoVersion);
            Dictionary<string, uint> gc = table.GcInfo.ToDictionary(f => f.Key, f => f.Value);
            Assert.Equal(1u, gc["num_se"]);
            Assert.Equal(2u, gc["num_sa_per_se"]);
            Assert.Equal(3u, gc["num_wgp0_per_sa"]);     // 6 WGPs, 12 compute units
            Assert.Equal(4u, gc["num_rb_per_se"]);
        }

        [Fact]
        public void TheDevicesVersionsAndInstances()
        {
            IpDiscoveryTable table = Table();

            Assert.Equal(new IpVersion(11, 0, 1), table.Find(HardwareId.Gc).Version);
            Assert.Equal(new IpVersion(6, 0, 1), table.Find(HardwareId.Sdma0).Version);
            Assert.Null(table.Find(HardwareId.Sdma1));
            Assert.Equal(new IpVersion(3, 0, 1), table.Find(HardwareId.Mmhub).Version);
            Assert.Equal(new IpVersion(7, 7, 0), table.Find(HardwareId.Nbif).Version);
            Assert.Equal(new IpVersion(6, 0, 1), table.Find(HardwareId.Osssys).Version);
            Assert.Equal(new IpVersion(5, 2, 1), table.Find(HardwareId.Hdp).Version);
            Assert.Equal(new IpVersion(13, 0, 4), table.Find(HardwareId.Mp0).Version);
            Assert.Equal(new IpVersion(13, 0, 4), table.Find(HardwareId.Mp1).Version);
            Assert.Equal(new IpVersion(13, 0, 7), table.Find(HardwareId.Smuio).Version);
            Assert.Equal(new IpVersion(3, 1, 4), table.Find(HardwareId.Dmu).Version);
            Assert.Equal(new IpVersion(4, 0, 2, Variant: 2), table.Find(HardwareId.Vcn).Version);
            foreach (HardwareId one in new[] { HardwareId.Gc, HardwareId.Sdma0, HardwareId.Mmhub, HardwareId.Nbif, HardwareId.Osssys,
                                               HardwareId.Hdp, HardwareId.Mp0, HardwareId.Mp1, HardwareId.Dmu, HardwareId.Vcn })
                Assert.Equal(1, table.Count(one));
            Assert.Equal(7, table.Count(HardwareId.ClkA));
            Assert.Equal(39, table.Blocks.Count);
        }

        [Fact]
        public void EveryBlockTheDriverUsesHasDefinitions()
        {
            AmdRegisters regs = AmdRegisters.From(Table());

            Assert.NotNull(regs.Gc);
            Assert.NotNull(regs.Mmhub);
            Assert.NotNull(regs.Nbio);
            Assert.NotNull(regs.Osssys);
            Assert.NotNull(regs.Mp0);
            Assert.NotNull(regs.Mp1);
            Assert.NotNull(regs.Dcn);
            // amdgpu's fixed early offsets are these blocks' registers on the real bases.
            Assert.Equal(FixedRegisters.MP0_SMN_C2PMSG_33, regs.Mp0.MP0_SMN_C2PMSG_33.Address);
            Assert.Equal(FixedRegisters.RCC_CONFIG_MEMSIZE, regs.Nbio.RCC_DEV0_EPF0_0_RCC_CONFIG_MEMSIZE.Address);
            // Each a base from the table plus the header's offset (mmhub_3_0_1, gc_11_0_0 with gfx_v11_0.c's override,
            // osssys_6_0_0, mp_13_0_4 and smu_v13_0_4_ppt.c, dcn_3_1_4).
            Assert.Equal(0x1A000u + 0x08EC, regs.Mmhub.MMMC_VM_FB_LOCATION_BASE.Address);
            Assert.Equal(0x1A000u + 0x08D7, regs.Mmhub.MMMC_VM_FB_OFFSET.Address);
            Assert.Equal(0x1260u + 0x0DA4, regs.Gc.GRBM_STATUS.Address);
            Assert.Equal(0xA000u + 0x4E7E, regs.Gc.RLC_RLCS_BOOTLOAD_STATUS.Address);
            Assert.Equal(0x10A0u + 0x0081, regs.Osssys.IH_RB_BASE.Address);
            Assert.Equal(0x16000u + 0x0091, regs.Mp0.MP0_SMN_C2PMSG_81.Address);
            Assert.Equal(0x16000u + 0x029A, regs.Mp1.MP1_SMN_C2PMSG_90.Address);
            Assert.Equal(0x34C0u + 0x0477, regs.Dcn.DCN_VM_FB_OFFSET.Address);
            // Everything the bring-up reads lies inside the 512 KiB BAR 5.
            Assert.Null(RegisterReader.Unreachable(regs.Gc.RLC_RLCS_BOOTLOAD_STATUS, 512 << 10));
            Assert.Null(RegisterReader.Unreachable(regs.Mmhub.MMMC_VM_FB_LOCATION_BASE, 512 << 10));
        }
    }
}

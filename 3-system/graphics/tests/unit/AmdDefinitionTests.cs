using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Queues;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The AMD driver's generated definitions (GPU-Device-Plan.md R5) against values read in Linux v7.3's files by hand,
    /// cited below (paths under <c>drivers/gpu/drm/amd/</c>): a wrong source, layout or version choice in the generator
    /// shows here.
    /// </summary>
    public class AmdDefinitionTests
    {
        private static IpBlock Block(HardwareId id, int major, int minor, int revision, params uint[] bases)
            => new(0, id, 0, new IpVersion(major, minor, revision), 0, bases);

        [Fact]
        public void GraphicsCoreAndSdmaResolveAgainstTheirBases()
        {
            foreach (int revision in new[] { 1, 4 })
            {
                GcRegisters gc = GcRegisters.For(Block(HardwareId.Gc, 11, 0, revision, 0x1260, 0xA000));
                Assert.Equal(0x1260u + 0x0da4, gc.GRBM_STATUS.Address);             // gc_11_0_0_offset.h regGRBM_STATUS, base 0
                Assert.Equal(0x1260u + 0x0f40, gc.CP_STAT.Address);
                // gfx_v11_0.c:62-63 regRLC_RLCS_BOOTLOAD_STATUS_gc_11_0_1, not the header's 0x4e82
                Assert.Equal(0xA000u + 0x4e7e, gc.RLC_RLCS_BOOTLOAD_STATUS.Address);
                Assert.Equal(0xA000u + 0x5086, gc.CGTT_WD_CLK_CTRL.Address);         // gfx_v11_0.c:60-61, not in the header
                Assert.Equal(0x1260u + 0x0080, gc.SDMA_QUEUE0_RB_CNTL(0).Address);   // regSDMA0_QUEUE0_RB_CNTL, base 0
                Assert.Equal(0x1260u + 0x0680, gc.SDMA_QUEUE0_RB_CNTL(1).Address);   // SDMA1, sdma_v6_0.c SDMA1_REG_OFFSET 0x600 on
                Assert.Equal(0xA000u + 0x58ba, gc.SDMA_F32_CNTL(1).Address);         // regSDMA1_F32_CNTL, base 1
                Assert.Equal(8, gc.SCRATCH_REG_Count);
            }
            Assert.Equal(0x80000000u, GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE_MASK);
            Assert.Equal(31, GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE__SHIFT);
            Assert.Null(GcRegisters.For(Block(HardwareId.Gc, 11, 0, 0, 0x1260, 0xA000)));
            Assert.False(GcRegisters.Defines(new IpVersion(12, 0, 0)));
        }

        [Fact]
        public void MailboxesTakeTheirBaseIndexFromTheVersion()
        {
            // mp_13_0_4_offset.h: base index 1; mp_13_0_2_offset.h (13.0.11, psp_v13_0.c): base index 0. Same offsets.
            Mp0Registers psp4 = Mp0Registers.For(Block(HardwareId.Mp0, 13, 0, 4, 0x16000, 0x243FC00));
            Mp0Registers psp11 = Mp0Registers.For(Block(HardwareId.Mp0, 13, 0, 11, 0x16000, 0x243FC00));
            Assert.Equal(0x243FC00u + 0x80, psp4.MP0_SMN_C2PMSG_64.Address);
            Assert.Equal(0x243FC00u + 0x91, psp4.MP0_SMN_C2PMSG_81.Address);
            Assert.Equal(0x16000u + 0x80, psp11.MP0_SMN_C2PMSG_64.Address);
            // smu_v13_0_4_ppt.c:46-53 (base index 1) and smu_v13_0.c:65-72 (base index 0)
            Mp1Registers smu4 = Mp1Registers.For(Block(HardwareId.Mp1, 13, 0, 4, 0x16000, 0x243FC00));
            Mp1Registers smu11 = Mp1Registers.For(Block(HardwareId.Mp1, 13, 0, 11, 0x16000, 0x243FC00));
            Assert.Equal(0x243FC00u + 0x282, smu4.MP1_SMN_C2PMSG_66.Address);
            Assert.Equal(0x243FC00u + 0x29a, smu4.MP1_SMN_C2PMSG_90.Address);
            Assert.Equal(0x16000u + 0x292, smu11.MP1_SMN_C2PMSG_82.Address);
            // A base the table does not give is absent, not a wrong address.
            Assert.False(Mp0Registers.For(Block(HardwareId.Mp0, 13, 0, 4, 0x16000)).MP0_SMN_C2PMSG_64.IsPresent);
            Assert.Throws<ArgumentException>(() => Mp0Registers.For(Block(HardwareId.Mp1, 13, 0, 4, 0x16000)));
        }

        [Fact]
        public void MemoryHubInterruptsAndBusInterface()
        {
            MmhubRegisters mm = MmhubRegisters.For(Block(HardwareId.Mmhub, 3, 3, 0, 0x1A000, 0x2408800));
            Assert.Equal(0x2408800u + 0x09d7, mm.MMMC_VM_FB_OFFSET.Address);              // mmhub_3_3_0_offset.h, base 1
            Assert.Equal(0x2408800u + 0x09ec, mm.MMMC_VM_FB_LOCATION_BASE.Address);
            Assert.Equal(0x2408800u + 0x0840, mm.MMVM_CONTEXT_CNTL(0).Address);
            Assert.Equal(16, mm.MMVM_CONTEXT_CNTL_Count);
            Assert.Equal(0x00FFFFFFu, MmhubRegisters.MMMC_VM_FB_OFFSET__FB_OFFSET_MASK);
            Assert.Equal(0x3FFFFFFFu, MmhubRegisters.MMMC_VM_SYSTEM_APERTURE_LOW_ADDR__LOGICAL_ADDR_MASK);
            Assert.True(MmhubRegisters.Defines(new IpVersion(3, 4, 2)));
            // MMHUB 3.0.1, the 780M's: mmhub_3_0_1_offset.h:1668 and :1034, base 1, 0x100 dwords below 3.3's
            MmhubRegisters mm301 = MmhubRegisters.For(Block(HardwareId.Mmhub, 3, 0, 1, 0x13200, 0x1A000));
            Assert.Equal(0x1A000u + 0x08ec, mm301.MMMC_VM_FB_LOCATION_BASE.Address);
            Assert.Equal(0x1A000u + 0x0700, mm301.MMVM_L2_CNTL.Address);
            Assert.False(MmhubRegisters.Defines(new IpVersion(3, 0, 2)));

            // osssys_6_0_0 and osssys_6_1_0 differ: IH_RB_BASE 0x81 against 0x83 (GPU-Device-Bringup.md §6)
            Assert.Equal(0x4260u + 0x81, OsssysRegisters.For(Block(HardwareId.Osssys, 6, 0, 1, 0x4260)).IH_RB_BASE.Address);
            Assert.Equal(0x4260u + 0x83, OsssysRegisters.For(Block(HardwareId.Osssys, 6, 1, 0, 0x4260)).IH_RB_BASE.Address);

            // nbio_7_7_0_offset.h: RCC_CONFIG_MEMSIZE 0xc3 at base 2; amdgpu reads it at 0xde3 before any base is known,
            // which is that with NBIO's base 2 at 0xd20, as include/navi10_ip_offset.h has it.
            NbioRegisters nbio = NbioRegisters.For(Block(HardwareId.Nbif, 7, 7, 0, 0, 0x14, 0xD20));
            Assert.Equal(FixedRegisters.RCC_CONFIG_MEMSIZE, nbio.RCC_DEV0_EPF0_0_RCC_CONFIG_MEMSIZE.Address);
        }

        [Fact]
        public void DisplayPipesAreUnitsOfAFamily()
        {
            DcnRegisters d = DcnRegisters.For(Block(HardwareId.Dmu, 3, 1, 4, 0x12, 0xC0, 0x34C0));
            Assert.Equal(0x34C0u + 0x1bc1, d.OTG_OTG_CONTROL(1).Address);                 // dcn_3_1_4_offset.h regOTG1_OTG_CONTROL
            Assert.Equal(0x34C0u + 0x0887, d.HUBP_DCHUBP_CNTL(3).Address);
            Assert.Equal(0x34C0u + 0x07bf, d.HUBPREQ_DCSURF_SURFACE_PITCH(2).Address);
            Assert.Equal(0x34C0u + 0x0087, d.DOMAIN_PG_STATUS(3).Address);
            Assert.Equal(0x34C0u + 0x008a, d.DOMAIN_PG_STATUS(16).Address);              // domains 4-15 do not exist
            Assert.False(d.DOMAIN_PG_STATUS(4).IsPresent);
            Assert.Equal(4, d.OTG_OTG_CONTROL_Count);
            Assert.Equal(1u, DcnRegisters.OTG_OTG_CONTROL__OTG_MASTER_EN_MASK);
            Assert.Equal(0xC0000000u, DcnRegisters.DOMAIN_PG_STATUS__DOMAIN_PGFSM_PWR_STATUS_MASK);
            Assert.Equal(4, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_VTG_SEL__SHIFT);
        }

        [Fact]
        public void FixedOffsetsAndSmnAddresses()
        {
            // amdgpu_discovery.c:141-150
            Assert.Equal(0x16A00u, FixedRegisters.IP_DISCOVERY_VERSION);
            Assert.Equal(0x16061u, FixedRegisters.MP0_SMN_C2PMSG_33);
            Assert.Equal(0x96u, FixedRegisters.DRIVER_SCRATCH_2);
            // pm/swsmu/inc/smu_v13_0.h:33,38: the PMFW flags' SMN address is 0x03B10028 (R1's correction of Bringup)
            Assert.Equal(0x03B10028u, SmnAddresses.MP1_Public | SmnAddresses.smnMP1_V13_0_4_FIRMWARE_FLAGS);
            Assert.Equal(1u, Mp1Registers.MP1_FIRMWARE_FLAGS__INTERRUPTS_ENABLED_MASK);
        }

        [Fact]
        public void Pm4OpcodesAndLayouts()
        {
            // amdgpu/nvd.h
            Assert.Equal(0x10, Pm4.Opcode.NOP);
            Assert.Equal(0x37, Pm4.Opcode.WRITE_DATA);
            Assert.Equal(0x3F, Pm4.Opcode.INDIRECT_BUFFER);
            Assert.Equal(0x49, Pm4.Opcode.RELEASE_MEM);
            Assert.Equal(0x58, Pm4.Opcode.ACQUIRE_MEM);
            Assert.Equal(0x76, Pm4.Opcode.SET_SH_REG);
            Assert.Equal(0x2c00u, Pm4.RegisterWindow.SET_SH_REG_START);
            // nvd.h PACKET3(op, n): type 3 at bits 31:30, the opcode at 15:8, the count at 29:16
            Assert.Equal(30, Pm4.Mec.Header.type_Shift);
            Assert.Equal(8, Pm4.Mec.Header.it_opcode_Shift);
            Assert.Equal(0x3FFF0000u, Pm4.Me.Header.count_Mask);
            Assert.Equal(1, Pm4.Pfp.Header.shader_Shift);   // PACKET3_COMPUTE's bit 1; the MEC's header has none
            // nvd.h:355-382, PACKET3_RELEASE_MEM_EVENT_TYPE (dword 1), _INT_SEL and _DATA_SEL (dword 2)
            Assert.Equal((1, 0), (Pm4.Mec.RELEASE_MEM.event_type_Dword, Pm4.Mec.RELEASE_MEM.event_type_Shift));
            Assert.Equal((2, 24), (Pm4.Mec.RELEASE_MEM.int_sel_Dword, Pm4.Mec.RELEASE_MEM.int_sel_Shift));
            Assert.Equal((2, 29), (Pm4.Me.RELEASE_MEM.data_sel_Dword, Pm4.Me.RELEASE_MEM.data_sel_Shift));
        }

        [Fact]
        public void SdmaPacketsAndQueueDescriptors()
        {
            // amdgpu/sdma_v6_0_0_pkt_open.h
            Assert.Equal(1u, Sdma.Op.COPY);
            Assert.Equal(0u, Sdma.SubOp.COPY_LINEAR);
            Assert.Equal(7, Sdma.COPY_LINEAR.Dwords);
            Assert.Equal((1, 0x3FFFFFFFu), (Sdma.COPY_LINEAR.COUNT_count_Dword, Sdma.COPY_LINEAR.COUNT_count_Mask));
            Assert.Equal((8, 0xFF00u), (Sdma.COPY_LINEAR.HEADER_sub_op_Shift, Sdma.COPY_LINEAR.HEADER_sub_op_Mask));
            Assert.Equal(6, Sdma.COPY_LINEAR.DST_ADDR_HI_dst_addr_63_32_Dword);
            Assert.Equal(3, Sdma.FENCE.DATA_data_Dword);

            // include/v11_structs.h: header at 0, cp_mqd_base_addr_lo at 128, cp_hqd_pq_base_lo at 136
            Assert.Equal(512 * 4, Unsafe.SizeOf<V11ComputeMqd>());
            Assert.Equal(V11ComputeMqd.Dwords * 4, Unsafe.SizeOf<V11ComputeMqd>());
            Assert.Equal(0, Marshal.OffsetOf<V11ComputeMqd>(nameof(V11ComputeMqd.header)));
            Assert.Equal(128 * 4, Marshal.OffsetOf<V11ComputeMqd>(nameof(V11ComputeMqd.cp_mqd_base_addr_lo)));
            Assert.Equal(136 * 4, Marshal.OffsetOf<V11ComputeMqd>(nameof(V11ComputeMqd.cp_hqd_pq_base_lo)));
            Assert.Equal(512 * 4, Unsafe.SizeOf<V11GfxMqd>());
            Assert.Equal(128 * 4, Unsafe.SizeOf<V11SdmaMqd>());
        }

        [Fact]
        public void AllBlocksFromOneTable()
        {
            var table = new AmdDiscoveryTests().TableWithGcMp1AndDcn();
            AmdRegisters registers = AmdRegisters.From(table);
            Assert.Equal(new IpVersion(11, 0, 1), registers.Gc.Version);
            Assert.NotNull(registers.Mp1);
            Assert.NotNull(registers.Dcn);
            Assert.Null(registers.Mmhub);   // absent from the table
            Assert.Null(registers.Mp0);
        }
    }
}

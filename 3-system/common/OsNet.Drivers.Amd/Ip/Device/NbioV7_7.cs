using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Nbio
{
    /// <summary>
    /// NBIO 7.7.x, the GPU's PCIe and doorbell side: amdgpu's <c>nbio_v7_7.c</c> as <c>soc21_common_hw_init()</c> and
    /// <c>ih_v6_0_irq_init()</c> call it (GPU-Device-Bringup.md steps 7, 8 and 16).
    /// </summary>
    public sealed class NbioV7_7(NbioRegisters nbio, RegisterLog log)
    {
        /// <summary><c>MMIO_REG_HOLE_OFFSET</c>: BAR 5's last page, where amdgpu remaps the HDP flush registers.</summary>
        public const uint RegisterHole = 0x80000 - 4096;

        /// <summary><c>KFD_MMIO_REMAP_HDP_MEM_FLUSH_CNTL</c> and <c>_REG_</c>, the two registers' places in the hole (<c>kfd_ioctl.h</c>).</summary>
        private const uint HoleMemFlush = 0x0, HoleRegFlush = 0x4;

        /// <summary>
        /// <c>soc21_common_hw_init()</c> without ASPM: <c>nbio_v7_7_init_registers()</c>'s read-request size mode, the HDP
        /// flush registers' remap, the doorbell aperture on.
        /// </summary>
        /// <remarks>
        /// NBIO 7.7.0's other init write, clearing bit 23 (<c>STRAP_PME_SUPPORT_DEV0_F5</c>) of function 5's
        /// <c>RCC_DEV0_EPF5_STRAP4</c>, is left out: it withdraws power-management events from another function of the
        /// device, which os.net neither drives nor puts to sleep (GPU-Device-Bringup.md §8 left the choice to R5).
        /// </remarks>
        public void Init()
        {
            log.Line("nbio: init (soc21_common_hw_init)");
            log.Modify(nbio.BIF0_PCIE_MST_CTRL_3,
                NbioRegisters.BIF0_PCIE_MST_CTRL_3__CI_SWUS_MAX_READ_REQUEST_SIZE_MODE_MASK | NbioRegisters.BIF0_PCIE_MST_CTRL_3__CI_SWUS_MAX_READ_REQUEST_SIZE_PRIV_MASK,
                NbioRegisters.BIF0_PCIE_MST_CTRL_3__CI_SWUS_MAX_READ_REQUEST_SIZE_MODE_MASK | NbioRegisters.BIF0_PCIE_MST_CTRL_3__CI_SWUS_MAX_READ_REQUEST_SIZE_PRIV_MASK);
            log.Write(nbio.BIF_BX0_REMAP_HDP_MEM_FLUSH_CNTL, RegisterHole + HoleMemFlush);
            log.Write(nbio.BIF_BX0_REMAP_HDP_REG_FLUSH_CNTL, RegisterHole + HoleRegFlush);
            log.Modify(nbio.RCC_DEV0_EPF0_0_RCC_DOORBELL_APER_EN, NbioRegisters.RCC_DEV0_EPF0_0_RCC_DOORBELL_APER_EN__BIF_DOORBELL_APER_EN_MASK,
                NbioRegisters.RCC_DEV0_EPF0_0_RCC_DOORBELL_APER_EN__BIF_DOORBELL_APER_EN_MASK);
        }

        /// <summary>
        /// <c>nbio_v7_7_ih_control()</c>: the IH's dummy-read page, dummy reads left to the hardware (none with MSI), and
        /// snooped requests, since the ring is in memory the CPU caches.
        /// </summary>
        public void InterruptControl(ulong dummyPagePhysical)
        {
            log.Write(nbio.BIF_BX1_INTERRUPT_CNTL2, (uint)(dummyPagePhysical >> 8));
            log.Modify(nbio.BIF_BX1_INTERRUPT_CNTL,
                NbioRegisters.BIF_BX1_INTERRUPT_CNTL__IH_DUMMY_RD_OVERRIDE_MASK | NbioRegisters.BIF_BX1_INTERRUPT_CNTL__IH_REQ_NONSNOOP_EN_MASK, 0);
        }

        /// <summary>
        /// <c>nbio_v7_7_ih_doorbell_range()</c> without a doorbell (size 0): os.net's IH takes its read pointer through
        /// <c>IH_RB_RPTR</c>, as amdgpu's ring does when <c>use_doorbell</c> is false.
        /// </summary>
        public void InterruptDoorbellOff()
            => log.Modify(nbio.GDC0_BIF_IH_DOORBELL_RANGE, NbioRegisters.GDC0_BIF_IH_DOORBELL_RANGE__SIZE_MASK, 0);

        /// <summary>
        /// <c>nbio_v7_7_sdma_doorbell_range()</c>: the doorbells that reach SDMA, from <paramref name="doorbellDword"/>, through
        /// the PCIe port window as amdgpu writes it (<c>WREG32_PCIE_PORT</c>).
        /// </summary>
        public void SdmaDoorbellRange(uint doorbellDword, uint size)
            => log.ModifyPort(nbio.GDC0_BIF_CSDMA_DOORBELL_RANGE,
                NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__OFFSET_MASK | NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__SIZE_MASK,
                Field.Set(Field.Set(0, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__OFFSET_MASK, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__OFFSET__SHIFT, doorbellDword),
                    NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__SIZE_MASK, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__SIZE__SHIFT, size));
    }
}

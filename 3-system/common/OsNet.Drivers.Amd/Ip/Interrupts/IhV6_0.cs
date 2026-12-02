using System.Numerics;
using System.Threading;
using OsNet.Drivers.Amd.Nbio;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Interrupts
{
    /// <summary>
    /// OSSSYS 6.0.x, the interrupt handler (IH): amdgpu's <c>ih_v6_0.c</c> for the one ring an APU has
    /// (GPU-Device-Bringup.md steps 15-16), and the ring's pointers at run time.
    /// </summary>
    /// <remarks>
    /// <para>As amdgpu with the PSP loading firmware (<c>use_bus_addr</c> false, <c>ih_v6_0_sw_init()</c>): the ring and its
    /// write-pointer writeback are GPU addresses in VMID 0 (<c>MC_SPACE</c> 4), in system memory through the GART
    /// (<c>amdgpu_ih_ring_init()</c> allocates them in GTT), snooped.</para>
    /// <para>Left out: the read pointer through a doorbell (os.net writes <c>IH_RB_RPTR</c>, amdgpu's path without one), and
    /// <c>force_update_wptr_for_self_int()</c>, which concerns ring 1, which an APU does not have.</para>
    /// </remarks>
    public sealed class IhV6_0(OsssysRegisters oss, RegisterLog log)
    {
        /// <summary><c>IH_RING_SIZE</c>.</summary>
        public const int RingBytes = 256 * 1024;

        /// <summary><c>IH_RB_CNTL.MC_SPACE</c> for a GPU virtual address (<c>ih_v6_0_rb_cntl()</c>: <c>use_bus_addr ? 2 : 4</c>).</summary>
        private const uint GpuVirtualSpace = 4;

        /// <summary><c>WPTR_OVERFLOW_CLEAR</c> is a pulse: whatever it reads back is not a failed write.</summary>
        private const uint RingControlHolds = ~OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK;

        public OsssysRegisters Registers => oss;

        /// <summary>
        /// <c>ih_v6_0_irq_init()</c>: the ring off, NBIO's interrupt control, the ring's base, size, writeback and pointers,
        /// no doorbell, storm and flood control, then the ring and its interrupt on.
        /// </summary>
        /// <param name="ringGpu">The ring's GPU address, 256-byte aligned.</param>
        /// <param name="writePointerGpu">Where the IH writes its write pointer, 4-byte aligned.</param>
        public void Enable(ulong ringGpu, int ringBytes, ulong writePointerGpu, NbioV7_7 nbio, ulong dummyPagePhysical)
        {
            log.Line("ih: ring off (ih_v6_0_toggle_interrupts)");
            log.Modify(oss.IH_RB_CNTL, OsssysRegisters.IH_RB_CNTL__RB_ENABLE_MASK | OsssysRegisters.IH_RB_CNTL__ENABLE_INTR_MASK, 0);
            log.Write(oss.IH_RB_RPTR, 0, mustHold: 0);
            log.Write(oss.IH_RB_WPTR, 0, mustHold: 0);

            log.Line("ih: NBIO's interrupt control (nbio_v7_7_ih_control)");
            nbio.InterruptControl(dummyPagePhysical);

            log.Line("ih: the ring (ih_v6_0_enable_ring)");
            log.Write(oss.IH_RB_BASE, (uint)(ringGpu >> 8));
            log.Write(oss.IH_RB_BASE_HI, (uint)((ringGpu >> 40) & 0xFF));
            uint control = log.Read(oss.IH_RB_CNTL);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__MC_SPACE_MASK, OsssysRegisters.IH_RB_CNTL__MC_SPACE__SHIFT, GpuVirtualSpace);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK, OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR__SHIFT, 1);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_ENABLE_MASK, OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_ENABLE__SHIFT, 1);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__RB_SIZE_MASK, OsssysRegisters.IH_RB_CNTL__RB_SIZE__SHIFT, (uint)BitOperations.Log2((uint)ringBytes / 4));
            control = Set(control, OsssysRegisters.IH_RB_CNTL__WPTR_WRITEBACK_ENABLE_MASK, OsssysRegisters.IH_RB_CNTL__WPTR_WRITEBACK_ENABLE__SHIFT, 1);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__MC_SNOOP_MASK, OsssysRegisters.IH_RB_CNTL__MC_SNOOP__SHIFT, 1);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__MC_RO_MASK, OsssysRegisters.IH_RB_CNTL__MC_RO__SHIFT, 0);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__MC_VMID_MASK, OsssysRegisters.IH_RB_CNTL__MC_VMID__SHIFT, 0);
            // MSI-X delivers the interrupt: a read pointer written short of the write pointer raises it again.
            control = Set(control, OsssysRegisters.IH_RB_CNTL__RPTR_REARM_MASK, OsssysRegisters.IH_RB_CNTL__RPTR_REARM__SHIFT, 1);
            log.Write(oss.IH_RB_CNTL, control, RingControlHolds);
            log.Write(oss.IH_RB_WPTR_ADDR_LO, (uint)writePointerGpu);
            log.Write(oss.IH_RB_WPTR_ADDR_HI, (uint)(writePointerGpu >> 32) & 0xFFFF);
            log.Write(oss.IH_RB_WPTR, 0, mustHold: 0);
            log.Write(oss.IH_RB_RPTR, 0, mustHold: 0);
            log.Write(oss.IH_DOORBELL_RPTR, 0);
            nbio.InterruptDoorbellOff();

            log.Line("ih: storm and flood control");
            log.Modify(oss.IH_STORM_CLIENT_LIST_CNTL, OsssysRegisters.IH_STORM_CLIENT_LIST_CNTL__CLIENT18_IS_STORM_CLIENT_MASK,
                OsssysRegisters.IH_STORM_CLIENT_LIST_CNTL__CLIENT18_IS_STORM_CLIENT_MASK);
            log.Modify(oss.IH_INT_FLOOD_CNTL, OsssysRegisters.IH_INT_FLOOD_CNTL__FLOOD_CNTL_ENABLE_MASK, OsssysRegisters.IH_INT_FLOOD_CNTL__FLOOD_CNTL_ENABLE_MASK);
            log.Modify(oss.IH_MSI_STORM_CTRL, OsssysRegisters.IH_MSI_STORM_CTRL__DELAY_MASK, 3u << OsssysRegisters.IH_MSI_STORM_CTRL__DELAY__SHIFT);

            log.Line("ih: ring on (ih_v6_0_toggle_ring_interrupts)");
            control = log.Read(oss.IH_RB_CNTL);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__RB_ENABLE_MASK, OsssysRegisters.IH_RB_CNTL__RB_ENABLE__SHIFT, 1);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK, OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR__SHIFT, 0);
            log.Write(oss.IH_RB_CNTL, control, RingControlHolds);
            log.Write(oss.IH_RB_CNTL, control | OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK, RingControlHolds);
            control = Set(control, OsssysRegisters.IH_RB_CNTL__ENABLE_INTR_MASK, OsssysRegisters.IH_RB_CNTL__ENABLE_INTR__SHIFT, 1);
            log.Write(oss.IH_RB_CNTL, control, RingControlHolds);
            log.Inspect(oss.IH_STATUS);
        }

        /// <summary>
        /// <c>ih_v6_0_get_wptr()</c>: the write pointer in bytes from the writeback, and on an overflow the register's,
        /// with the overflow cleared and <paramref name="readPointer"/> moved past the oldest entry, which was overwritten.
        /// </summary>
        public unsafe uint WritePointer(uint* writeBack, ref uint readPointer, uint mask, out bool overflowed)
        {
            AmdMmio mmio = log.Mmio;
            uint wptr = Volatile.Read(ref *writeBack);
            overflowed = false;
            if ((wptr & OsssysRegisters.IH_RB_WPTR__RB_OVERFLOW_MASK) != 0)
            {
                wptr = mmio.Read(oss.IH_RB_WPTR);
                if ((wptr & OsssysRegisters.IH_RB_WPTR__RB_OVERFLOW_MASK) != 0)
                {
                    overflowed = true;
                    wptr &= ~OsssysRegisters.IH_RB_WPTR__RB_OVERFLOW_MASK;
                    readPointer = (wptr + IvEntrySize) & mask;
                    uint control = mmio.Read(oss.IH_RB_CNTL);
                    mmio.Write(oss.IH_RB_CNTL, control | OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK);
                    mmio.Write(oss.IH_RB_CNTL, control & ~OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK);
                }
            }
            return wptr & mask;
        }

        /// <summary><c>ih_v6_0_set_rptr()</c> without a doorbell.</summary>
        public void SetReadPointer(uint readPointer) => log.Mmio.Write(oss.IH_RB_RPTR, readPointer);

        private const uint IvEntrySize = 32;

        private static uint Set(uint value, uint mask, int shift, uint field) => Field.Set(value, mask, shift, field);
    }
}

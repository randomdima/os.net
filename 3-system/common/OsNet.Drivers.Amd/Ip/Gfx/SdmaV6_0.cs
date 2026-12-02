using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// SDMA 6.0's engines, whose registers are GC's (<c>sdma_v6_0_get_reg_offset()</c>), started as
    /// <c>sdma_v6_0_start()</c> does under PSP loading up to its rings (GPU-Device-Bringup.md step 41): each instance
    /// unhalted (<c>sdma_v6_0_enable(true)</c>). Its rings, their doorbells and the context-empty interrupt that their
    /// preemption uses (<c>sdma_v6_0_ctxempty_int_enable()</c>) are R7's.
    /// </summary>
    public sealed class SdmaV6_0(GcRegisters gc, RegisterLog log, int instances)
    {
        public int Instances => instances;

        public void Start()
        {
            log.Line($"sdma: {instances} engine{(instances == 1 ? "" : "s")} unhalted (sdma_v6_0_enable)");
            for (int i = 0; i < instances; i++)
                log.Modify(gc.SDMA_F32_CNTL(i), GcRegisters.SDMA_F32_CNTL__HALT_MASK, 0, $"SDMA{i}_F32_CNTL");
        }

        /// <summary><c>sdma_v6_0_enable(false)</c>, the halt of <c>sdma_v6_0_hw_fini()</c>; with no ring enabled there is no ring to stop.</summary>
        public void Halt()
        {
            log.Line("sdma: halt (sdma_v6_0_enable(false))");
            for (int i = 0; i < instances; i++)
                log.Request(gc.SDMA_F32_CNTL(i), log.Mmio.Read(gc.SDMA_F32_CNTL(i)) | GcRegisters.SDMA_F32_CNTL__HALT_MASK, $"SDMA{i}_F32_CNTL");
        }

        /// <summary>Instance <paramref name="i"/>'s halt bit and <c>sdma_v6_0_is_idle()</c>'s idle bit.</summary>
        public (bool Halted, bool Idle, uint Status) State(int i)
        {
            uint control = log.Mmio.Read(gc.SDMA_F32_CNTL(i));
            uint status = log.Mmio.Read(gc.SDMA_STATUS_REG(i));
            return ((control & GcRegisters.SDMA_F32_CNTL__HALT_MASK) != 0, (status & GcRegisters.SDMA_STATUS_REG__IDLE_MASK) != 0, status);
        }
    }
}

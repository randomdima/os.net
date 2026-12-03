using System;
using OsNet.Drivers.Amd.Nbio;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>Where an SDMA ring and its pointers live, in VMID 0 (<c>sdma_v6_0_gfx_resume_instance()</c>'s inputs).</summary>
    /// <param name="DoorbellDword">The ring's doorbell, in dwords into the aperture (<c>ring->doorbell_index</c>).</param>
    public readonly record struct SdmaRingPlace(ulong RingGpu, uint RingBytes, ulong ReadPointerGpu, ulong WritePointerGpu, uint DoorbellDword);

    /// <summary>
    /// SDMA 6.0's engines, whose registers are GC's (<c>sdma_v6_0_get_reg_offset()</c>): started as <c>sdma_v6_0_start()</c>
    /// does under PSP loading (GPU-Device-Bringup.md step 41), each instance unhalted (<c>sdma_v6_0_enable(true)</c>), the
    /// context-empty interrupt on, and queue 0's ring (<see cref="SdmaRing"/>) set up by <see cref="ResumeQueue"/>.
    /// </summary>
    /// <remarks>
    /// A hung queue is reset as amdgpu does without MES's scheduler (<c>mes_v11_0_reset_queue_mmio()</c>'s SDMA part:
    /// <c>SDMA0_QUEUE_RESET_REQ</c>), and, failing that, the engine soft-reset (<c>sdma_v6_0_soft_reset()</c>); its ring is
    /// then set up again from empty.
    /// </remarks>
    public sealed class SdmaV6_0(GcRegisters gc, RegisterLog log, int instances)
    {
        /// <summary>amdgpu's <c>usec_timeout</c> in the watchdog's 100 ms units: <c>max(100000 / 100000, 1)</c>.</summary>
        private const uint QueueHangCount = 1;

        /// <summary><c>CACHE_READ_POLICY_L2__DEFAULT</c> (NOA) and <c>CACHE_WRITE_POLICY_L2__DEFAULT</c> (BYPASS), <c>sdma_common.h</c>'s enums.</summary>
        private const uint ReadPolicyDefault = 2, WritePolicyDefault = 3;

        public int Instances => instances;

        public void Start()
        {
            log.Line($"sdma: {instances} engine{(instances == 1 ? "" : "s")} unhalted (sdma_v6_0_enable)");
            for (int i = 0; i < instances; i++)
                log.Modify(gc.SDMA_F32_CNTL(i), GcRegisters.SDMA_F32_CNTL__HALT_MASK, 0, $"SDMA{i}_F32_CNTL");
        }

        /// <summary><c>sdma_v6_0_ctxempty_int_enable(true)</c>, which <c>sdma_v6_0_start()</c> sets before the rings: the engine switches context when a queue empties.</summary>
        public void EnableContextEmptyInterrupt()
        {
            for (int i = 0; i < instances; i++)
                log.Modify(gc.SDMA_CNTL(i), GcRegisters.SDMA_CNTL__CTXEMPTY_INT_ENABLE_MASK, GcRegisters.SDMA_CNTL__CTXEMPTY_INT_ENABLE_MASK, $"SDMA{i}_CNTL");
        }

        /// <summary><c>sdma_v6_0_set_trap_irq_state()</c>: the <c>TRAP</c> packet's interrupt, which amdgpu's fence driver turns on.</summary>
        public void EnableTrap(int i)
            => log.Modify(gc.SDMA_CNTL(i), GcRegisters.SDMA_CNTL__TRAP_ENABLE_MASK, GcRegisters.SDMA_CNTL__TRAP_ENABLE_MASK, $"SDMA{i}_CNTL");

        /// <summary>
        /// <c>sdma_v6_0_gfx_resume_instance(adev, i, false)</c> on bare metal: queue 0's ring at <paramref name="place"/>, empty,
        /// its read pointer written back and its write pointer polled from memory, woken by its doorbell, then enabled.
        /// </summary>
        public void ResumeQueue(int i, SdmaRingPlace place, NbioV7_7 nbio)
        {
            string n = $"SDMA{i}";
            log.Line($"sdma: {n} queue 0's ring (sdma_v6_0_gfx_resume_instance)");
            log.Write(gc.SDMA_SEM_WAIT_FAIL_TIMER_CNTL(i), 0, name: $"{n}_SEM_WAIT_FAIL_TIMER_CNTL");
            uint rb = log.Read(gc.SDMA_QUEUE0_RB_CNTL(i), $"{n}_QUEUE0_RB_CNTL");
            rb = Field.Set(rb, GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_SIZE_MASK, GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_SIZE__SHIFT, Log2(place.RingBytes / 4));
            rb |= GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_PRIV_MASK;
            log.Write(gc.SDMA_QUEUE0_RB_CNTL(i), rb, name: $"{n}_QUEUE0_RB_CNTL");
            log.Write(gc.SDMA_QUEUE0_RB_RPTR(i), 0, name: $"{n}_QUEUE0_RB_RPTR");
            log.Write(gc.SDMA_QUEUE0_RB_RPTR_HI(i), 0, name: $"{n}_QUEUE0_RB_RPTR_HI");
            log.Write(gc.SDMA_QUEUE0_RB_WPTR(i), 0, name: $"{n}_QUEUE0_RB_WPTR");
            log.Write(gc.SDMA_QUEUE0_RB_WPTR_HI(i), 0, name: $"{n}_QUEUE0_RB_WPTR_HI");
            log.Write(gc.SDMA_QUEUE0_RB_WPTR_POLL_ADDR_LO(i), (uint)place.WritePointerGpu, name: $"{n}_QUEUE0_RB_WPTR_POLL_ADDR_LO");
            log.Write(gc.SDMA_QUEUE0_RB_WPTR_POLL_ADDR_HI(i), (uint)(place.WritePointerGpu >> 32), name: $"{n}_QUEUE0_RB_WPTR_POLL_ADDR_HI");
            log.Write(gc.SDMA_QUEUE0_RB_RPTR_ADDR_HI(i), (uint)(place.ReadPointerGpu >> 32), name: $"{n}_QUEUE0_RB_RPTR_ADDR_HI");
            log.Write(gc.SDMA_QUEUE0_RB_RPTR_ADDR_LO(i), (uint)place.ReadPointerGpu & 0xFFFFFFFC, name: $"{n}_QUEUE0_RB_RPTR_ADDR_LO");
            rb |= GcRegisters.SDMA_QUEUE0_RB_CNTL__RPTR_WRITEBACK_ENABLE_MASK | GcRegisters.SDMA_QUEUE0_RB_CNTL__F32_WPTR_POLL_ENABLE_MASK;
            rb &= ~GcRegisters.SDMA_QUEUE0_RB_CNTL__WPTR_POLL_ENABLE_MASK;
            log.Write(gc.SDMA_QUEUE0_RB_BASE(i), (uint)(place.RingGpu >> 8), name: $"{n}_QUEUE0_RB_BASE");
            log.Write(gc.SDMA_QUEUE0_RB_BASE_HI(i), (uint)(place.RingGpu >> 40), name: $"{n}_QUEUE0_RB_BASE_HI");
            // "before programing wptr to a less value, need set minor_ptr_update first"
            log.Write(gc.SDMA_QUEUE0_MINOR_PTR_UPDATE(i), 1, name: $"{n}_QUEUE0_MINOR_PTR_UPDATE");
            log.Write(gc.SDMA_QUEUE0_RB_WPTR(i), 0, name: $"{n}_QUEUE0_RB_WPTR");
            log.Write(gc.SDMA_QUEUE0_RB_WPTR_HI(i), 0, name: $"{n}_QUEUE0_RB_WPTR_HI");
            log.Modify(gc.SDMA_QUEUE0_DOORBELL(i), GcRegisters.SDMA_QUEUE0_DOORBELL__ENABLE_MASK, GcRegisters.SDMA_QUEUE0_DOORBELL__ENABLE_MASK, $"{n}_QUEUE0_DOORBELL");
            log.Modify(gc.SDMA_QUEUE0_DOORBELL_OFFSET(i), GcRegisters.SDMA_QUEUE0_DOORBELL_OFFSET__OFFSET_MASK,
                place.DoorbellDword << GcRegisters.SDMA_QUEUE0_DOORBELL_OFFSET__OFFSET__SHIFT, $"{n}_QUEUE0_DOORBELL_OFFSET");
            if (i == 0)
                nbio.SdmaDoorbellRange(place.DoorbellDword, DoorbellIndex.SdmaRange * (uint)instances);
            log.Write(gc.SDMA_QUEUE0_MINOR_PTR_UPDATE(i), 0, name: $"{n}_QUEUE0_MINOR_PTR_UPDATE");
            log.Modify(gc.SDMA_WATCHDOG_CNTL(i), GcRegisters.SDMA_WATCHDOG_CNTL__QUEUE_HANG_COUNT_MASK, QueueHangCount << GcRegisters.SDMA_WATCHDOG_CNTL__QUEUE_HANG_COUNT__SHIFT, $"{n}_WATCHDOG_CNTL");
            log.Modify(gc.SDMA_UTCL1_CNTL(i), GcRegisters.SDMA_UTCL1_CNTL__RESP_MODE_MASK | GcRegisters.SDMA_UTCL1_CNTL__REDO_DELAY_MASK,
                3u << GcRegisters.SDMA_UTCL1_CNTL__RESP_MODE__SHIFT | 9u << GcRegisters.SDMA_UTCL1_CNTL__REDO_DELAY__SHIFT, $"{n}_UTCL1_CNTL");
            uint page = (log.Read(gc.SDMA_UTCL1_PAGE(i), $"{n}_UTCL1_PAGE") & 0xFF0FFF)
                        | ReadPolicyDefault << 12 | WritePolicyDefault << 14 | GcRegisters.SDMA_UTCL1_PAGE__LLC_NOALLOC_MASK;
            log.Write(gc.SDMA_UTCL1_PAGE(i), page, name: $"{n}_UTCL1_PAGE");
            log.Modify(gc.SDMA_F32_CNTL(i), GcRegisters.SDMA_F32_CNTL__HALT_MASK | GcRegisters.SDMA_F32_CNTL__TH1_RESET_MASK, 0, $"{n}_F32_CNTL");
            log.Write(gc.SDMA_QUEUE0_RB_CNTL(i), rb | GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_ENABLE_MASK, name: $"{n}_QUEUE0_RB_CNTL");
            log.Modify(gc.SDMA_QUEUE0_IB_CNTL(i), GcRegisters.SDMA_QUEUE0_IB_CNTL__IB_ENABLE_MASK, GcRegisters.SDMA_QUEUE0_IB_CNTL__IB_ENABLE_MASK, $"{n}_QUEUE0_IB_CNTL");
        }

        /// <summary><c>sdma_v6_0_gfx_stop()</c>: every queue 0's ring and IBs off.</summary>
        public void StopQueues()
        {
            for (int i = 0; i < instances; i++)
            {
                log.Modify(gc.SDMA_QUEUE0_RB_CNTL(i), GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_ENABLE_MASK, 0, $"SDMA{i}_QUEUE0_RB_CNTL");
                log.Modify(gc.SDMA_QUEUE0_IB_CNTL(i), GcRegisters.SDMA_QUEUE0_IB_CNTL__IB_ENABLE_MASK, 0, $"SDMA{i}_QUEUE0_IB_CNTL");
            }
        }

        /// <summary><c>sdma_v6_0_enable(false)</c>, the halt of <c>sdma_v6_0_hw_fini()</c>: the rings stopped, then each engine halted.</summary>
        public void Halt()
        {
            log.Line("sdma: halt (sdma_v6_0_enable(false))");
            StopQueues();
            for (int i = 0; i < instances; i++)
                log.Request(gc.SDMA_F32_CNTL(i), log.Mmio.Read(gc.SDMA_F32_CNTL(i)) | GcRegisters.SDMA_F32_CNTL__HALT_MASK, $"SDMA{i}_F32_CNTL");
        }

        /// <summary>
        /// <c>mes_v11_0_reset_queue_mmio()</c> for an SDMA queue: <c>SDMA0_QUEUE_RESET_REQ</c>'s bit for queue 0, which the
        /// engine clears once the queue is reset; false if it did not within <paramref name="timeout"/>.
        /// </summary>
        public bool ResetQueue(int i, TimeSpan timeout)
        {
            log.Line($"sdma: reset SDMA{i} queue 0 (mes_v11_0_reset_queue_mmio)");
            log.Request(gc.SDMA_QUEUE_RESET_REQ(i), GcRegisters.SDMA_QUEUE_RESET_REQ__QUEUE0_RESET_MASK, $"SDMA{i}_QUEUE_RESET_REQ");
            try
            {
                log.Await(gc.SDMA_QUEUE_RESET_REQ(i), GcRegisters.SDMA_QUEUE_RESET_REQ__QUEUE0_RESET_MASK, 0, timeout, $"SDMA{i}_QUEUE_RESET_REQ");
                return true;
            }
            catch (BringUpStoppedException)
            {
                return false;
            }
        }

        /// <summary>
        /// <c>sdma_v6_0_soft_reset()</c> for one engine, without its restart: the rings stopped, the engine frozen and
        /// halted with its second thread in reset, preemption cleared, then <c>GRBM_SOFT_RESET</c>'s SDMA bit pulsed, 100 µs
        /// apart. The caller starts it again.
        /// </summary>
        public void SoftReset(int i)
        {
            log.Line($"sdma: soft reset of SDMA{i} (sdma_v6_0_soft_reset)");
            StopQueues();
            log.Request(gc.SDMA_FREEZE(i), log.Mmio.Read(gc.SDMA_FREEZE(i)) | GcRegisters.SDMA_FREEZE__FREEZE_MASK, $"SDMA{i}_FREEZE");
            log.Request(gc.SDMA_F32_CNTL(i), log.Mmio.Read(gc.SDMA_F32_CNTL(i)) | GcRegisters.SDMA_F32_CNTL__HALT_MASK | GcRegisters.SDMA_F32_CNTL__TH1_RESET_MASK, $"SDMA{i}_F32_CNTL");
            log.Request(gc.SDMA_QUEUE0_PREEMPT(i), 0, $"SDMA{i}_QUEUE0_PREEMPT");
            RegisterLog.Delay(TimeSpan.FromMicroseconds(100));
            log.Request(gc.GRBM_SOFT_RESET, GcRegisters.GRBM_SOFT_RESET__SOFT_RESET_SDMA0_MASK << i);
            log.Inspect(gc.GRBM_SOFT_RESET);
            RegisterLog.Delay(TimeSpan.FromMicroseconds(100));
            log.Request(gc.GRBM_SOFT_RESET, 0);
            log.Inspect(gc.GRBM_SOFT_RESET);
            RegisterLog.Delay(TimeSpan.FromMicroseconds(100));
        }

        /// <summary>Instance <paramref name="i"/>'s halt bit and <c>sdma_v6_0_is_idle()</c>'s idle bit.</summary>
        public (bool Halted, bool Idle, uint Status) State(int i)
        {
            uint control = log.Mmio.Read(gc.SDMA_F32_CNTL(i));
            uint status = log.Mmio.Read(gc.SDMA_STATUS_REG(i));
            return ((control & GcRegisters.SDMA_F32_CNTL__HALT_MASK) != 0, (status & GcRegisters.SDMA_STATUS_REG__IDLE_MASK) != 0, status);
        }

        /// <summary>Instance <paramref name="i"/>'s state for a ring that does not fetch: the engine, its queue 0's ring and doorbell, as read now.</summary>
        public string Describe(int i)
        {
            AmdMmio mmio = log.Mmio;
            uint R(Register register) => mmio.Read(register);
            return $"SDMA{i}: F32_CNTL 0x{R(gc.SDMA_F32_CNTL(i)):x8}, CNTL 0x{R(gc.SDMA_CNTL(i)):x8}, STATUS_REG 0x{R(gc.SDMA_STATUS_REG(i)):x8}, " +
                   $"FREEZE 0x{R(gc.SDMA_FREEZE(i)):x8}, QUEUE_RESET_REQ 0x{R(gc.SDMA_QUEUE_RESET_REQ(i)):x8}, WATCHDOG_CNTL 0x{R(gc.SDMA_WATCHDOG_CNTL(i)):x8}; " +
                   $"QUEUE0_RB_CNTL 0x{R(gc.SDMA_QUEUE0_RB_CNTL(i)):x8}, RB_BASE 0x{R(gc.SDMA_QUEUE0_RB_BASE_HI(i)):x}:{R(gc.SDMA_QUEUE0_RB_BASE(i)):x8}, " +
                   $"RB_RPTR 0x{R(gc.SDMA_QUEUE0_RB_RPTR_HI(i)):x}:{R(gc.SDMA_QUEUE0_RB_RPTR(i)):x8}, RB_WPTR 0x{R(gc.SDMA_QUEUE0_RB_WPTR_HI(i)):x}:{R(gc.SDMA_QUEUE0_RB_WPTR(i)):x8}, " +
                   $"WPTR_POLL_ADDR 0x{R(gc.SDMA_QUEUE0_RB_WPTR_POLL_ADDR_HI(i)):x}:{R(gc.SDMA_QUEUE0_RB_WPTR_POLL_ADDR_LO(i)):x8}, " +
                   $"DOORBELL 0x{R(gc.SDMA_QUEUE0_DOORBELL(i)):x8}, DOORBELL_OFFSET 0x{R(gc.SDMA_QUEUE0_DOORBELL_OFFSET(i)):x8}, IB_CNTL 0x{R(gc.SDMA_QUEUE0_IB_CNTL(i)):x8}, " +
                   $"CONTEXT_STATUS 0x{R(gc.SDMA_QUEUE0_CONTEXT_STATUS(i)):x8}, PREEMPT 0x{R(gc.SDMA_QUEUE0_PREEMPT(i)):x8}; " +
                   $"UTCL1_CNTL 0x{R(gc.SDMA_UTCL1_CNTL(i)):x8}, UTCL1_PAGE 0x{R(gc.SDMA_UTCL1_PAGE(i)):x8}; GRBM_STATUS2 0x{R(gc.GRBM_STATUS2):x8}";
        }

        private static uint Log2(uint value) => (uint)System.Numerics.BitOperations.Log2(value);
    }
}

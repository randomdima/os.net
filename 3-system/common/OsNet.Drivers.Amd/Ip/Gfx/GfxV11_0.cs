using System;
using System.Numerics;
using System.Threading;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// GC 11.0.1's graphics core as <c>gfx_v11_0_hw_init()</c> starts it under PSP loading, up to the CP running with no
    /// queue (GPU-Device-Bringup.md steps 33-38): the RLC's autoload awaited, golden settings, VMID 0's shader memory
    /// configuration, the save/restore machine, and the CP's micro engines unhalted. The GC hub (step 34) is
    /// <see cref="Memory.GfxhubV3_0"/>'s. R7 adds what its compute queue needs: the doorbell ranges, a queue bound
    /// directly to its slot, its EOP interrupt, and the resets of a hung queue or pipe (<see cref="ComputeQueue"/>). R10 adds
    /// the graphics ring's: the RLC's clear-state buffer, ring 0 bound by registers, its EOP interrupt
    /// (<see cref="GraphicsQueue"/>).
    /// </summary>
    /// <remarks>
    /// <para>Left, as not needed by the queues: <c>gfx_v11_0_constants_init()</c>'s reads of the render backends and CUs,
    /// <c>DB_RING_CONTROL</c>, and the compute and GDS VMIDs 8-15, which os.net does not use (§4.4).</para>
    /// <para>The CP is F32 (Bringup §2.7). MEC's second micro engine stays halted, as amdgpu leaves it when MES owns it
    /// (<c>gfx_v11_0_cp_compute_enable()</c>): os.net binds kernel queues on the first (Bringup step 39), with no KIQ.</para>
    /// </remarks>
    public sealed class GfxV11_0(GcRegisters gc, RegisterLog log, BringUpTimeouts timeouts)
    {
        /// <summary><c>SH_MEM_ADDRESS_MODE_64</c>, <c>SH_MEM_ALIGNMENT_MODE_UNALIGNED</c> (include/soc21_enum.h).</summary>
        private const uint AddressMode64 = 0, AlignmentUnaligned = 3;

        /// <summary><c>DEFAULT_SH_MEM_CONFIG</c> (gfx_v11_0.c).</summary>
        public const uint DefaultShMemConfig = AddressMode64 << GcRegisters.SH_MEM_CONFIG__ADDRESS_MODE__SHIFT
            | AlignmentUnaligned << GcRegisters.SH_MEM_CONFIG__ALIGNMENT_MODE__SHIFT
            | 3u << GcRegisters.SH_MEM_CONFIG__INITIAL_INST_PREFETCH__SHIFT;

        /// <summary>
        /// <c>gfx_v11_0_wait_for_rlc_autoload_complete()</c>: <c>CP_STAT</c> 0 and the RLC's <c>BOOTLOAD_COMPLETE</c>
        /// (GC 11.0.1's register, which <c>gfx_v11_0.c</c> defines itself; the generated class has it). The first GC access.
        /// </summary>
        public void AwaitAutoload()
        {
            log.Line("gfx: the RLC's autoload (gfx_v11_0_wait_for_rlc_autoload_complete)");
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            int polls = 0;
            uint cp, boot;
            while ((cp = log.Read(gc.CP_STAT)) != 0
                   || Field.Get(boot = log.Read(gc.RLC_RLCS_BOOTLOAD_STATUS), GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE_MASK,
                       GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE__SHIFT) != 1)
            {
                polls++;
                if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > timeouts.EnginePoll)
                {
                    boot = log.Read(gc.RLC_RLCS_BOOTLOAD_STATUS);
                    log.Line($"  CP_STAT 0x{cp:x8}, RLC_RLCS_BOOTLOAD_STATUS 0x{boot:x8} after {polls} polls");
                    throw new BringUpStoppedException($"gfx: the RLC's autoload did not complete within {timeouts.EnginePoll.TotalMilliseconds} ms " +
                                                      $"(CP_STAT 0x{cp:x8}, RLC_RLCS_BOOTLOAD_STATUS 0x{boot:x8})");
                }
                Thread.SpinWait(20);
            }
            log.Line($"  CP_STAT 0, RLC_RLCS_BOOTLOAD_STATUS 0x{boot:x8} after {polls} polls, {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMicroseconds:F1} µs");
        }

        /// <summary><c>get_gb_addr_config()</c>: the core's address configuration, 0 only when it did not come up right.</summary>
        public uint ReadAddressConfig()
        {
            uint config = log.Inspect(gc.GB_ADDR_CONFIG);
            if (config == 0)
                throw new BringUpStoppedException("gfx: GB_ADDR_CONFIG reads 0 (amdgpu: \"Invalid gb_addr_config\")");
            return config;
        }

        /// <summary><c>gfx_v11_0_init_golden_registers()</c> for GC 11.0.1 and 11.0.4: <c>golden_settings_gc_11_0_1</c>, then <c>golden_settings_gc_11_0</c>.</summary>
        public void ApplyGoldenSettings(IpVersion version)
        {
            log.Line("gfx: golden settings (gfx_v11_0_init_golden_registers)");
            if (version == new IpVersion(11, 0, 1) || version == new IpVersion(11, 0, 4))
                Apply(GcGoldenSettings.golden_settings_gc_11_0_1(gc));
            Apply(GcGoldenSettings.golden_settings_gc_11_0(gc));
        }

        private void Apply(GoldenSetting[] settings)
        {
            foreach (GoldenSetting setting in settings)
            {
                uint value = setting.Apply(setting.ReadsFirst ? log.Read(setting.Register, setting.Name) : 0);
                log.Write(setting.Register, value, setting.AndMask & setting.OrMask, setting.Name);
            }
        }

        /// <summary>
        /// <c>gfx_v11_0_constants_init()</c>'s writes for VMID 0: the GRBM's register-read timeout, and VMID 0's shader
        /// memory configuration under <c>GRBM_GFX_CNTL</c>'s selection (<c>soc21_grbm_select(adev, 0, 0, 0, 0)</c>).
        /// </summary>
        public void InitConstants()
        {
            log.Line("gfx: constants for VMID 0 (gfx_v11_0_constants_init)");
            log.Modify(gc.GRBM_CNTL, GcRegisters.GRBM_CNTL__READ_TIMEOUT_MASK, 0xFFu << GcRegisters.GRBM_CNTL__READ_TIMEOUT__SHIFT);
            log.Write(gc.GRBM_GFX_CNTL, 0);
            log.Write(gc.SH_MEM_CONFIG, DefaultShMemConfig);
        }

        /// <summary><c>gfx_v11_0_rlc_resume()</c> under PSP loading, without the clear-state buffer: the save/restore machine on (<c>gfx_v11_0_rlc_enable_srm()</c>).</summary>
        public void EnableSaveRestoreMachine()
        {
            log.Line("gfx: the RLC's save/restore machine (gfx_v11_0_rlc_enable_srm)");
            const uint bits = GcRegisters.RLC_SRM_CNTL__AUTO_INCR_ADDR_MASK | GcRegisters.RLC_SRM_CNTL__SRM_ENABLE_MASK;
            log.Modify(gc.RLC_SRM_CNTL, bits, bits);
        }

        /// <summary>
        /// The CP's micro engines unhalted, as amdgpu's asynchronous-ring path does before it maps any queue
        /// (<c>gfx_v11_0_cp_resume()</c>): MEC's first engine (<c>gfx_v11_0_cp_compute_enable(true)</c>, then 50 µs), then
        /// the ME and PFP (<c>gfx_v11_0_cp_gfx_enable(true)</c>), and <c>CP_STAT</c> awaited at 0.
        /// </summary>
        public void StartMicroEngines()
        {
            log.Line("gfx: the CP's micro engines (gfx_v11_0_cp_compute_enable, gfx_v11_0_cp_gfx_enable)");
            log.Modify(gc.CP_MEC_CNTL, GcRegisters.CP_MEC_CNTL__MEC_ME1_HALT_MASK, 0);
            RegisterLog.Delay(TimeSpan.FromMicroseconds(50));
            log.Modify(gc.CP_ME_CNTL, GcRegisters.CP_ME_CNTL__ME_HALT_MASK | GcRegisters.CP_ME_CNTL__PFP_HALT_MASK, 0);
            log.Await(gc.CP_STAT, uint.MaxValue, 0, timeouts.EnginePoll);
        }

        /// <summary>
        /// <c>gfx_v11_0_cp_enable(false)</c>, the GFX part of <c>gfx_v11_0_hw_fini()</c>: ME and PFP halted and <c>CP_STAT</c>
        /// awaited, then both MEC engines halted. Requests: their bits are put back with the rest.
        /// </summary>
        public void HaltMicroEngines()
        {
            log.Line("gfx: halt the CP (gfx_v11_0_cp_enable(false))");
            AmdMmio mmio = log.Mmio;
            uint me = mmio.Read(gc.CP_ME_CNTL) | GcRegisters.CP_ME_CNTL__ME_HALT_MASK | GcRegisters.CP_ME_CNTL__PFP_HALT_MASK;
            log.Request(gc.CP_ME_CNTL, me);
            log.Await(gc.CP_STAT, uint.MaxValue, 0, timeouts.EnginePoll);
            log.Request(gc.CP_MEC_CNTL, mmio.Read(gc.CP_MEC_CNTL) | GcRegisters.CP_MEC_CNTL__MEC_ME1_HALT_MASK | GcRegisters.CP_MEC_CNTL__MEC_ME2_HALT_MASK);
            RegisterLog.Delay(TimeSpan.FromMicroseconds(50));
        }

        /// <summary>
        /// <c>gfx_v11_0_cp_set_doorbell_range()</c>, which <c>gfx_v11_0_cp_resume()</c> sets before any queue: the doorbells the
        /// graphics engine and the MEC listen to, as byte offsets into the aperture.
        /// </summary>
        public void SetDoorbellRanges()
        {
            log.Line("gfx: the CP's doorbell ranges (gfx_v11_0_cp_set_doorbell_range)");
            log.Write(gc.CP_RB_DOORBELL_RANGE_LOWER, DoorbellIndex.Dword(DoorbellIndex.GfxRing0) << 2);
            log.Write(gc.CP_RB_DOORBELL_RANGE_UPPER, DoorbellIndex.Dword(DoorbellIndex.GfxUserqueueEnd) << 2);
            SetComputeDoorbellRange();
        }

        private void SetComputeDoorbellRange()
        {
            log.Write(gc.CP_MEC_DOORBELL_RANGE_LOWER, DoorbellIndex.Dword(DoorbellIndex.Kiq) << 2);
            log.Write(gc.CP_MEC_DOORBELL_RANGE_UPPER, DoorbellIndex.Dword(DoorbellIndex.UserqueueEnd) << 2);
        }

        /// <summary>
        /// <c>gfx_v11_0_set_compute_eop_interrupt_state(adev, 1, pipe, ENABLE)</c>: the pipe's end-of-pipe interrupt, which a
        /// <c>RELEASE_MEM</c> with an interrupt raises through the IH. Per pipe, not per queue.
        /// </summary>
        public void EnableComputeEopInterrupt(int pipe)
        {
            const uint bits = GcRegisters.CP_ME1_PIPE_INT_CNTL__TIME_STAMP_INT_ENABLE_MASK | GcRegisters.CP_ME1_PIPE_INT_CNTL__GENERIC0_INT_ENABLE_MASK;
            log.Modify(gc.CP_ME1_PIPE_INT_CNTL(pipe), bits, bits, $"CP_ME1_PIPE{pipe}_INT_CNTL");
        }

        /// <summary>
        /// Binds a compute queue to its hardware slot directly, as amdgpu binds its KIQ (Bringup step 39): under
        /// <c>GRBM_GFX_CNTL</c>'s selection of the slot (<c>soc21_grbm_select()</c>), <c>gfx_v11_0_kiq_init_register()</c>'s
        /// writes of the MQD's values into the HQD's registers, the queue activated last.
        /// </summary>
        /// <remarks>
        /// The HQD's registers are banked by the selection, which <see cref="RegisterLog.PutBack"/> would not repeat, so they
        /// are written as requests: stopping dequeues the queue (<see cref="DequeueComputeQueue"/>) instead of writing them
        /// back. The selection is one at a time (amdgpu's <c>srbm_mutex</c>) and always ends back at 0.
        /// </remarks>
        public void BindComputeQueue(QueueSlot slot, in Queues.V11ComputeMqd mqd)
        {
            log.Line($"gfx: compute queue {slot} bound directly (gfx_v11_0_kiq_init_register)");
            lock (_selection)
            {
                Select(slot);
                try
                {
                    log.Modify(gc.CP_PQ_WPTR_POLL_CNTL, GcRegisters.CP_PQ_WPTR_POLL_CNTL__EN_MASK, 0);
                    log.Request(gc.CP_HQD_EOP_BASE_ADDR, mqd.cp_hqd_eop_base_addr_lo);
                    log.Request(gc.CP_HQD_EOP_BASE_ADDR_HI, mqd.cp_hqd_eop_base_addr_hi);
                    log.Request(gc.CP_HQD_EOP_CONTROL, mqd.cp_hqd_eop_control);
                    log.Request(gc.CP_HQD_PQ_DOORBELL_CONTROL, mqd.cp_hqd_pq_doorbell_control);
                    if ((log.Inspect(gc.CP_HQD_ACTIVE) & GcRegisters.CP_HQD_ACTIVE__ACTIVE_MASK) != 0)
                    {
                        log.Line("  the slot's queue is active: dequeued first");
                        log.Request(gc.CP_HQD_DEQUEUE_REQUEST, 1);
                        AwaitInactive(RegisterLog.HandshakeTimeout, throwOnTimeout: false);
                        log.Request(gc.CP_HQD_DEQUEUE_REQUEST, mqd.cp_hqd_dequeue_request);
                        log.Request(gc.CP_HQD_PQ_RPTR, mqd.cp_hqd_pq_rptr);
                        log.Request(gc.CP_HQD_PQ_WPTR_LO, mqd.cp_hqd_pq_wptr_lo);
                        log.Request(gc.CP_HQD_PQ_WPTR_HI, mqd.cp_hqd_pq_wptr_hi);
                    }
                    log.Request(gc.CP_MQD_BASE_ADDR, mqd.cp_mqd_base_addr_lo);
                    log.Request(gc.CP_MQD_BASE_ADDR_HI, mqd.cp_mqd_base_addr_hi);
                    log.Request(gc.CP_MQD_CONTROL, mqd.cp_mqd_control);
                    log.Request(gc.CP_HQD_PQ_BASE, mqd.cp_hqd_pq_base_lo);
                    log.Request(gc.CP_HQD_PQ_BASE_HI, mqd.cp_hqd_pq_base_hi);
                    log.Request(gc.CP_HQD_PQ_CONTROL, mqd.cp_hqd_pq_control);
                    log.Request(gc.CP_HQD_PQ_RPTR_REPORT_ADDR, mqd.cp_hqd_pq_rptr_report_addr_lo);
                    log.Request(gc.CP_HQD_PQ_RPTR_REPORT_ADDR_HI, mqd.cp_hqd_pq_rptr_report_addr_hi);
                    log.Request(gc.CP_HQD_PQ_WPTR_POLL_ADDR, mqd.cp_hqd_pq_wptr_poll_addr_lo);
                    log.Request(gc.CP_HQD_PQ_WPTR_POLL_ADDR_HI, mqd.cp_hqd_pq_wptr_poll_addr_hi);
                    SetComputeDoorbellRange();
                    log.Request(gc.CP_HQD_PQ_DOORBELL_CONTROL, mqd.cp_hqd_pq_doorbell_control);
                    log.Request(gc.CP_HQD_PQ_WPTR_LO, mqd.cp_hqd_pq_wptr_lo);
                    log.Request(gc.CP_HQD_PQ_WPTR_HI, mqd.cp_hqd_pq_wptr_hi);
                    log.Request(gc.CP_HQD_VMID, mqd.cp_hqd_vmid);
                    log.Request(gc.CP_HQD_PERSISTENT_STATE, mqd.cp_hqd_persistent_state);
                    log.Request(gc.CP_HQD_ACTIVE, mqd.cp_hqd_active);
                    log.Modify(gc.CP_PQ_STATUS, GcRegisters.CP_PQ_STATUS__DOORBELL_ENABLE_MASK, GcRegisters.CP_PQ_STATUS__DOORBELL_ENABLE_MASK);
                    log.Inspect(gc.CP_HQD_ACTIVE);
                }
                finally
                {
                    Select(default);
                }
            }
        }

        /// <summary>
        /// <c>hqd_destroy_v11()</c>'s dequeue, how a queue is taken off its slot without MES: <paramref name="type"/>
        /// (<see cref="DequeueType"/>) to <c>CP_HQD_DEQUEUE_REQUEST</c>, then <c>CP_HQD_ACTIVE</c> awaited clear.
        /// </summary>
        /// <returns>Whether the queue went inactive within <paramref name="timeout"/>.</returns>
        public bool DequeueComputeQueue(QueueSlot slot, uint type, TimeSpan timeout)
        {
            log.Line($"gfx: dequeue compute queue {slot}, type {type} (hqd_destroy_v11)");
            lock (_selection)
            {
                Select(slot);
                try
                {
                    log.Request(gc.CP_HQD_DEQUEUE_REQUEST, type);
                    return AwaitInactive(timeout, throwOnTimeout: false);
                }
                finally
                {
                    Select(default);
                }
            }
        }

        /// <summary>
        /// <c>mes_v11_0_reset_queue_mmio()</c> for a compute queue, amdgpu's per-queue reset without MES's scheduler: in RLC
        /// safe mode, under the slot's selection, <c>CP_HQD_DEQUEUE_REQUEST</c> 2 (reset waves) and
        /// <c>SPI_COMPUTE_QUEUE_RESET</c>, then <c>CP_HQD_ACTIVE</c> awaited clear.
        /// </summary>
        /// <returns>Whether the queue went inactive within <paramref name="timeout"/>.</returns>
        public bool ResetComputeQueue(QueueSlot slot, TimeSpan timeout)
        {
            log.Line($"gfx: reset compute queue {slot} (mes_v11_0_reset_queue_mmio)");
            EnterSafeMode();
            try
            {
                lock (_selection)
                {
                    Select(slot);
                    try
                    {
                        log.Request(gc.CP_HQD_DEQUEUE_REQUEST, DequeueType.ResetWaves);
                        log.Request(gc.SPI_COMPUTE_QUEUE_RESET, GcRegisters.SPI_COMPUTE_QUEUE_RESET__RESET_MASK);
                        return AwaitInactive(timeout, throwOnTimeout: false);
                    }
                    finally
                    {
                        Select(default);
                    }
                }
            }
            finally
            {
                ExitSafeMode();
            }
        }

        /// <summary>
        /// <c>mes_v11_0_reset_compute_pipe_mmio()</c> on the F32 MEC (Bringup §2.7): the pipe's reset bit in
        /// <c>CP_MEC_CNTL</c>, every HQD of the pipe made inactive (<c>mes_v11_0_clear_hqds_on_mec_pipe()</c>), the bit
        /// cleared; amdgpu then trusts the ring test, not the MEC's program counter.
        /// </summary>
        public void ResetComputePipe(QueueSlot slot, int queuesPerPipe)
        {
            log.Line($"gfx: reset compute pipe {slot.Me}.{slot.Pipe} (mes_v11_0_reset_compute_pipe_mmio)");
            uint pipeBit = slot.Me == 1 ? GcRegisters.CP_MEC_CNTL__MEC_ME1_PIPE0_RESET_MASK << slot.Pipe : GcRegisters.CP_MEC_CNTL__MEC_ME2_PIPE0_RESET_MASK << slot.Pipe;
            EnterSafeMode();
            try
            {
                lock (_selection)
                {
                    Select(slot);
                    try
                    {
                        uint clean = log.Mmio.Read(gc.CP_MEC_CNTL) & ~pipeBit;
                        log.Request(gc.CP_MEC_CNTL, clean | pipeBit);
                        for (int q = 0; q < queuesPerPipe; q++)
                        {
                            Select(slot with { Queue = q });
                            log.Request(gc.CP_HQD_ACTIVE, 0);
                            log.Request(gc.CP_HQD_DEQUEUE_REQUEST, 0);
                        }
                        log.Request(gc.CP_MEC_CNTL, clean);
                        log.Inspect(gc.CP_MEC1_INSTR_PNTR);
                    }
                    finally
                    {
                        Select(default);
                    }
                }
            }
            finally
            {
                ExitSafeMode();
            }
        }

        /// <summary>
        /// <c>gfx_v11_0_init_csb()</c>, which <c>gfx_v11_0_rlc_resume()</c> runs under PSP loading before the save/restore
        /// machine: the RLC's clear-state buffer (<see cref="ClearStateBuffer.Write"/>'s packets in <paramref name="buffer"/>)
        /// named in <c>RLC_CSIB_ADDR_HI/LO</c> and <c>RLC_CSIB_LENGTH</c>.
        /// </summary>
        public void InitClearStateBuffer(ulong address, uint bytes)
        {
            log.Line("gfx: the RLC's clear-state buffer (gfx_v11_0_init_csb)");
            log.Write(gc.RLC_CSIB_ADDR_HI, (uint)(address >> 32));
            log.Write(gc.RLC_CSIB_ADDR_LO, (uint)address & 0xFFFFFFFC);
            log.Write(gc.RLC_CSIB_LENGTH, bytes);
        }

        /// <summary><c>gfx_v11_0_cp_gfx_enable()</c>: ME and PFP halted or run, <c>CP_STAT</c> awaited at 0.</summary>
        public void EnableGraphicsMicroEngines(bool enable)
        {
            const uint halts = GcRegisters.CP_ME_CNTL__ME_HALT_MASK | GcRegisters.CP_ME_CNTL__PFP_HALT_MASK;
            log.Request(gc.CP_ME_CNTL, log.Mmio.Read(gc.CP_ME_CNTL) & ~halts | (enable ? 0 : halts));
            log.Await(gc.CP_STAT, uint.MaxValue, 0, timeouts.EnginePoll);
        }

        /// <summary>
        /// <c>gfx_v11_0_cp_gfx_resume()</c> for ring 0, the one ring amdgpu binds by registers (<c>amdgpu_async_gfx_ring=0</c>:
        /// no KIQ or MES maps it): the write-pointer delay, VMID 0, then under <c>GRBM_GFX_CNTL</c>'s selection of pipe 0
        /// (<c>gfx_v11_0_cp_gfx_switch_pipe()</c>) the ring's size, pointers and their memory, its base, <c>CP_RB_ACTIVE</c>,
        /// and its doorbell (<c>gfx_v11_0_cp_gfx_set_doorbell()</c>). The ring registers are banked by pipe; pipe 0 is the
        /// selection's resting value, so their put-back at the stop reaches the same bank. The write pointer is not read back:
        /// the CP may already have moved it.
        /// </summary>
        public void BindGraphicsRing(ulong ring, uint ringBytes, ulong readPointer, ulong writePointer, uint doorbellDword)
        {
            log.Line("gfx: graphics ring 0 bound directly (gfx_v11_0_cp_gfx_resume, legacy ring)");
            log.Write(gc.CP_RB_WPTR_DELAY, 0);
            log.Write(gc.CP_RB_VMID, 0);
            lock (_selection)
            {
                Select(default);
                uint size = (uint)BitOperations.Log2(ringBytes / 8);
                uint control = Field.Set(0, GcRegisters.CP_RB0_CNTL__RB_BUFSZ_MASK, GcRegisters.CP_RB0_CNTL__RB_BUFSZ__SHIFT, size);
                control = Field.Set(control, GcRegisters.CP_RB0_CNTL__RB_BLKSZ_MASK, GcRegisters.CP_RB0_CNTL__RB_BLKSZ__SHIFT, size - 2);
                control = Field.Set(control, GcRegisters.CP_RB0_CNTL__KMD_QUEUE_MASK, GcRegisters.CP_RB0_CNTL__KMD_QUEUE__SHIFT, 1);
                log.Write(gc.CP_RB0_CNTL, control);
                log.Write(gc.CP_RB0_WPTR, 0, 0);
                log.Write(gc.CP_RB0_WPTR_HI, 0, 0);
                log.Write(gc.CP_RB0_RPTR_ADDR, (uint)readPointer);
                log.Write(gc.CP_RB0_RPTR_ADDR_HI, (uint)(readPointer >> 32) & GcRegisters.CP_RB0_RPTR_ADDR_HI__RB_RPTR_ADDR_HI_MASK);
                log.Write(gc.CP_RB_WPTR_POLL_ADDR_LO, (uint)writePointer);
                log.Write(gc.CP_RB_WPTR_POLL_ADDR_HI, (uint)(writePointer >> 32));
                RegisterLog.Delay(TimeSpan.FromMilliseconds(1));
                log.Write(gc.CP_RB0_CNTL, control);
                ulong rb = ring >> 8;
                log.Write(gc.CP_RB0_BASE, (uint)rb);
                log.Write(gc.CP_RB0_BASE_HI, (uint)(rb >> 32));
                log.Write(gc.CP_RB_ACTIVE, 1);
                uint doorbell = log.Mmio.Read(gc.CP_RB_DOORBELL_CONTROL);
                doorbell = Field.Set(doorbell, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_OFFSET_MASK, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_OFFSET__SHIFT, doorbellDword);
                doorbell = Field.Set(doorbell, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_EN_MASK, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_EN__SHIFT, 1);
                log.Write(gc.CP_RB_DOORBELL_CONTROL, doorbell);
                log.Write(gc.CP_RB_DOORBELL_RANGE_LOWER,
                    Field.Set(0, GcRegisters.CP_RB_DOORBELL_RANGE_LOWER__DOORBELL_RANGE_LOWER_MASK, GcRegisters.CP_RB_DOORBELL_RANGE_LOWER__DOORBELL_RANGE_LOWER__SHIFT, doorbellDword));
                log.Write(gc.CP_RB_DOORBELL_RANGE_UPPER, GcRegisters.CP_RB_DOORBELL_RANGE_UPPER__DOORBELL_RANGE_UPPER_MASK);
            }
        }

        /// <summary><c>gfx_v11_0_cp_gfx_start()</c>'s register writes: <c>CP_MAX_CONTEXT</c> (<c>max_hw_contexts</c> 8, less one) and <c>CP_DEVICE_ID</c>.</summary>
        public void InitGraphicsContexts()
        {
            const uint maxHwContexts = 8;
            log.Write(gc.CP_MAX_CONTEXT, maxHwContexts - 1);
            log.Write(gc.CP_DEVICE_ID, 1);
        }

        /// <summary>
        /// <c>gfx_v11_0_set_gfx_eop_interrupt_state(adev, 0, 0, ENABLE)</c>: ring 0's end-of-pipe interrupt
        /// (<c>CP_INT_CNTL_RING0</c>'s time-stamp and generic-0 enables).
        /// </summary>
        public void EnableGraphicsEopInterrupt()
        {
            const uint bits = GcRegisters.CP_INT_CNTL_RING0__TIME_STAMP_INT_ENABLE_MASK | GcRegisters.CP_INT_CNTL_RING0__GENERIC0_INT_ENABLE_MASK;
            log.Modify(gc.CP_INT_CNTL_RING0, bits, bits);
        }

        /// <summary>Whether the slot's queue is active, under its selection.</summary>
        public bool ComputeQueueActive(QueueSlot slot)
        {
            lock (_selection)
            {
                Select(slot);
                try
                {
                    return (log.Mmio.Read(gc.CP_HQD_ACTIVE) & GcRegisters.CP_HQD_ACTIVE__ACTIVE_MASK) != 0;
                }
                finally
                {
                    Select(default);
                }
            }
        }

        private bool AwaitInactive(TimeSpan timeout, bool throwOnTimeout)
        {
            try
            {
                log.Await(gc.CP_HQD_ACTIVE, GcRegisters.CP_HQD_ACTIVE__ACTIVE_MASK, 0, timeout);
                return true;
            }
            catch (BringUpStoppedException) when (!throwOnTimeout)
            {
                return false;
            }
        }

        /// <summary><c>soc21_grbm_select(adev, me, pipe, queue, 0)</c>: which queue's banked registers the next accesses reach.</summary>
        private void Select(QueueSlot slot)
        {
            uint value = Field.Set(0, GcRegisters.GRBM_GFX_CNTL__PIPEID_MASK, GcRegisters.GRBM_GFX_CNTL__PIPEID__SHIFT, (uint)slot.Pipe);
            value = Field.Set(value, GcRegisters.GRBM_GFX_CNTL__MEID_MASK, GcRegisters.GRBM_GFX_CNTL__MEID__SHIFT, (uint)slot.Me);
            value = Field.Set(value, GcRegisters.GRBM_GFX_CNTL__QUEUEID_MASK, GcRegisters.GRBM_GFX_CNTL__QUEUEID__SHIFT, (uint)slot.Queue);
            log.Request(gc.GRBM_GFX_CNTL, value);
        }

        /// <summary>
        /// <c>amdgpu_gfx_rlc_enter_safe_mode()</c>: with the RLC running and GC 11.0.1's clock-gating support
        /// (<c>soc21_common_early_init()</c>'s <c>AMD_CG_SUPPORT_GFX_CGCG|MGCG</c>), <c>gfx_v11_0_set_safe_mode()</c>: the RLC
        /// asked to hold the core's clocks while queues are reset, its acknowledgement awaited.
        /// </summary>
        private void EnterSafeMode()
        {
            if ((log.Mmio.Read(gc.RLC_CNTL) & GcRegisters.RLC_CNTL__RLC_ENABLE_F32_MASK) == 0)
                return;
            _safeMode = true;
            log.Request(gc.RLC_SAFE_MODE, GcRegisters.RLC_SAFE_MODE__CMD_MASK | 1u << GcRegisters.RLC_SAFE_MODE__MESSAGE__SHIFT);
            try
            {
                log.Await(gc.RLC_SAFE_MODE, GcRegisters.RLC_SAFE_MODE__CMD_MASK, 0);
            }
            catch (BringUpStoppedException)
            {
                // gfx_v11_0_set_safe_mode() waits usec_timeout and goes on either way.
            }
        }

        /// <summary><c>gfx_v11_0_unset_safe_mode()</c>.</summary>
        private void ExitSafeMode()
        {
            if (!_safeMode)
                return;
            _safeMode = false;
            log.Request(gc.RLC_SAFE_MODE, GcRegisters.RLC_SAFE_MODE__CMD_MASK);
        }

        private bool _safeMode;

        /// <summary>amdgpu's <c>srbm_mutex</c>: one <c>GRBM_GFX_CNTL</c> selection at a time.</summary>
        private readonly System.Threading.Lock _selection = new System.Threading.Lock();

        /// <summary>
        /// What a hung queue left, as amdgpu's devcoredump reads it first: which blocks the GRBM sees busy, what the CP waits
        /// on, and where graphics ring 0's read pointer stopped against its write pointer.
        /// </summary>
        public string DescribeHang()
        {
            AmdMmio mmio = log.Mmio;
            return $"GRBM_STATUS 0x{mmio.Read(gc.GRBM_STATUS):x8}, GRBM_STATUS2 0x{mmio.Read(gc.GRBM_STATUS2):x8}, CP_STAT 0x{mmio.Read(gc.CP_STAT):x8}, " +
                   $"CP_BUSY_STAT 0x{mmio.Read(gc.CP_BUSY_STAT):x8}, CP_CPF_STATUS 0x{mmio.Read(gc.CP_CPF_STATUS):x8}, CP_CPC_STATUS 0x{mmio.Read(gc.CP_CPC_STATUS):x8}, " +
                   $"CP_RB0_RPTR 0x{mmio.Read(gc.CP_RB0_RPTR):x}, CP_RB0_WPTR 0x{mmio.Read(gc.CP_RB0_WPTR):x}";
        }

        /// <summary>The success test: the CP idle and unhalted, the RLC booted, the GRBM quiet.</summary>
        public GfxState ReadState()
        {
            AmdMmio mmio = log.Mmio;
            return new GfxState(mmio.Read(gc.GRBM_STATUS), mmio.Read(gc.CP_STAT), mmio.Read(gc.CP_ME_CNTL), mmio.Read(gc.CP_MEC_CNTL),
                mmio.Read(gc.RLC_RLCS_BOOTLOAD_STATUS));
        }
    }

    /// <summary>The graphics core's status registers, read together.</summary>
    public readonly record struct GfxState(uint GrbmStatus, uint CpStat, uint CpMeCntl, uint CpMecCntl, uint RlcBootloadStatus)
    {
        public bool MicroEnginesRunning => (CpMeCntl & (GcRegisters.CP_ME_CNTL__ME_HALT_MASK | GcRegisters.CP_ME_CNTL__PFP_HALT_MASK)) == 0
                                           && (CpMecCntl & GcRegisters.CP_MEC_CNTL__MEC_ME1_HALT_MASK) == 0;

        public bool RlcBooted => (RlcBootloadStatus & GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE_MASK) != 0;

        /// <summary>Nothing for the CP to do and the GRBM's GUI idle: what a running CP with no queue reads.</summary>
        public bool Idle => CpStat == 0 && (GrbmStatus & GcRegisters.GRBM_STATUS__GUI_ACTIVE_MASK) == 0;

        public override string ToString()
            => $"GRBM_STATUS 0x{GrbmStatus:x8}, CP_STAT 0x{CpStat:x8}, CP_ME_CNTL 0x{CpMeCntl:x8}, CP_MEC_CNTL 0x{CpMecCntl:x8}, RLC_RLCS_BOOTLOAD_STATUS 0x{RlcBootloadStatus:x8}";
    }
}

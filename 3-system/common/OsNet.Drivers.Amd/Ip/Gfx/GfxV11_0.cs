using System;
using System.Threading;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// GC 11.0.1's graphics core as <c>gfx_v11_0_hw_init()</c> starts it under PSP loading, up to the CP running with no
    /// queue (GPU-Device-Bringup.md steps 33-38): the RLC's autoload awaited, golden settings, VMID 0's shader memory
    /// configuration, the save/restore machine, and the CP's micro engines unhalted. The GC hub (step 34) is
    /// <see cref="Memory.GfxhubV3_0"/>'s; queues, doorbells and rings are R7's.
    /// </summary>
    /// <remarks>
    /// <para>Left for the queues that use them (R7, R10), with the reason each is not needed by a CP with no queue:
    /// the CP's doorbell ranges (<c>gfx_v11_0_cp_set_doorbell_range()</c>: which doorbells the CP listens to); the RLC's
    /// clear-state buffer (<c>gfx_v11_0_init_csb()</c>: the context state a graphics ring's <c>CLEAR_STATE</c> and the RLC's
    /// power-gating restore use; gating stays off, §3); and <c>gfx_v11_0_constants_init()</c>'s reads of the render
    /// backends and CUs, <c>DB_RING_CONTROL</c>, and the compute and GDS VMIDs 8-15, which os.net does not use (§4.4).</para>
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

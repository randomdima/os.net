using System;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>
    /// The graphics core's own memory hub, GC 11's <c>gfxhub_v3_0.c</c>, set up as <c>gfx_v11_0_gfxhub_enable()</c> does
    /// once the RLC has booted (GPU-Device-Bringup.md step 34): VMID 0 over the same flat GART and system aperture as
    /// MMHUB's (<see cref="MmhubV3_0_1"/>), so the CP, the RLC and SDMA see memory as the other engines do.
    /// </summary>
    /// <remarks>
    /// <para>Only VMID 0 (GPU-Device-Plan.md §4.4): amdgpu's <c>gfxhub_v3_0_setup_vmid_config()</c> enables 1-15 for
    /// per-process tables, which os.net does not have. Context 0's fault interrupts stay off until a GC client makes
    /// accesses (R7) and the IH has a handler for the GC's faults.</para>
    /// <para>Its registers are GC's, so they read garbage while the core is powered down: nothing here runs before the
    /// RLC's autoload completes, and the TLB flush is skipped when the core is not on (<c>gmc_v11_0_flush_gpu_tlb()</c>'s
    /// <c>is_poweron</c> test).</para>
    /// </remarks>
    public sealed class GfxhubV3_0(GcRegisters gc, RegisterLog log, BringUpTimeouts timeouts)
    {
        private const int InvalidationEngines = 18;
        private const int ApertureShift = 18;

        private readonly Lock _flush = new Lock();
        private volatile bool _on;

        public long Flushes { get; private set; }

        /// <summary>
        /// <c>gfxhub_v3_0_gart_enable()</c> for VMID 0 and <c>gfxhub_v3_0_set_fault_enable_default(true)</c>, then a TLB flush
        /// (<c>gfx_v11_0_gfxhub_enable()</c>). The arguments are MMHUB's (<see cref="MmhubV3_0_1.EnableGart"/>).
        /// </summary>
        public void EnableGart(FrameBufferWindow window, Gart gart, ulong scratchPhysical, ulong dummyPhysical)
        {
            log.Line("gfxhub: VMID 0 page table (gfxhub_v3_0_init_gart_aperture_regs)");
            ulong tableBase = gart.TablePhysical | (ulong)PteFlags.Valid;
            log.Write(gc.GCVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0), (uint)tableBase);
            log.Write(gc.GCVM_CONTEXT_PAGE_TABLE_BASE_ADDR_HI32(0), (uint)(tableBase >> 32));
            log.Write(gc.GCVM_CONTEXT_PAGE_TABLE_START_ADDR_LO32(0), (uint)(gart.Start >> 12));
            log.Write(gc.GCVM_CONTEXT_PAGE_TABLE_START_ADDR_HI32(0), (uint)(gart.Start >> 44));
            log.Write(gc.GCVM_CONTEXT_PAGE_TABLE_END_ADDR_LO32(0), (uint)(gart.End >> 12));
            log.Write(gc.GCVM_CONTEXT_PAGE_TABLE_END_ADDR_HI32(0), (uint)(gart.End >> 44));

            log.Line("gfxhub: system aperture over the frame buffer, AGP off (gfxhub_v3_0_init_system_aperture_regs)");
            const ulong agpStart = 0xFFFF_FFFF_FFFF, agpEnd = 0;
            log.Write(gc.GCMC_VM_AGP_BASE, 0);
            log.Write(gc.GCMC_VM_AGP_BOT, (uint)(agpStart >> 24));
            log.Write(gc.GCMC_VM_AGP_TOP, (uint)(agpEnd >> 24));
            log.Write(gc.GCMC_VM_SYSTEM_APERTURE_LOW_ADDR, (uint)(Math.Min(window.Base, agpStart) >> ApertureShift));
            log.Write(gc.GCMC_VM_SYSTEM_APERTURE_HIGH_ADDR, (uint)(Math.Max(window.Top, agpEnd) >> ApertureShift));
            log.Write(gc.GCMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_LSB, (uint)(scratchPhysical >> 12));
            log.Write(gc.GCMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_MSB, (uint)(scratchPhysical >> 44));
            log.Write(gc.GCVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_LO32, (uint)(dummyPhysical >> 12));
            log.Write(gc.GCVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_HI32, (uint)(dummyPhysical >> 44));
            log.Modify(gc.GCVM_L2_PROTECTION_FAULT_CNTL2, GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL2__ACTIVE_PAGE_MIGRATION_PTE_READ_RETRY_MASK,
                GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL2__ACTIVE_PAGE_MIGRATION_PTE_READ_RETRY_MASK);

            log.Line("gfxhub: L1 TLB (gfxhub_v3_0_init_tlb_regs)");
            uint tlb = log.Read(gc.GCMC_VM_MX_L1_TLB_CNTL);
            tlb = Field.Set(tlb, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__ENABLE_L1_TLB_MASK, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__ENABLE_L1_TLB__SHIFT, 1);
            tlb = Field.Set(tlb, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__SYSTEM_ACCESS_MODE_MASK, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__SYSTEM_ACCESS_MODE__SHIFT, 3);
            tlb = Field.Set(tlb, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__ENABLE_ADVANCED_DRIVER_MODEL_MASK, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__ENABLE_ADVANCED_DRIVER_MODEL__SHIFT, 1);
            tlb = Field.Set(tlb, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__SYSTEM_APERTURE_UNMAPPED_ACCESS_MASK, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__SYSTEM_APERTURE_UNMAPPED_ACCESS__SHIFT, 0);
            tlb = Field.Set(tlb, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__ECO_BITS_MASK, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__ECO_BITS__SHIFT, 0);
            tlb = Field.Set(tlb, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__MTYPE_MASK, GcRegisters.GCMC_VM_MX_L1_TLB_CNTL__MTYPE__SHIFT, (uint)MemoryType.Uncached);
            log.Write(gc.GCMC_VM_MX_L1_TLB_CNTL, tlb);

            log.Line("gfxhub: L2 cache (gfxhub_v3_0_init_cache_regs)");
            uint l2 = log.Read(gc.GCVM_L2_CNTL);
            l2 = Field.Set(l2, GcRegisters.GCVM_L2_CNTL__ENABLE_L2_CACHE_MASK, GcRegisters.GCVM_L2_CNTL__ENABLE_L2_CACHE__SHIFT, 1);
            l2 = Field.Set(l2, GcRegisters.GCVM_L2_CNTL__ENABLE_L2_FRAGMENT_PROCESSING_MASK, GcRegisters.GCVM_L2_CNTL__ENABLE_L2_FRAGMENT_PROCESSING__SHIFT, 0);
            l2 = Field.Set(l2, GcRegisters.GCVM_L2_CNTL__ENABLE_DEFAULT_PAGE_OUT_TO_SYSTEM_MEMORY_MASK, GcRegisters.GCVM_L2_CNTL__ENABLE_DEFAULT_PAGE_OUT_TO_SYSTEM_MEMORY__SHIFT, 1);
            l2 = Field.Set(l2, GcRegisters.GCVM_L2_CNTL__L2_PDE0_CACHE_TAG_GENERATION_MODE_MASK, GcRegisters.GCVM_L2_CNTL__L2_PDE0_CACHE_TAG_GENERATION_MODE__SHIFT, 0);
            l2 = Field.Set(l2, GcRegisters.GCVM_L2_CNTL__PDE_FAULT_CLASSIFICATION_MASK, GcRegisters.GCVM_L2_CNTL__PDE_FAULT_CLASSIFICATION__SHIFT, 0);
            l2 = Field.Set(l2, GcRegisters.GCVM_L2_CNTL__CONTEXT1_IDENTITY_ACCESS_MODE_MASK, GcRegisters.GCVM_L2_CNTL__CONTEXT1_IDENTITY_ACCESS_MODE__SHIFT, 1);
            l2 = Field.Set(l2, GcRegisters.GCVM_L2_CNTL__IDENTITY_MODE_FRAGMENT_SIZE_MASK, GcRegisters.GCVM_L2_CNTL__IDENTITY_MODE_FRAGMENT_SIZE__SHIFT, 0);
            log.Write(gc.GCVM_L2_CNTL, l2);
            log.Request(gc.GCVM_L2_CNTL2, log.Read(gc.GCVM_L2_CNTL2) | GcRegisters.GCVM_L2_CNTL2__INVALIDATE_ALL_L1_TLBS_MASK | GcRegisters.GCVM_L2_CNTL2__INVALIDATE_L2_CACHE_MASK);
            // gmc.translate_further is false on GFX11: amdgpu's second pair of values.
            uint l2c3 = Field.Set(Gc1100Defaults.GCVM_L2_CNTL3_DEFAULT, GcRegisters.GCVM_L2_CNTL3__BANK_SELECT_MASK, GcRegisters.GCVM_L2_CNTL3__BANK_SELECT__SHIFT, 9);
            l2c3 = Field.Set(l2c3, GcRegisters.GCVM_L2_CNTL3__L2_CACHE_BIGK_FRAGMENT_SIZE_MASK, GcRegisters.GCVM_L2_CNTL3__L2_CACHE_BIGK_FRAGMENT_SIZE__SHIFT, 6);
            log.Write(gc.GCVM_L2_CNTL3, l2c3);
            uint l2c4 = Field.Set(Gc1100Defaults.GCVM_L2_CNTL4_DEFAULT, GcRegisters.GCVM_L2_CNTL4__VMC_TAP_PDE_REQUEST_PHYSICAL_MASK, GcRegisters.GCVM_L2_CNTL4__VMC_TAP_PDE_REQUEST_PHYSICAL__SHIFT, 0);
            l2c4 = Field.Set(l2c4, GcRegisters.GCVM_L2_CNTL4__VMC_TAP_PTE_REQUEST_PHYSICAL_MASK, GcRegisters.GCVM_L2_CNTL4__VMC_TAP_PTE_REQUEST_PHYSICAL__SHIFT, 0);
            log.Write(gc.GCVM_L2_CNTL4, l2c4);
            log.Write(gc.GCVM_L2_CNTL5, Field.Set(Gc1100Defaults.GCVM_L2_CNTL5_DEFAULT, GcRegisters.GCVM_L2_CNTL5__L2_CACHE_SMALLK_FRAGMENT_SIZE_MASK,
                GcRegisters.GCVM_L2_CNTL5__L2_CACHE_SMALLK_FRAGMENT_SIZE__SHIFT, 0));

            log.Line("gfxhub: VMID 0 on, flat (gfxhub_v3_0_enable_system_domain)");
            uint context = log.Read(gc.GCVM_CONTEXT_CNTL(0));
            context = Field.Set(context, GcRegisters.GCVM_CONTEXT_CNTL__ENABLE_CONTEXT_MASK, GcRegisters.GCVM_CONTEXT_CNTL__ENABLE_CONTEXT__SHIFT, 1);
            context = Field.Set(context, GcRegisters.GCVM_CONTEXT_CNTL__PAGE_TABLE_DEPTH_MASK, GcRegisters.GCVM_CONTEXT_CNTL__PAGE_TABLE_DEPTH__SHIFT, 0);
            context = Field.Set(context, GcRegisters.GCVM_CONTEXT_CNTL__RETRY_PERMISSION_OR_INVALID_PAGE_FAULT_MASK,
                GcRegisters.GCVM_CONTEXT_CNTL__RETRY_PERMISSION_OR_INVALID_PAGE_FAULT__SHIFT, 0);
            log.Write(gc.GCVM_CONTEXT_CNTL(0), context);

            log.Line("gfxhub: identity aperture off (gfxhub_v3_0_disable_identity_aperture)");
            log.Write(gc.GCVM_L2_CONTEXT1_IDENTITY_APERTURE_LOW_ADDR_LO32, 0xFFFFFFFF);
            log.Write(gc.GCVM_L2_CONTEXT1_IDENTITY_APERTURE_LOW_ADDR_HI32, 0x0000000F);
            log.Write(gc.GCVM_L2_CONTEXT1_IDENTITY_APERTURE_HIGH_ADDR_LO32, 0);
            log.Write(gc.GCVM_L2_CONTEXT1_IDENTITY_APERTURE_HIGH_ADDR_HI32, 0);
            log.Write(gc.GCVM_L2_CONTEXT_IDENTITY_PHYSICAL_OFFSET_LO32, 0);
            log.Write(gc.GCVM_L2_CONTEXT_IDENTITY_PHYSICAL_OFFSET_HI32, 0);

            log.Line("gfxhub: invalidation engines over every address (gfxhub_v3_0_program_invalidation)");
            for (int engine = 0; engine < InvalidationEngines; engine++)
            {
                log.Write(gc.GCVM_INVALIDATE_ENG_ADDR_RANGE_LO32(engine), 0xFFFFFFFF);
                log.Write(gc.GCVM_INVALIDATE_ENG_ADDR_RANGE_HI32(engine), 0x1F);
            }

            log.Line("gfxhub: no CP halt on a fault, faults to the default page (gfxhub_v3_0_set_fault_enable_default)");
            log.Modify(gc.CP_DEBUG, GcRegisters.CP_DEBUG__CPG_UTCL1_ERROR_HALT_DISABLE_MASK, GcRegisters.CP_DEBUG__CPG_UTCL1_ERROR_HALT_DISABLE_MASK);
            const uint defaults = GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__RANGE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__PDE0_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__PDE1_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__PDE2_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__TRANSLATE_FURTHER_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__NACK_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__DUMMY_PAGE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__VALID_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__READ_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__WRITE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__EXECUTE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK;
            // CRASH_ON_NO_RETRY_FAULT and CRASH_ON_RETRY_FAULT take !value: 0.
            const uint crash = GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__CRASH_ON_NO_RETRY_FAULT_MASK | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__CRASH_ON_RETRY_FAULT_MASK;
            log.Modify(gc.GCVM_L2_PROTECTION_FAULT_CNTL, defaults | crash, defaults);
            _on = true;
            FlushTlb(log);
        }

        /// <summary>
        /// <c>gmc_v11_0_flush_gpu_tlb()</c> for VMID 0 on the GC hub, the MMIO path before KIQ or MES exist: engine 17's
        /// request and its acknowledgement, without the semaphore, which amdgpu takes on MMHUB only
        /// (<c>gmc_v11_0_use_invalidate_semaphore()</c>). Nothing while the hub is off.
        /// </summary>
        public void FlushTlb(RegisterLog exchanges = null)
        {
            if (!_on)
                return;
            const uint request = GcRegisters.GCVM_INVALIDATE_ENG_REQ__PER_VMID_INVALIDATE_REQ_MASK & (1u << GcRegisters.GCVM_INVALIDATE_ENG_REQ__PER_VMID_INVALIDATE_REQ__SHIFT)
                | GcRegisters.GCVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PTES_MASK
                | GcRegisters.GCVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PDE0_MASK
                | GcRegisters.GCVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PDE1_MASK
                | GcRegisters.GCVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PDE2_MASK
                | GcRegisters.GCVM_INVALIDATE_ENG_REQ__INVALIDATE_L1_PTES_MASK;
            Register req = gc.GCVM_INVALIDATE_ENG_REQ(MmhubV3_0_1.GartInvalidationEngine);
            Register ack = gc.GCVM_INVALIDATE_ENG_ACK(MmhubV3_0_1.GartInvalidationEngine);
            lock (_flush)
            {
                if (exchanges != null)
                {
                    exchanges.Line("gfxhub: VMID 0's TLB flush on engine 17 (gmc_v11_0_flush_gpu_tlb)");
                    exchanges.Request(req, request, "GCVM_INVALIDATE_ENG17_REQ");
                    exchanges.Await(ack, 1, 1, timeouts.Handshake, "GCVM_INVALIDATE_ENG17_ACK");
                }
                else
                {
                    AmdMmio mmio = log.Mmio;
                    mmio.Write(req, request);
                    long started = Stopwatch.GetTimestamp();
                    while ((mmio.Read(ack) & 1) == 0)
                    {
                        if (Stopwatch.GetElapsedTime(started) > timeouts.Handshake)
                            throw new BringUpStoppedException($"gfxhub: the TLB flush's acknowledgement did not come within {timeouts.Handshake.TotalMilliseconds} ms");
                        Thread.SpinWait(20);
                    }
                }
                Flushes++;
            }
        }

        /// <summary>The hub's registers are about to be put back: no more flushes.</summary>
        public void Disable() => _on = false;

        /// <summary>
        /// The protection fault the hub recorded, and clears it for the next (<c>gmc_v11_0_process_interrupt()</c>,
        /// <c>gfxhub_v3_0_print_l2_protection_fault_status()</c>); the status's <c>CID</c> names the client.
        /// </summary>
        public (uint Status, ulong Address) TakeFault()
        {
            AmdMmio mmio = log.Mmio;
            uint status = mmio.Read(gc.GCVM_L2_PROTECTION_FAULT_STATUS);
            ulong address = (ulong)mmio.Read(gc.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) << 12 | (ulong)(mmio.Read(gc.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) & 0xF) << 44;
            Register control = gc.GCVM_L2_PROTECTION_FAULT_CNTL;
            mmio.Write(control, mmio.Read(control) | GcRegisters.GCVM_L2_PROTECTION_FAULT_CNTL__CLEAR_PROTECTION_FAULT_STATUS_ADDR_MASK);
            return (status, address);
        }

        /// <summary><c>gfxhub_v3_0.c</c>'s <c>gfxhub_client_ids</c>, by <c>CID</c>.</summary>
        private static readonly string[] s_clients =
            ["CB/DB", "Reserved", "GE1", "GE2", "CPF", "CPC", "CPG", "RLC", "TCP", "SQC (inst)", "SQC (data)", "SQG", "Reserved", "SDMA0", "SDMA1", "GCR", "SDMA2", "SDMA3"];

        /// <summary>The status's client ID (<c>CID</c>).</summary>
        public static uint Client(uint status)
            => Field.Get(status, GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__CID_MASK, GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__CID__SHIFT);

        public static string ClientName(uint client) => client < s_clients.Length ? s_clients[client] : "unknown";

        /// <summary>
        /// Which of os.net's queues a client's access comes from: CPC the compute queue's, CPF and CPG the graphics ring's
        /// fetches, SDMA0 its ring's; CB/DB and GE only a draw's; TCP, SQC and SQG a shader's, on either queue that runs one.
        /// </summary>
        public static GcClientQueues QueuesOf(uint client) => ClientName(client) switch
        {
            "CPC" => GcClientQueues.Compute,
            "CPF" or "CPG" or "CB/DB" or "GE1" or "GE2" => GcClientQueues.Graphics,
            "SDMA0" => GcClientQueues.Sdma,
            "TCP" or "SQC (inst)" or "SQC (data)" or "SQG" => GcClientQueues.Shaders,
            _ => GcClientQueues.None,
        };

        /// <summary>A fault status as amdgpu prints it: the client, read or write, and what kind of fault.</summary>
        public static string Describe(uint status)
        {
            uint Get(uint mask, int shift) => Field.Get(status, mask, shift);
            return $"CID 0x{Client(status):x2} ({ClientName(Client(status))}), " +
                   $"{(Get(GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__RW_MASK, GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__RW__SHIFT) != 0 ? "write" : "read")}, " +
                   $"mapping error {Get(GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__MAPPING_ERROR_MASK, GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__MAPPING_ERROR__SHIFT)}, " +
                   $"permission faults 0x{Get(GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__PERMISSION_FAULTS_MASK, GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__PERMISSION_FAULTS__SHIFT):x}, " +
                   $"walker error {Get(GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__WALKER_ERROR_MASK, GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__WALKER_ERROR__SHIFT)}, " +
                   $"vmid {Get(GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__VMID_MASK, GcRegisters.GCVM_L2_PROTECTION_FAULT_STATUS__VMID__SHIFT)}";
        }
    }

    /// <summary>The queues a GC hub client's accesses come from (<see cref="GfxhubV3_0.QueuesOf"/>).</summary>
    public enum GcClientQueues
    {
        None,
        Sdma,
        Compute,
        Graphics,
        /// <summary>A shader's: the compute queue's dispatches or the graphics ring's draws and dispatches.</summary>
        Shaders,
    }
}

using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>The frame-buffer window the firmware set in MMHUB, read and never written (GPU-Device-Bringup.md step 10).</summary>
    /// <param name="Base">The carve-out's first GPU address (<c>FB_LOCATION_BASE</c> &lt;&lt; 24).</param>
    /// <param name="Top">Its last GPU address (<c>FB_LOCATION_TOP</c> &lt;&lt; 24 | 0xFFFFFF).</param>
    /// <param name="Physical">Its first physical address (<c>FB_OFFSET</c> &lt;&lt; 24), where the CPU reaches it.</param>
    public readonly record struct FrameBufferWindow(ulong Base, ulong Top, ulong Physical)
    {
        public ulong Size => Top - Base + 1;

        public override string ToString() => $"GPU 0x{Base:x}-0x{Top:x} = CPU 0x{Physical:x} ({Size >> 20} MiB)";
    }

    /// <summary>
    /// MMHUB 3.0.1, the memory hub every engine but the graphics core reaches memory through: amdgpu's
    /// <c>mmhub_v3_0_1.c</c> as <c>gmc_v11_0_gart_enable()</c> drives it (GPU-Device-Bringup.md step 13), for VMID 0 only.
    /// </summary>
    /// <remarks>
    /// amdgpu also enables VMIDs 1-15 (<c>mmhub_v3_0_1_setup_vmid_config()</c>) for per-process page tables. os.net runs
    /// VMID 0 only (GPU-Device-Plan.md §4.4), so they stay as the firmware left them (off), and VM-fault interrupts are
    /// enabled on context 0 alone (<c>amdgpu_gmc_set_vm_fault_masks()</c> sets them on all 16).
    /// </remarks>
    public sealed class MmhubV3_0_1(MmhubRegisters mm, RegisterLog log)
    {
        /// <summary>amdgpu's GART invalidation engine (<c>gmc_v11_0_flush_gpu_tlb()</c>: "Use register 17 for GART").</summary>
        public const int GartInvalidationEngine = 17;

        /// <summary>The invalidation engines <c>mmhub_v3_0_1_program_invalidation()</c> opens to every address.</summary>
        private const int InvalidationEngines = 18;

        /// <summary>The system aperture's unit: <c>SYSTEM_APERTURE_LOW/HIGH_ADDR</c> hold an address &gt;&gt; 18.</summary>
        private const int ApertureShift = 18;

        private readonly System.Threading.Lock _flush = new System.Threading.Lock();

        public MmhubRegisters Registers => mm;

        /// <summary>Flushes done since the GART was enabled, and the last one's time in µs.</summary>
        public long Flushes { get; private set; }

        public double LastFlushMicroseconds { get; private set; }

        /// <summary><c>mmhub_v3_0_1_get_fb_location()</c>, <c>mmhub_v3_0_1_get_mc_fb_offset()</c>.</summary>
        public FrameBufferWindow ReadFrameBuffer()
        {
            ulong fbBase = (ulong)(log.Inspect(mm.MMMC_VM_FB_LOCATION_BASE) & MmhubRegisters.MMMC_VM_FB_LOCATION_BASE__FB_BASE_MASK) << 24;
            ulong fbTop = (ulong)(log.Inspect(mm.MMMC_VM_FB_LOCATION_TOP) & MmhubRegisters.MMMC_VM_FB_LOCATION_TOP__FB_TOP_MASK) << 24 | 0xFFFFFF;
            ulong fbOffset = (ulong)(log.Inspect(mm.MMMC_VM_FB_OFFSET) & MmhubRegisters.MMMC_VM_FB_OFFSET__FB_OFFSET_MASK) << 24;
            return new FrameBufferWindow(fbBase, fbTop, fbOffset);
        }

        /// <summary>True when VMID 0 is on: a previous driver's state, since the firmware leaves it off (R1).</summary>
        public bool ContextZeroEnabled
            => (log.Read(mm.MMVM_CONTEXT_CNTL(0)) & MmhubRegisters.MMVM_CONTEXT_CNTL__ENABLE_CONTEXT_MASK) != 0;

        /// <summary>
        /// <c>mmhub_v3_0_1_gart_enable()</c> for VMID 0, then <c>mmhub_v3_0_1_set_fault_enable_default(true)</c> (faults go
        /// to the default page; amdgpu's <c>vm_fault_stop</c> default), context 0's fault interrupts, and a TLB flush.
        /// </summary>
        /// <param name="window">The firmware's frame-buffer window; the system aperture covers exactly it, as amdgpu's with AGP off.</param>
        /// <param name="gart">VMID 0's flat table and range.</param>
        /// <param name="scratchPhysical">A carve-out page for accesses the system aperture cannot place (amdgpu's <c>mem_scratch</c>).</param>
        /// <param name="dummyPhysical">A system page that faulting accesses land in (amdgpu's <c>dummy_page_addr</c>).</param>
        public void EnableGart(FrameBufferWindow window, Gart gart, ulong scratchPhysical, ulong dummyPhysical)
        {
            log.Line("mmhub: VMID 0 page table (mmhub_v3_0_1_init_gart_aperture_regs)");
            ulong tableBase = gart.TablePhysical | (ulong)PteFlags.Valid;
            log.Write(mm.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0), (uint)tableBase);
            log.Write(mm.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_HI32(0), (uint)(tableBase >> 32));
            log.Write(mm.MMVM_CONTEXT_PAGE_TABLE_START_ADDR_LO32(0), (uint)(gart.Start >> 12));
            log.Write(mm.MMVM_CONTEXT_PAGE_TABLE_START_ADDR_HI32(0), (uint)(gart.Start >> 44));
            log.Write(mm.MMVM_CONTEXT_PAGE_TABLE_END_ADDR_LO32(0), (uint)(gart.End >> 12));
            log.Write(mm.MMVM_CONTEXT_PAGE_TABLE_END_ADDR_HI32(0), (uint)(gart.End >> 44));

            log.Line("mmhub: system aperture over the frame buffer, AGP off (mmhub_v3_0_1_init_system_aperture_regs)");
            const ulong agpStart = 0xFFFF_FFFF_FFFF, agpEnd = 0;           // amdgpu_gmc_set_agp_default()
            log.Write(mm.MMMC_VM_AGP_BASE, 0);
            log.Write(mm.MMMC_VM_AGP_BOT, (uint)(agpStart >> 24));
            log.Write(mm.MMMC_VM_AGP_TOP, (uint)(agpEnd >> 24));
            log.Write(mm.MMMC_VM_SYSTEM_APERTURE_LOW_ADDR, (uint)(System.Math.Min(window.Base, agpStart) >> ApertureShift));
            log.Write(mm.MMMC_VM_SYSTEM_APERTURE_HIGH_ADDR, (uint)(System.Math.Max(window.Top, agpEnd) >> ApertureShift));
            log.Write(mm.MMMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_LSB, (uint)(scratchPhysical >> 12));
            log.Write(mm.MMMC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_MSB, (uint)(scratchPhysical >> 44));
            log.Write(mm.MMVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_LO32, (uint)(dummyPhysical >> 12));
            log.Write(mm.MMVM_L2_PROTECTION_FAULT_DEFAULT_ADDR_HI32, (uint)(dummyPhysical >> 44));
            log.Modify(mm.MMVM_L2_PROTECTION_FAULT_CNTL2, MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL2__ACTIVE_PAGE_MIGRATION_PTE_READ_RETRY_MASK,
                MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL2__ACTIVE_PAGE_MIGRATION_PTE_READ_RETRY_MASK);

            log.Line("mmhub: L1 TLB (mmhub_v3_0_1_init_tlb_regs)");
            uint tlb = log.Read(mm.MMMC_VM_MX_L1_TLB_CNTL);
            tlb = Set(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ENABLE_L1_TLB_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ENABLE_L1_TLB__SHIFT, 1);
            tlb = Set(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__SYSTEM_ACCESS_MODE_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__SYSTEM_ACCESS_MODE__SHIFT, 3);
            tlb = Set(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ENABLE_ADVANCED_DRIVER_MODEL_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ENABLE_ADVANCED_DRIVER_MODEL__SHIFT, 1);
            tlb = Set(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__SYSTEM_APERTURE_UNMAPPED_ACCESS_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__SYSTEM_APERTURE_UNMAPPED_ACCESS__SHIFT, 0);
            tlb = Set(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ECO_BITS_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ECO_BITS__SHIFT, 0);
            tlb = Set(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__MTYPE_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__MTYPE__SHIFT, (uint)MemoryType.Uncached);
            log.Write(mm.MMMC_VM_MX_L1_TLB_CNTL, tlb);

            log.Line("mmhub: L2 cache (mmhub_v3_0_1_init_cache_regs)");
            uint l2 = log.Read(mm.MMVM_L2_CNTL);
            l2 = Set(l2, MmhubRegisters.MMVM_L2_CNTL__ENABLE_L2_CACHE_MASK, MmhubRegisters.MMVM_L2_CNTL__ENABLE_L2_CACHE__SHIFT, 1);
            l2 = Set(l2, MmhubRegisters.MMVM_L2_CNTL__ENABLE_L2_FRAGMENT_PROCESSING_MASK, MmhubRegisters.MMVM_L2_CNTL__ENABLE_L2_FRAGMENT_PROCESSING__SHIFT, 0);
            l2 = Set(l2, MmhubRegisters.MMVM_L2_CNTL__ENABLE_DEFAULT_PAGE_OUT_TO_SYSTEM_MEMORY_MASK, MmhubRegisters.MMVM_L2_CNTL__ENABLE_DEFAULT_PAGE_OUT_TO_SYSTEM_MEMORY__SHIFT, 1);
            l2 = Set(l2, MmhubRegisters.MMVM_L2_CNTL__L2_PDE0_CACHE_TAG_GENERATION_MODE_MASK, MmhubRegisters.MMVM_L2_CNTL__L2_PDE0_CACHE_TAG_GENERATION_MODE__SHIFT, 0);
            l2 = Set(l2, MmhubRegisters.MMVM_L2_CNTL__PDE_FAULT_CLASSIFICATION_MASK, MmhubRegisters.MMVM_L2_CNTL__PDE_FAULT_CLASSIFICATION__SHIFT, 0);
            l2 = Set(l2, MmhubRegisters.MMVM_L2_CNTL__CONTEXT1_IDENTITY_ACCESS_MODE_MASK, MmhubRegisters.MMVM_L2_CNTL__CONTEXT1_IDENTITY_ACCESS_MODE__SHIFT, 1);
            l2 = Set(l2, MmhubRegisters.MMVM_L2_CNTL__IDENTITY_MODE_FRAGMENT_SIZE_MASK, MmhubRegisters.MMVM_L2_CNTL__IDENTITY_MODE_FRAGMENT_SIZE__SHIFT, 0);
            log.Write(mm.MMVM_L2_CNTL, l2);
            uint l2Invalidate = MmhubRegisters.MMVM_L2_CNTL2__INVALIDATE_ALL_L1_TLBS_MASK | MmhubRegisters.MMVM_L2_CNTL2__INVALIDATE_L2_CACHE_MASK;
            log.Request(mm.MMVM_L2_CNTL2, log.Read(mm.MMVM_L2_CNTL2) | l2Invalidate);
            // gmc.translate_further is false on GFX11, so amdgpu takes the second pair of values.
            uint l2c3 = Set(Mmhub301Defaults.MMVM_L2_CNTL3_DEFAULT, MmhubRegisters.MMVM_L2_CNTL3__BANK_SELECT_MASK, MmhubRegisters.MMVM_L2_CNTL3__BANK_SELECT__SHIFT, 9);
            l2c3 = Set(l2c3, MmhubRegisters.MMVM_L2_CNTL3__L2_CACHE_BIGK_FRAGMENT_SIZE_MASK, MmhubRegisters.MMVM_L2_CNTL3__L2_CACHE_BIGK_FRAGMENT_SIZE__SHIFT, 6);
            log.Write(mm.MMVM_L2_CNTL3, l2c3);
            uint l2c4 = Set(Mmhub301Defaults.MMVM_L2_CNTL4_DEFAULT, MmhubRegisters.MMVM_L2_CNTL4__VMC_TAP_PDE_REQUEST_PHYSICAL_MASK, MmhubRegisters.MMVM_L2_CNTL4__VMC_TAP_PDE_REQUEST_PHYSICAL__SHIFT, 0);
            l2c4 = Set(l2c4, MmhubRegisters.MMVM_L2_CNTL4__VMC_TAP_PTE_REQUEST_PHYSICAL_MASK, MmhubRegisters.MMVM_L2_CNTL4__VMC_TAP_PTE_REQUEST_PHYSICAL__SHIFT, 0);
            log.Write(mm.MMVM_L2_CNTL4, l2c4);
            log.Write(mm.MMVM_L2_CNTL5, Set(Mmhub301Defaults.MMVM_L2_CNTL5_DEFAULT, MmhubRegisters.MMVM_L2_CNTL5__L2_CACHE_SMALLK_FRAGMENT_SIZE_MASK,
                MmhubRegisters.MMVM_L2_CNTL5__L2_CACHE_SMALLK_FRAGMENT_SIZE__SHIFT, 0));

            log.Line("mmhub: VMID 0 on, flat (mmhub_v3_0_1_enable_system_domain)");
            uint context = log.Read(mm.MMVM_CONTEXT_CNTL(0));
            context = Set(context, MmhubRegisters.MMVM_CONTEXT_CNTL__ENABLE_CONTEXT_MASK, MmhubRegisters.MMVM_CONTEXT_CNTL__ENABLE_CONTEXT__SHIFT, 1);
            context = Set(context, MmhubRegisters.MMVM_CONTEXT_CNTL__PAGE_TABLE_DEPTH_MASK, MmhubRegisters.MMVM_CONTEXT_CNTL__PAGE_TABLE_DEPTH__SHIFT, 0);
            context = Set(context, MmhubRegisters.MMVM_CONTEXT_CNTL__RETRY_PERMISSION_OR_INVALID_PAGE_FAULT_MASK,
                MmhubRegisters.MMVM_CONTEXT_CNTL__RETRY_PERMISSION_OR_INVALID_PAGE_FAULT__SHIFT, 0);
            log.Write(mm.MMVM_CONTEXT_CNTL(0), context);

            log.Line("mmhub: identity aperture off (mmhub_v3_0_1_disable_identity_aperture)");
            log.Write(mm.MMVM_L2_CONTEXT1_IDENTITY_APERTURE_LOW_ADDR_LO32, 0xFFFFFFFF);
            log.Write(mm.MMVM_L2_CONTEXT1_IDENTITY_APERTURE_LOW_ADDR_HI32, 0x0000000F);
            log.Write(mm.MMVM_L2_CONTEXT1_IDENTITY_APERTURE_HIGH_ADDR_LO32, 0);
            log.Write(mm.MMVM_L2_CONTEXT1_IDENTITY_APERTURE_HIGH_ADDR_HI32, 0);
            log.Write(mm.MMVM_L2_CONTEXT_IDENTITY_PHYSICAL_OFFSET_LO32, 0);
            log.Write(mm.MMVM_L2_CONTEXT_IDENTITY_PHYSICAL_OFFSET_HI32, 0);

            log.Line("mmhub: invalidation engines over every address (mmhub_v3_0_1_program_invalidation)");
            for (int engine = 0; engine < InvalidationEngines; engine++)
            {
                log.Write(mm.MMVM_INVALIDATE_ENG_ADDR_RANGE_LO32(engine), 0xFFFFFFFF);
                log.Write(mm.MMVM_INVALIDATE_ENG_ADDR_RANGE_HI32(engine), 0x1F);
            }

            log.Line("mmhub: faults to the default page (mmhub_v3_0_1_set_fault_enable_default), context 0's fault interrupts (amdgpu_gmc_set_vm_fault_masks)");
            const uint defaults = MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__RANGE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__PDE0_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__PDE1_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__PDE2_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__TRANSLATE_FURTHER_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__NACK_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__DUMMY_PAGE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__VALID_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__READ_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__WRITE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK
                | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__EXECUTE_PROTECTION_FAULT_ENABLE_DEFAULT_MASK;
            log.Modify(mm.MMVM_L2_PROTECTION_FAULT_CNTL, defaults, defaults);
            const uint faultInterrupts = MmhubRegisters.MMVM_CONTEXT_CNTL__RANGE_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK
                | MmhubRegisters.MMVM_CONTEXT_CNTL__DUMMY_PAGE_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK
                | MmhubRegisters.MMVM_CONTEXT_CNTL__PDE0_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK
                | MmhubRegisters.MMVM_CONTEXT_CNTL__VALID_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK
                | MmhubRegisters.MMVM_CONTEXT_CNTL__READ_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK
                | MmhubRegisters.MMVM_CONTEXT_CNTL__WRITE_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK
                | MmhubRegisters.MMVM_CONTEXT_CNTL__EXECUTE_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK;
            log.Modify(mm.MMVM_CONTEXT_CNTL(0), faultInterrupts, faultInterrupts);

            FlushTlb(log);
        }

        /// <summary>
        /// <c>gmc_v11_0_flush_gpu_tlb()</c> for VMID 0 on MMHUB, the path before KIQ or MES exist: engine 17's semaphore,
        /// the request (<c>mmhub_v3_0_1_get_invalidate_req()</c>, legacy flush), the acknowledgement, the semaphore given
        /// back. Each exchange is logged when <paramref name="exchanges"/> is given (the bring-up's flush); later flushes,
        /// one per GART change, only count.
        /// </summary>
        public void FlushTlb(RegisterLog exchanges = null)
        {
            const uint request = MmhubRegisters.MMVM_INVALIDATE_ENG_REQ__PER_VMID_INVALIDATE_REQ_MASK & (1u << MmhubRegisters.MMVM_INVALIDATE_ENG_REQ__PER_VMID_INVALIDATE_REQ__SHIFT)
                | MmhubRegisters.MMVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PTES_MASK
                | MmhubRegisters.MMVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PDE0_MASK
                | MmhubRegisters.MMVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PDE1_MASK
                | MmhubRegisters.MMVM_INVALIDATE_ENG_REQ__INVALIDATE_L2_PDE2_MASK
                | MmhubRegisters.MMVM_INVALIDATE_ENG_REQ__INVALIDATE_L1_PTES_MASK;
            Register sem = mm.MMVM_INVALIDATE_ENG_SEM(GartInvalidationEngine);
            Register req = mm.MMVM_INVALIDATE_ENG_REQ(GartInvalidationEngine);
            Register ack = mm.MMVM_INVALIDATE_ENG_ACK(GartInvalidationEngine);
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_flush)
            {
                if (exchanges != null)
                {
                    exchanges.Line("mmhub: VMID 0's TLB flush on engine 17 (gmc_v11_0_flush_gpu_tlb)");
                    exchanges.Await(sem, 1, 1, "MMVM_INVALIDATE_ENG17_SEM");
                    exchanges.Request(req, request, "MMVM_INVALIDATE_ENG17_REQ");
                    exchanges.Await(ack, 1, 1, "MMVM_INVALIDATE_ENG17_ACK");
                    exchanges.Request(sem, 0, "MMVM_INVALIDATE_ENG17_SEM");
                }
                else
                {
                    AmdMmio mmio = log.Mmio;
                    Spin(mmio, sem, "semaphore");
                    mmio.Write(req, request);
                    Spin(mmio, ack, "acknowledgement");
                    mmio.Write(sem, 0);
                }
                Flushes++;
                LastFlushMicroseconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            }
        }

        /// <summary>The protection fault the hub recorded, and clears it for the next (<c>gmc_v11_0_process_interrupt()</c>).</summary>
        public (uint Status, ulong Address) TakeFault()
        {
            AmdMmio mmio = log.Mmio;
            uint status = mmio.Read(mm.MMVM_L2_PROTECTION_FAULT_STATUS);
            ulong address = (ulong)mmio.Read(mm.MMVM_L2_PROTECTION_FAULT_ADDR_LO32) << 12 | (ulong)(mmio.Read(mm.MMVM_L2_PROTECTION_FAULT_ADDR_HI32) & 0xF) << 44;
            Register control = mm.MMVM_L2_PROTECTION_FAULT_CNTL;
            mmio.Write(control, mmio.Read(control) | MmhubRegisters.MMVM_L2_PROTECTION_FAULT_CNTL__CLEAR_PROTECTION_FAULT_STATUS_ADDR_MASK);
            return (status, address);
        }

        private static void Spin(AmdMmio mmio, Register register, string what)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while ((mmio.Read(register) & 1) == 0)
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > RegisterLog.HandshakeTimeout)
                    throw new BringUpStoppedException($"mmhub: the TLB flush's {what} did not come within {RegisterLog.HandshakeTimeout.TotalMilliseconds} ms");
                System.Threading.Thread.SpinWait(20);
            }
        }

        private static uint Set(uint value, uint mask, int shift, uint field) => Field.Set(value, mask, shift, field);
    }
}

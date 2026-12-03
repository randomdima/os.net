using System;
using System.Numerics;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Queues;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>A hardware queue slot: micro engine (1 is MEC 1, amdgpu's <c>mec + 1</c>), pipe, queue.</summary>
    public readonly record struct QueueSlot(int Me, int Pipe, int Queue)
    {
        public override string ToString() => $"{Me}.{Pipe}.{Queue}";
    }

    /// <summary><c>enum hqd_dequeue_request_type</c> (<c>amdgpu_amdkfd_gfx_v11.c</c>; an enum, ported by hand).</summary>
    public static class DequeueType
    {
        public const uint DrainPipe = 1, ResetWaves = 2;
    }

    /// <summary>
    /// A compute queue bound directly to MEC 1, pipe 0, queue 0 (GPU-Device-Plan.md R7, §3.6; Bringup step 39), as amdgpu
    /// binds its KIQ without MES: an MQD built by <c>gfx_v11_0_compute_mqd_init()</c>, written into the slot's HQD
    /// registers (<see cref="GfxV11_0.BindComputeQueue"/>), a 2 KiB end-of-pipe buffer, the doorbell of
    /// <c>AMDGPU_NAVI10_DOORBELL_MEC_RING0</c>. PM4 packets go straight into the ring; each submission ends with a
    /// <c>RELEASE_MEM</c> at end of pipe that writes the queue's fence and raises the pipe's EOP interrupt
    /// (<c>gfx_v11_0_ring_emit_fence()</c>).
    /// </summary>
    public sealed unsafe class ComputeQueue : KernelRing
    {
        public const uint RingBytes = 64 << 10;

        /// <summary><c>GFX11_MEC_HPD_SIZE</c>: the end-of-pipe buffer.</summary>
        public const uint EopBytes = 2048;

        /// <summary><c>gfx_v11_0_ring_funcs_compute.align_mask</c>.</summary>
        private const uint AlignMask = 0xFF;

        /// <summary><c>gfx_v11_0_compute_mqd_init()</c>'s constants: the MQD's header, and <c>compute_misc_reserved</c>.</summary>
        private const uint MqdHeader = 0xC0310800, MiscReserved = 0x7;

        /// <summary><c>CACHE_FLUSH_AND_INV_TS_EVENT</c> (<c>soc21_enum.h</c> <c>VGT_EVENT_TYPE</c>, an enum): <c>RELEASE_MEM</c>'s event.</summary>
        public const uint CacheFlushAndInvTsEvent = 0x14;

        /// <summary><c>gfx_v11_0_set_mec_queue_count</c>'s 4 queues per pipe (<c>gfx_v11_0_sw_init()</c>).</summary>
        public const int QueuesPerPipe = 4;

        public static readonly QueueSlot DefaultSlot = new(1, 0, 0);

        private readonly GfxV11_0 _gfx;
        private readonly IDoorbells _doorbells;
        private readonly RegisterLog _log;
        private readonly GpuMemory _mqd, _eop;

        private ComputeQueue(GfxV11_0 gfx, QueueSlot slot, IDoorbells doorbells, RegisterLog log, GpuMemory ring, GpuMemory pointers, GpuMemory mqd, GpuMemory eop)
            : base(ring, pointers, AlignMask)
        {
            _gfx = gfx;
            Slot = slot;
            _doorbells = doorbells;
            _log = log;
            _mqd = mqd;
            _eop = eop;
            DoorbellDword = DoorbellIndex.Dword(DoorbellIndex.MecRing0);
        }

        public QueueSlot Slot { get; }

        /// <summary><c>(mec_ring0 + 0) &lt;&lt; 1</c>: the ring's doorbell in dwords.</summary>
        public uint DoorbellDword { get; }

        public ulong MqdGpu => _mqd.GpuAddress;
        public ulong EopGpu => _eop.GpuAddress;

        /// <summary>The MQD as the CP reads it.</summary>
        internal V11ComputeMqd* Mqd => (V11ComputeMqd*)_mqd.At(0, (ulong)sizeof(V11ComputeMqd));

        /// <summary>Resets that brought the queue back, and pipe resets among them.</summary>
        public int Resets { get; private set; }

        public int PipeResets { get; private set; }

        internal static ComputeQueue Create(SystemMemoryHeap heap, GfxV11_0 gfx, QueueSlot slot, IDoorbells doorbells, RegisterLog log)
        {
            GpuMemory ring = null, pointers = null, mqd = null, eop = null;
            try
            {
                ring = heap.Allocate(RingBytes, $"compute queue {slot}'s ring");
                pointers = heap.Allocate(PageTableEntry.PageSize, $"compute queue {slot}'s pointers and fence");
                mqd = heap.Allocate(PageTableEntry.PageSize, $"compute queue {slot}'s MQD");
                eop = heap.Allocate(PageTableEntry.PageSize, $"compute queue {slot}'s end-of-pipe buffer");
                return new ComputeQueue(gfx, slot, doorbells, log, ring, pointers, mqd, eop);
            }
            catch
            {
                ring?.Dispose();
                pointers?.Dispose();
                mqd?.Dispose();
                eop?.Dispose();
                throw;
            }
        }

        /// <summary>The MQD built, the queue bound to its slot, the pipe's EOP interrupt on, and the ring test passed.</summary>
        internal void Start()
        {
            ref V11ComputeMqd mqd = ref InitMqd();
            _gfx.BindComputeQueue(Slot, mqd);
            _gfx.EnableComputeEopInterrupt(Slot.Pipe);
            Test();
        }

        /// <summary>
        /// <c>gfx_v11_0_compute_mqd_init()</c> for a kernel queue of normal priority with a doorbell, active as amdgpu's
        /// directly bound KIQ is (<c>amdgpu_ring_to_mqd_prop()</c>: <c>hqd_active</c> for the KIQ).
        /// </summary>
        public ref V11ComputeMqd InitMqd()
        {
            _mqd.Span(0, (int)_mqd.Length).Clear();
            ref V11ComputeMqd m = ref *(V11ComputeMqd*)_mqd.At(0, (ulong)sizeof(V11ComputeMqd));
            m.header = MqdHeader;
            m.compute_pipelinestat_enable = 1;
            m.compute_static_thread_mgmt_se0 = m.compute_static_thread_mgmt_se1 = 0xFFFFFFFF;
            m.compute_static_thread_mgmt_se2 = m.compute_static_thread_mgmt_se3 = 0xFFFFFFFF;
            m.compute_misc_reserved = MiscReserved;

            ulong eop = _eop.GpuAddress >> 8;
            m.cp_hqd_eop_base_addr_lo = (uint)eop;
            m.cp_hqd_eop_base_addr_hi = (uint)(eop >> 32);
            m.cp_hqd_eop_control = Field.Set(Gc1100Defaults.CP_HQD_EOP_CONTROL_DEFAULT, GcRegisters.CP_HQD_EOP_CONTROL__EOP_SIZE_MASK,
                GcRegisters.CP_HQD_EOP_CONTROL__EOP_SIZE__SHIFT, Order(EopBytes / 4) - 1);

            uint doorbell = Field.Set(Gc1100Defaults.CP_HQD_PQ_DOORBELL_CONTROL_DEFAULT, GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_OFFSET_MASK,
                GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_OFFSET__SHIFT, DoorbellDword);
            doorbell = (doorbell | GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_EN_MASK)
                       & ~(GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_SOURCE_MASK | GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_HIT_MASK);
            m.cp_hqd_pq_doorbell_control = doorbell;

            m.cp_hqd_dequeue_request = 0;
            m.cp_hqd_pq_rptr = 0;
            m.cp_hqd_pq_wptr_lo = 0;
            m.cp_hqd_pq_wptr_hi = 0;
            m.cp_mqd_base_addr_lo = (uint)_mqd.GpuAddress & 0xFFFFFFFC;
            m.cp_mqd_base_addr_hi = (uint)(_mqd.GpuAddress >> 32);
            m.cp_mqd_control = Gc1100Defaults.CP_MQD_CONTROL_DEFAULT & ~GcRegisters.CP_MQD_CONTROL__VMID_MASK;

            ulong hqd = Ring.GpuAddress >> 8;
            m.cp_hqd_pq_base_lo = (uint)hqd;
            m.cp_hqd_pq_base_hi = (uint)(hqd >> 32);
            uint control = Field.Set(Gc1100Defaults.CP_HQD_PQ_CONTROL_DEFAULT, GcRegisters.CP_HQD_PQ_CONTROL__QUEUE_SIZE_MASK,
                GcRegisters.CP_HQD_PQ_CONTROL__QUEUE_SIZE__SHIFT, Order(RingBytes / 4) - 1);
            control = Field.Set(control, GcRegisters.CP_HQD_PQ_CONTROL__RPTR_BLOCK_SIZE_MASK, GcRegisters.CP_HQD_PQ_CONTROL__RPTR_BLOCK_SIZE__SHIFT,
                Order((uint)PageTableEntry.PageSize / 4) - 1);
            control |= GcRegisters.CP_HQD_PQ_CONTROL__UNORD_DISPATCH_MASK | GcRegisters.CP_HQD_PQ_CONTROL__PRIV_STATE_MASK | GcRegisters.CP_HQD_PQ_CONTROL__KMD_QUEUE_MASK;
            control &= ~GcRegisters.CP_HQD_PQ_CONTROL__TUNNEL_DISPATCH_MASK;
            m.cp_hqd_pq_control = control;

            m.cp_hqd_pq_rptr_report_addr_lo = (uint)ReadPointerGpu & 0xFFFFFFFC;
            m.cp_hqd_pq_rptr_report_addr_hi = (uint)(ReadPointerGpu >> 32) & 0xFFFF;
            m.cp_hqd_pq_wptr_poll_addr_lo = (uint)WritePointerGpu & 0xFFFFFFFC;
            m.cp_hqd_pq_wptr_poll_addr_hi = (uint)(WritePointerGpu >> 32) & 0xFFFF;
            m.cp_hqd_pq_rptr = Gc1100Defaults.CP_HQD_PQ_RPTR_DEFAULT;
            m.cp_hqd_vmid = 0;
            m.cp_hqd_persistent_state = Field.Set(Gc1100Defaults.CP_HQD_PERSISTENT_STATE_DEFAULT, GcRegisters.CP_HQD_PERSISTENT_STATE__PRELOAD_SIZE_MASK,
                GcRegisters.CP_HQD_PERSISTENT_STATE__PRELOAD_SIZE__SHIFT, 0x55);
            m.cp_hqd_ib_control = Field.Set(Gc1100Defaults.CP_HQD_IB_CONTROL_DEFAULT, GcRegisters.CP_HQD_IB_CONTROL__MIN_IB_AVAIL_SIZE_MASK,
                GcRegisters.CP_HQD_IB_CONTROL__MIN_IB_AVAIL_SIZE__SHIFT, 3);
            m.cp_hqd_pipe_priority = 0;
            m.cp_hqd_queue_priority = 0;
            m.cp_hqd_quantum = GcRegisters.CP_HQD_QUANTUM__QUANTUM_EN_MASK | GcRegisters.CP_HQD_QUANTUM__QUANTUM_SCALE_MASK
                               | Field.Set(0, GcRegisters.CP_HQD_QUANTUM__QUANTUM_DURATION_MASK, GcRegisters.CP_HQD_QUANTUM__QUANTUM_DURATION__SHIFT, 1);
            m.cp_hqd_active = 1;
            return ref m;
        }

        /// <summary>
        /// A ring test as <c>gfx_v11_0_ring_test_ring()</c> makes one, but to memory (<c>WRITE_DATA</c> to a scratch dword,
        /// write confirmed) rather than to <c>SCRATCH_REG0</c>: memory needs no register access while the queue runs.
        /// </summary>
        internal override void Test()
        {
            Volatile.Write(ref Scratch, 0xCAFEDEAD);
            using (ComputeSubmission s = Begin())
            {
                s.WriteData(ScratchGpu, 0xDEADBEEF);
                s.CommitWithoutFence();
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (Volatile.Read(ref Scratch) != 0xDEADBEEF)
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > RegisterLog.HandshakeTimeout)
                    throw new BringUpStoppedException($"gfx: compute queue {Slot}'s ring test: the scratch dword reads 0x{Volatile.Read(ref Scratch):x8}, not 0xdeadbeef; " +
                                                      $"read pointer {ReadPointerDwords()} of {WritePointer}");
                Thread.SpinWait(20);
            }
            _log.Line($"gfx: compute queue {Slot}'s ring test passed (0xdeadbeef written through the ring)");
        }

        public override string Name => "compute";

        /// <summary>Takes the queue for one submission by <paramref name="owner"/> (null: the driver's own work).</summary>
        public ComputeSubmission Begin(object owner = null)
        {
            Open(owner);
            return new ComputeSubmission(this);
        }

        /// <summary>
        /// Without MES (amdgpu's <c>use_mmio</c> path, <c>mes_v11_0_reset_hw_queue()</c>): the queue reset
        /// (<see cref="GfxV11_0.ResetComputeQueue"/>), else its pipe's (<see cref="GfxV11_0.ResetComputePipe"/>).
        /// </summary>
        protected override string ResetEngine(TimeSpan timeout, RecoveryStep from)
        {
            if (from == RecoveryStep.Queue && _gfx.ResetComputeQueue(Slot, timeout))
            {
                Resets++;
                return "queue reset";
            }
            _log.Line(from == RecoveryStep.Queue ? $"gfx: compute queue {Slot} did not go inactive: its pipe is reset" : $"gfx: compute queue {Slot}: the pipe reset, as asked");
            _gfx.ResetComputePipe(Slot, QueuesPerPipe);
            PipeResets++;
            Resets++;
            return "pipe reset";
        }

        /// <summary>The queue bound again from a clean MQD, as amdgpu restores its KIQ after a reset (<c>gfx_v11_0_kiq_init_queue()</c>).</summary>
        protected override void Restart() => _gfx.BindComputeQueue(Slot, InitMqd());

        protected override void EmitFence(uint sequence) => EmitFence(sequence, interrupt: true);

        /// <summary>
        /// <c>gfx_v11_0_ring_emit_fence()</c> with 32-bit data: at end of pipe, the caches written back, the sequence number
        /// to the queue's fence, and with <paramref name="interrupt"/> the pipe's EOP interrupt once the write is confirmed
        /// (<c>INT_SEL</c> 2).
        /// </summary>
        internal void EmitFence(uint sequence, bool interrupt)
        {
            ulong fence = Timeline.GpuAddress;
            const uint flush = Pm4Gcr.RELEASE_MEM_GCR_SEQ | Pm4Gcr.RELEASE_MEM_GCR_GL2_WB | Pm4Gcr.RELEASE_MEM_GCR_GLM_INV | Pm4Gcr.RELEASE_MEM_GCR_GLM_WB;
            Reserve(Pm4.Mec.RELEASE_MEM.Dwords);
            EmitRaw(Header(Pm4.Opcode.RELEASE_MEM, Pm4.Mec.RELEASE_MEM.Dwords - 2));
            EmitRaw(flush | (3u << Pm4.Mec.RELEASE_MEM.cache_policy_Shift & Pm4.Mec.RELEASE_MEM.cache_policy_Mask)
                    | (CacheFlushAndInvTsEvent << Pm4.Mec.RELEASE_MEM.event_type_Shift & Pm4.Mec.RELEASE_MEM.event_type_Mask)
                    | (Pm4.Mec.RELEASE_MEM.event_index_Values.end_of_pipe << Pm4.Mec.RELEASE_MEM.event_index_Shift & Pm4.Mec.RELEASE_MEM.event_index_Mask));
            uint intSel = interrupt ? Pm4.Mec.RELEASE_MEM.int_sel_Values.send_interrupt_after_write_confirm : Pm4.Mec.RELEASE_MEM.int_sel_Values.none;
            EmitRaw(Pm4.Mec.RELEASE_MEM.data_sel_Values.send_32_bit_low << Pm4.Mec.RELEASE_MEM.data_sel_Shift | intSel << Pm4.Mec.RELEASE_MEM.int_sel_Shift);
            EmitRaw((uint)fence);
            EmitRaw((uint)(fence >> 32));
            EmitRaw(sequence);
            EmitRaw(0);
            EmitRaw(0);
        }

        /// <summary>Takes the queue off its slot (<c>hqd_destroy_v11()</c>, draining): the stop, before the CP halts.</summary>
        internal bool Unbind(TimeSpan timeout) => _gfx.DequeueComputeQueue(Slot, DequeueType.DrainPipe, timeout);

        /// <summary>"gfx11 hardware is 32bit rptr" (<c>gfx_v11_0_ring_get_rptr_compute()</c>): the ring offset in dwords.</summary>
        protected override ulong ReadPointerDwords() => Volatile.Read(ref *(uint*)Pointers.At(ReadPointerOffset, 4));

        /// <summary><c>gfx_v11_ring_insert_nop()</c>: one NOP packet's header spanning the padding, its body <c>PACKET3(NOP, 0x3FFF)</c> dwords.</summary>
        protected override void Pad(uint count)
        {
            uint nop = Header(Pm4.Opcode.NOP, 0x3FFF);
            if (count == 1)
            {
                EmitRaw(nop);
                return;
            }
            EmitRaw(Header(Pm4.Opcode.NOP, Math.Min(count - 2, 0x3FFE)));
            for (uint i = 1; i < count; i++)
                EmitRaw(nop);
        }

        /// <summary><c>gfx_v11_0_ring_set_wptr_compute()</c>: the dword pointer to its polled copy, then to the doorbell.</summary>
        protected override void Kick()
        {
            Volatile.Write(ref WritePointerShadow, WritePointer);
            _doorbells.Ring64(DoorbellDword, WritePointer);
        }

        /// <summary><c>PACKET3(op, n)</c>: a type-3 header for <paramref name="n"/> + 2 dwords in all.</summary>
        internal static uint Header(uint opcode, uint n)
            => (3u << Pm4.Mec.Header.type_Shift & Pm4.Mec.Header.type_Mask) | (opcode << Pm4.Mec.Header.it_opcode_Shift & Pm4.Mec.Header.it_opcode_Mask)
               | (n << Pm4.Mec.Header.count_Shift & Pm4.Mec.Header.count_Mask);

        public override void Dispose()
        {
            base.Dispose();
            _mqd.Dispose();
            _eop.Dispose();
        }

        private static uint Order(uint value) => (uint)BitOperations.Log2(BitOperations.RoundUpToPowerOf2(value));
    }

    /// <summary>
    /// One compute submission, written straight into the queue's ring while it holds it. <see cref="Commit"/> ends it
    /// with an end-of-pipe <c>RELEASE_MEM</c> and starts it; dispose lets the ring go.
    /// </summary>
    public ref struct ComputeSubmission
    {
        private readonly ComputeQueue _queue;
        private bool _open;

        internal ComputeSubmission(ComputeQueue queue)
        {
            _queue = queue;
            _open = true;
        }

        /// <summary>
        /// <c>SET_SH_REG</c>: consecutive SH registers from <paramref name="first"/> (a register of the GC's SH window:
        /// COMPUTE_*), as the packet addresses them, from the window's start.
        /// </summary>
        public void SetShRegisters(Register first, scoped ReadOnlySpan<uint> values)
        {
            uint offset = ShOffset(first);
            _queue.Reserve((uint)values.Length + 2);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.SET_SH_REG, (uint)values.Length));
            _queue.EmitRaw(offset & Pm4.Mec.SET_SH_REG.reg_offset_Mask);
            foreach (uint value in values)
                _queue.EmitRaw(value);
        }

        public void SetShRegister(Register register, uint value) => SetShRegisters(register, [value]);

        /// <summary>
        /// <c>gfx_v11_0_emit_mem_sync()</c>: an <c>ACQUIRE_MEM</c> over all memory that writes back and invalidates the GPU's
        /// caches, so what the CPU or another engine wrote is what the next work reads.
        /// </summary>
        public void AcquireMemory()
        {
            const uint gcr = Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_WB | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_INV
                             | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_WB | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL1_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLV_INV
                             | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLK_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLI_INV;
            _queue.Reserve(Pm4.Mec.ACQUIRE_MEM.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.ACQUIRE_MEM, Pm4.Mec.ACQUIRE_MEM.Dwords - 2));
            _queue.EmitRaw(0);
            _queue.EmitRaw(0xFFFFFFFF);
            _queue.EmitRaw(0x00FFFFFF);
            _queue.EmitRaw(0);
            _queue.EmitRaw(0);
            _queue.EmitRaw(0x0000000A);
            _queue.EmitRaw(gcr & Pm4.Mec.ACQUIRE_MEM.gcr_cntl_Mask);
        }

        /// <summary>
        /// <c>gfx_v11_0_ring_emit_ib_compute()</c>: the CP runs <paramref name="dwords"/> of PM4 at <paramref name="address"/>
        /// (dword-aligned, VMID 0), then comes back to the ring (GPU-Device-Plan.md R9's command buffers).
        /// </summary>
        public void IndirectBuffer(ulong address, uint dwords)
        {
            if ((address & 3) != 0 || dwords == 0 || dwords > Pm4.Mec.INDIRECT_BUFFER.ib_size_Mask)
                throw new ArgumentOutOfRangeException(nameof(address), $"an indirect buffer of {dwords} dwords at 0x{address:x}");
            _queue.Reserve(Pm4.Mec.INDIRECT_BUFFER.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.INDIRECT_BUFFER, Pm4.Mec.INDIRECT_BUFFER.Dwords - 2));
            _queue.EmitRaw((uint)address);
            _queue.EmitRaw((uint)(address >> 32) & 0xFFFF);
            _queue.EmitRaw(Pm4.Mec.INDIRECT_BUFFER.valid_Mask | (dwords << Pm4.Mec.INDIRECT_BUFFER.ib_size_Shift & Pm4.Mec.INDIRECT_BUFFER.ib_size_Mask));
        }

        /// <summary><c>DISPATCH_DIRECT</c>: a grid of <paramref name="x"/> × <paramref name="y"/> × <paramref name="z"/> workgroups, with the shader registers set before.</summary>
        public void Dispatch(uint x, uint y, uint z, uint initiator)
        {
            _queue.Reserve(Pm4.Mec.DISPATCH_DIRECT.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.DISPATCH_DIRECT, Pm4.Mec.DISPATCH_DIRECT.Dwords - 2));
            _queue.EmitRaw(x);
            _queue.EmitRaw(y);
            _queue.EmitRaw(z);
            _queue.EmitRaw(initiator);
        }

        /// <summary>
        /// <c>gfx_v11_0_wait_reg_mem()</c> on memory: the CP's micro engine waits until the dword at <paramref name="address"/>,
        /// masked, equals <paramref name="reference"/>, with no time limit, which is how R7's hang test hangs the queue.
        /// </summary>
        public void WaitMemory(ulong address, uint reference, uint mask, uint pollInterval = 4)
        {
            const uint equal = 3, memory = 1, wait = 0;
            _queue.Reserve(Pm4.Mec.WAIT_REG_MEM.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.WAIT_REG_MEM, Pm4.Mec.WAIT_REG_MEM.Dwords - 2));
            _queue.EmitRaw(equal << Pm4.Mec.WAIT_REG_MEM.function_Shift | memory << Pm4.Mec.WAIT_REG_MEM.mem_space_Shift | wait << Pm4.Mec.WAIT_REG_MEM.operation_Shift);
            _queue.EmitRaw((uint)address & 0xFFFFFFFC);
            _queue.EmitRaw((uint)(address >> 32));
            _queue.EmitRaw(reference);
            _queue.EmitRaw(mask);
            _queue.EmitRaw(pollInterval);
        }

        /// <summary><c>WRITE_DATA</c> of one dword to memory, the write confirmed before the CP goes on.</summary>
        public void WriteData(ulong address, uint value)
        {
            _queue.Reserve(Pm4.Mec.WRITE_DATA.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.WRITE_DATA, Pm4.Mec.WRITE_DATA.Dwords - 2));
            _queue.EmitRaw(Pm4.Mec.WRITE_DATA.dst_sel_Values.memory << Pm4.Mec.WRITE_DATA.dst_sel_Shift | Pm4.Mec.WRITE_DATA.wr_confirm_Mask);
            _queue.EmitRaw((uint)address & 0xFFFFFFFC);
            _queue.EmitRaw((uint)(address >> 32));
            _queue.EmitRaw(value);
        }

        /// <summary>
        /// Ends the submission with its fence (<see cref="ComputeQueue.EmitFence(uint, bool)"/>), with the interrupt unless
        /// <paramref name="interrupt"/> is false; then padding and the doorbell.
        /// </summary>
        /// <returns>The sequence number to wait for.</returns>
        public uint Commit(bool interrupt = true)
        {
            Ensure();
            uint sequence = _queue.Timeline.Next();
            _queue.EmitFence(sequence, interrupt);
            _queue.CommitRaw();
            _queue.Record(sequence);
            return sequence;
        }

        /// <summary>The ring test's commit: padding and the doorbell, no fence.</summary>
        internal void CommitWithoutFence()
        {
            Ensure();
            _queue.CommitRaw();
        }

        public void Dispose()
        {
            if (_open)
            {
                _open = false;
                _queue.Release();
            }
        }

        /// <summary>A register's offset in the SET_SH_REG window, which the packet takes; the register must lie in it.</summary>
        public static uint ShOffset(Register register)
        {
            if (!register.IsPresent || register.Address < Pm4.RegisterWindow.SET_SH_REG_START || register.Address >= Pm4.RegisterWindow.SET_SH_REG_END)
                throw new ArgumentOutOfRangeException(nameof(register), $"{register} is not in the SH register window");
            return register.Address - Pm4.RegisterWindow.SET_SH_REG_START;
        }

        private readonly void Ensure()
        {
            if (!_open)
                throw new InvalidOperationException("the submission is closed");
        }
    }
}

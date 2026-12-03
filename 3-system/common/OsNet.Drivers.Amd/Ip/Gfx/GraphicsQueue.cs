using System;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// GC 11's clear state as packets: <c>gfx_v11_0_get_csb_buffer()</c>'s, which is also what <c>gfx_v11_0_cp_gfx_start()</c>
    /// writes into the graphics ring (<c>PREAMBLE_CNTL</c> begin, <c>CONTEXT_CONTROL</c>, every <see cref="GcClearState"/>
    /// extent as <c>SET_CONTEXT_REG</c>, <c>PA_SC_TILE_STEERING_OVERRIDE</c>, <c>PREAMBLE_CNTL</c> end, <c>CLEAR_STATE</c>).
    /// </summary>
    public static class ClearStateBuffer
    {
        /// <summary><c>gfx_v11_0_get_csb_size()</c>, in dwords.</summary>
        public static int Dwords
        {
            get
            {
                int count = 2 + 3;
                foreach (ClearStateExtent extent in GcClearState.Context)
                    count += 2 + extent.Values.Length;
                return count + 3 + 2 + 2;
            }
        }

        /// <summary>The packets into <paramref name="dwords"/> (at least <see cref="Dwords"/> long); returns the count written.</summary>
        public static int Write(Span<uint> dwords, Register tileSteeringOverride)
        {
            int n = 0;
            // amdgpu_gfx_csb_preamble_start()
            dwords[n++] = ComputeQueue.Header(Pm4.Opcode.PREAMBLE_CNTL, 0);
            dwords[n++] = Pm4.Pfp.PREAMBLE_CNTL.command_Values.begin_of_clear_state_initialization << Pm4.Pfp.PREAMBLE_CNTL.command_Shift;
            dwords[n++] = ComputeQueue.Header(Pm4.Opcode.CONTEXT_CONTROL, 1);
            dwords[n++] = Pm4.Pfp.CONTEXT_CONTROL.update_load_enables_Mask;
            dwords[n++] = Pm4.Pfp.CONTEXT_CONTROL.update_shadow_enables_Mask;
            // amdgpu_gfx_csb_data_parser()
            foreach (ClearStateExtent extent in GcClearState.Context)
            {
                dwords[n++] = ComputeQueue.Header(Pm4.Opcode.SET_CONTEXT_REG, (uint)extent.Values.Length);
                dwords[n++] = extent.Register - Pm4.RegisterWindow.SET_CONTEXT_REG_START;
                extent.Values.CopyTo(dwords[n..]);
                n += extent.Values.Length;
            }
            // adev->gfx.config.pa_sc_tile_steering_override is 0 on GC 11 (gfx_v11_0_gpu_early_init()).
            dwords[n++] = ComputeQueue.Header(Pm4.Opcode.SET_CONTEXT_REG, 1);
            dwords[n++] = tileSteeringOverride.Address - Pm4.RegisterWindow.SET_CONTEXT_REG_START;
            dwords[n++] = 0;
            // amdgpu_gfx_csb_preamble_end()
            dwords[n++] = ComputeQueue.Header(Pm4.Opcode.PREAMBLE_CNTL, 0);
            dwords[n++] = Pm4.Pfp.PREAMBLE_CNTL.command_Values.end_of_clear_state_initialization << Pm4.Pfp.PREAMBLE_CNTL.command_Shift;
            dwords[n++] = ComputeQueue.Header(Pm4.Opcode.CLEAR_STATE, 0);
            dwords[n++] = Pm4.Pfp.CLEAR_STATE.cmd_Values.clear_state;
            return n;
        }
    }

    /// <summary>
    /// The graphics queue (GPU-Device-Plan.md R10, §3.6): ring 0 of the ME's pipe 0, bound by registers as amdgpu binds
    /// it without KIQ or MES (<c>amdgpu_async_gfx_ring=0</c>: <c>gfx_v11_0_cp_gfx_resume()</c>,
    /// <c>gfx_v11_0_cp_gfx_start()</c>), with the doorbell of <c>AMDGPU_NAVI10_DOORBELL_GFX_RING0</c>. A submission is a
    /// job as <c>amdgpu_ib_schedule()</c> writes one on the graphics ring; its fence is the end-of-pipe <c>RELEASE_MEM</c>
    /// of <c>gfx_v11_0_ring_emit_fence()</c>, its interrupt <c>CP_EOP_INTERRUPT</c> with ring id 0 (ME 0, pipe 0, queue 0).
    /// </summary>
    /// <remarks>
    /// <para>R6 runs the ME and PFP from the start, as amdgpu's asynchronous-ring path does; the legacy ring is bound
    /// with them halted (amdgpu's legacy path never unhalts them before <c>gfx_v11_0_cp_gfx_start()</c>), so the start
    /// halts them first and runs them again where <c>gfx_v11_0_cp_gfx_start()</c> does.</para>
    /// <para>A hung graphics ring has no queue reset of its own: amdgpu resets a graphics queue through MES or its HQD
    /// (<c>gfx_v11_0_reset_kgq()</c>, <c>mes_v11_0_reset_queue_mmio()</c>'s <c>CP_VMID_RESET</c> on a mapped queue), and the
    /// legacy ring is neither, so its recovery is the graphics core's (<see cref="AmdGpu.ResetEngines"/>).</para>
    /// </remarks>
    public sealed unsafe class GraphicsQueue : KernelRing
    {
        public const uint RingBytes = 64 << 10;

        /// <summary><c>gfx_v11_0_ring_funcs_gfx.align_mask</c>.</summary>
        private const uint AlignMask = 0xFF;

        private readonly GfxV11_0 _gfx;
        private readonly IDoorbells _doorbells;
        private readonly RegisterLog _log;
        private readonly Register _tileSteeringOverride;

        private GraphicsQueue(GfxV11_0 gfx, IDoorbells doorbells, RegisterLog log, Register tileSteeringOverride, GpuMemory ring, GpuMemory pointers)
            : base(ring, pointers, AlignMask)
        {
            _gfx = gfx;
            _doorbells = doorbells;
            _log = log;
            _tileSteeringOverride = tileSteeringOverride;
            DoorbellDword = DoorbellIndex.Dword(DoorbellIndex.GfxRing0);
        }

        /// <summary><c>adev->doorbell_index.gfx_ring0 &lt;&lt; 1</c> (<c>gfx_v11_0_gfx_ring_init()</c>).</summary>
        public uint DoorbellDword { get; }

        /// <summary>The ring's slot as the EOP interrupt names it: ME 0, pipe 0, queue 0.</summary>
        public static readonly QueueSlot Slot = new(0, 0, 0);

        /// <summary>The core's state with this ring hung (<see cref="GfxV11_0.DescribeHang"/>).</summary>
        internal string DescribeHang() => _gfx.DescribeHang();

        internal static GraphicsQueue Create(SystemMemoryHeap heap, GfxV11_0 gfx, IDoorbells doorbells, RegisterLog log, Register tileSteeringOverride)
        {
            GpuMemory ring = null, pointers = null;
            try
            {
                ring = heap.Allocate(RingBytes, "graphics ring 0");
                pointers = heap.Allocate(PageTableEntry.PageSize, "graphics ring 0's pointers and fence");
                return new GraphicsQueue(gfx, doorbells, log, tileSteeringOverride, ring, pointers);
            }
            catch
            {
                ring?.Dispose();
                pointers?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// <c>gfx_v11_0_cp_gfx_resume()</c> and <c>gfx_v11_0_cp_gfx_start()</c>: the ring bound with the ME halted, the clear
        /// state written through it, its EOP interrupt on, and the ring test.
        /// </summary>
        internal void Start()
        {
            _gfx.EnableGraphicsMicroEngines(false);
            _gfx.BindGraphicsRing(Ring.GpuAddress, RingBytes, ReadPointerGpu, WritePointerGpu, DoorbellDword);
            _gfx.InitGraphicsContexts();
            _gfx.EnableGraphicsMicroEngines(true);
            Take();
            try
            {
                int dwords = ClearStateBuffer.Dwords;
                Reserve((uint)dwords);
                Span<uint> packets = stackalloc uint[dwords];
                ClearStateBuffer.Write(packets, _tileSteeringOverride);
                foreach (uint dword in packets)
                    EmitRaw(dword);
                CommitRaw();
            }
            finally
            {
                Release();
            }
            _gfx.EnableGraphicsEopInterrupt();
            Test();
        }

        /// <summary>The ring test, to memory as the compute queue's (<see cref="ComputeQueue"/>): no register read while the ring runs.</summary>
        internal override void Test()
        {
            Volatile.Write(ref Scratch, 0xCAFEDEAD);
            using (GraphicsSubmission s = Begin())
            {
                s.WriteData(ScratchGpu, 0xDEADBEEF);
                s.CommitWithoutFence();
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (Volatile.Read(ref Scratch) != 0xDEADBEEF)
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > RegisterLog.HandshakeTimeout)
                    throw new BringUpStoppedException($"gfx: graphics ring 0's ring test: the scratch dword reads 0x{Volatile.Read(ref Scratch):x8}, not 0xdeadbeef; " +
                                                      $"read pointer {ReadPointerDwords()} of {WritePointer}");
                Thread.SpinWait(20);
            }
            _log.Line("gfx: graphics ring 0's ring test passed (0xdeadbeef written through the ring)");
        }

        public override string Name => "graphics";

        /// <summary>Takes the ring for one job by <paramref name="owner"/> (null: the driver's own work).</summary>
        public GraphicsSubmission Begin(object owner = null)
        {
            Open(owner);
            return new GraphicsSubmission(this);
        }

        /// <summary>
        /// None: the legacy ring is not an HQD, and amdgpu resets graphics queues through MES, which os.net does not load
        /// (Tech-Debt S124), so a hung graphics ring is the graphics core's reset. The core's state is logged for the record.
        /// </summary>
        protected override string ResetEngine(TimeSpan timeout, RecoveryStep from)
        {
            _log.Line($"gfx: graphics ring 0 hung: no reset of its own (the legacy ring); {DescribeHang()}");
            return null;
        }

        protected override void Restart() => throw new InvalidOperationException("the graphics ring has no reset of its own");

        /// <summary><c>gfx_v11_0_ring_emit_fence()</c> with 32-bit data and the interrupt.</summary>
        protected override void EmitFence(uint sequence)
        {
            ulong fence = Timeline.GpuAddress;
            const uint flush = Pm4Gcr.RELEASE_MEM_GCR_SEQ | Pm4Gcr.RELEASE_MEM_GCR_GL2_WB | Pm4Gcr.RELEASE_MEM_GCR_GLM_INV | Pm4Gcr.RELEASE_MEM_GCR_GLM_WB;
            Reserve(Pm4.Me.RELEASE_MEM.Dwords);
            EmitRaw(ComputeQueue.Header(Pm4.Opcode.RELEASE_MEM, Pm4.Me.RELEASE_MEM.Dwords - 2));
            EmitRaw(flush | (3u << Pm4.Me.RELEASE_MEM.cache_policy_Shift & Pm4.Me.RELEASE_MEM.cache_policy_Mask)
                    | (ComputeQueue.CacheFlushAndInvTsEvent << Pm4.Me.RELEASE_MEM.event_type_Shift & Pm4.Me.RELEASE_MEM.event_type_Mask)
                    | (Pm4.Me.RELEASE_MEM.event_index_Values.end_of_pipe << Pm4.Me.RELEASE_MEM.event_index_Shift & Pm4.Me.RELEASE_MEM.event_index_Mask));
            EmitRaw(Pm4.Me.RELEASE_MEM.data_sel_Values.send_32_bit_low << Pm4.Me.RELEASE_MEM.data_sel_Shift
                    | Pm4.Me.RELEASE_MEM.int_sel_Values.send_interrupt_after_write_confirm << Pm4.Me.RELEASE_MEM.int_sel_Shift);
            EmitRaw((uint)fence);
            EmitRaw((uint)(fence >> 32));
            EmitRaw(sequence);
            EmitRaw(0);
            EmitRaw(0);
        }

        internal void EmitFenceForCommit(uint sequence) => EmitFence(sequence);

        /// <summary>"gfx11 is 32bit rptr" (<c>gfx_v11_0_ring_get_rptr_gfx()</c>).</summary>
        protected override ulong ReadPointerDwords() => Volatile.Read(ref *(uint*)Pointers.At(ReadPointerOffset, 4));

        /// <summary><c>gfx_v11_ring_insert_nop()</c>, as the compute queue pads.</summary>
        protected override void Pad(uint count)
        {
            uint nop = ComputeQueue.Header(Pm4.Opcode.NOP, 0x3FFF);
            if (count == 1)
            {
                EmitRaw(nop);
                return;
            }
            EmitRaw(ComputeQueue.Header(Pm4.Opcode.NOP, Math.Min(count - 2, 0x3FFE)));
            for (uint i = 1; i < count; i++)
                EmitRaw(nop);
        }

        /// <summary><c>gfx_v11_0_ring_set_wptr_gfx()</c> with a doorbell: the dword pointer to its polled copy, then to the doorbell.</summary>
        protected override void Kick()
        {
            Volatile.Write(ref WritePointerShadow, WritePointer);
            _doorbells.Ring64(DoorbellDword, WritePointer);
        }
    }

    /// <summary>
    /// One graphics-ring job, written straight into the ring while it holds it, in <c>amdgpu_ib_schedule()</c>'s order:
    /// the cache sync, <c>CONTEXT_CONTROL</c>, a frame's start, the indirect buffers, its end, the fence.
    /// </summary>
    public ref struct GraphicsSubmission
    {
        private readonly GraphicsQueue _queue;
        private bool _open;

        internal GraphicsSubmission(GraphicsQueue queue)
        {
            _queue = queue;
            _open = true;
        }

        /// <summary><c>gfx_v11_0_emit_mem_sync()</c>: every GPU cache written back and invalidated over all memory.</summary>
        public void AcquireMemory()
        {
            const uint gcr = Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_WB | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_INV
                             | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_WB | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL1_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLV_INV
                             | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLK_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLI_INV;
            _queue.Reserve(Pm4.Pfp.ACQUIRE_MEM.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.ACQUIRE_MEM, Pm4.Pfp.ACQUIRE_MEM.Dwords - 2));
            _queue.EmitRaw(0);
            _queue.EmitRaw(0xFFFFFFFF);
            _queue.EmitRaw(0x00FFFFFF);
            _queue.EmitRaw(0);
            _queue.EmitRaw(0);
            _queue.EmitRaw(0x0000000A);
            _queue.EmitRaw(gcr & Pm4.Pfp.ACQUIRE_MEM.gcr_cntl_Mask);
        }

        /// <summary>
        /// <c>gfx_v11_0_ring_emit_cntxcntl()</c>: load enables updated; with <paramref name="contextSwitch"/>
        /// (<c>AMDGPU_HAVE_CTX_SWITCH</c>: the job is another context's than the ring's last) the global config and uconfig,
        /// per-context state, graphics and compute SH registers loaded.
        /// </summary>
        public void ContextControl(bool contextSwitch)
        {
            uint load = Pm4.Pfp.CONTEXT_CONTROL.update_load_enables_Mask;
            if (contextSwitch)
                load |= Pm4.Pfp.CONTEXT_CONTROL.load_global_config_Mask | Pm4.Pfp.CONTEXT_CONTROL.load_global_uconfig_Mask
                        | Pm4.Pfp.CONTEXT_CONTROL.load_cs_sh_regs_Mask | Pm4.Pfp.CONTEXT_CONTROL.load_per_context_state_Mask
                        | Pm4.Pfp.CONTEXT_CONTROL.load_gfx_sh_regs_Mask;
            _queue.Reserve(Pm4.Pfp.CONTEXT_CONTROL.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.CONTEXT_CONTROL, 1));
            _queue.EmitRaw(load);
            _queue.EmitRaw(0);
        }

        /// <summary><c>gfx_v11_0_ring_emit_frame_cntl()</c>, not secure: a frame's start or end around a job's indirect buffers.</summary>
        public void FrameControl(bool start)
        {
            _queue.Reserve(2);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.FRAME_CONTROL, 0));
            _queue.EmitRaw(start ? 0 : Pm4Frame.FRAME_CMD);
        }

        /// <summary><c>gfx_v11_0_ring_emit_ib_gfx()</c> in VMID 0: the length and VMID, no valid bit on the graphics ring.</summary>
        public void IndirectBuffer(ulong address, uint dwords)
        {
            if ((address & 3) != 0 || dwords == 0 || dwords > Pm4.Pfp.INDIRECT_BUFFER.ib_size_Mask)
                throw new ArgumentOutOfRangeException(nameof(address), $"an indirect buffer of {dwords} dwords at 0x{address:x}");
            _queue.Reserve(Pm4.Pfp.INDIRECT_BUFFER.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.INDIRECT_BUFFER, Pm4.Pfp.INDIRECT_BUFFER.Dwords - 2));
            _queue.EmitRaw((uint)address);
            _queue.EmitRaw((uint)(address >> 32));
            _queue.EmitRaw(dwords << Pm4.Pfp.INDIRECT_BUFFER.ib_size_Shift & Pm4.Pfp.INDIRECT_BUFFER.ib_size_Mask);
        }

        /// <summary><c>WRITE_DATA</c> of one dword to memory by the ME, the write confirmed.</summary>
        public void WriteData(ulong address, uint value)
        {
            _queue.Reserve(Pm4.Me.WRITE_DATA.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.WRITE_DATA, Pm4.Me.WRITE_DATA.Dwords - 2));
            _queue.EmitRaw(Pm4.Me.WRITE_DATA.dst_sel_Values.memory << Pm4.Me.WRITE_DATA.dst_sel_Shift | Pm4.Me.WRITE_DATA.wr_confirm_Mask);
            _queue.EmitRaw((uint)address & 0xFFFFFFFC);
            _queue.EmitRaw((uint)(address >> 32));
            _queue.EmitRaw(value);
        }

        /// <summary><c>gfx_v11_0_ring_emit_fence()</c> with 32-bit data and the interrupt; then padding and the doorbell.</summary>
        /// <returns>The sequence number to wait for.</returns>
        public uint Commit()
        {
            Ensure();
            uint sequence = _queue.Timeline.Next();
            _queue.EmitFenceForCommit(sequence);
            _queue.CommitRaw();
            _queue.Record(sequence);
            return sequence;
        }

        /// <summary>
        /// <c>WAIT_REG_MEM</c> on memory by the ME: the ring waits until the dword at <paramref name="address"/>, masked,
        /// equals <paramref name="reference"/>, with no time limit; how R13a's test hangs the graphics ring.
        /// </summary>
        public void WaitMemory(ulong address, uint reference, uint mask, uint pollInterval = 4)
        {
            const uint equal = 3, memory = 1, wait = 0;
            _queue.Reserve(Pm4.Pfp.WAIT_REG_MEM.Dwords);
            _queue.EmitRaw(ComputeQueue.Header(Pm4.Opcode.WAIT_REG_MEM, Pm4.Pfp.WAIT_REG_MEM.Dwords - 2));
            _queue.EmitRaw(equal << Pm4.Pfp.WAIT_REG_MEM.function_Shift | memory << Pm4.Pfp.WAIT_REG_MEM.mem_space_Shift | wait << Pm4.Pfp.WAIT_REG_MEM.operation_Shift);
            _queue.EmitRaw((uint)address & 0xFFFFFFFC);
            _queue.EmitRaw((uint)(address >> 32));
            _queue.EmitRaw(reference);
            _queue.EmitRaw(mask);
            _queue.EmitRaw(pollInterval);
        }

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

        private readonly void Ensure()
        {
            if (!_open)
                throw new InvalidOperationException("the submission is closed");
        }
    }
}

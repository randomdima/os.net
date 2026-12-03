using System;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Nbio;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// SDMA queue 0's ring (GPU-Device-Plan.md R7), as amdgpu runs it on SDMA 6.0 (<c>sdma_v6_0.c</c>): byte pointers,
    /// the read pointer written back, the write pointer polled from memory and announced by the queue's doorbell
    /// (<c>sdma_v6_0_ring_set_wptr()</c>), commits padded to 16 dwords, and each submission ended by a <c>FENCE</c> and a
    /// <c>TRAP</c>, whose interrupt reaches the IH (<c>sdma_v6_0_ring_emit_fence()</c>).
    /// </summary>
    public sealed unsafe class SdmaRing : KernelRing
    {
        public const uint RingBytes = 64 << 10;

        /// <summary><c>sdma_v6_0_ring_funcs.align_mask</c>.</summary>
        private const uint AlignMask = 0xF;

        /// <summary>The FENCE's memory type: <c>SDMA_PKT_FENCE_HEADER_MTYPE(0x3)</c>, "Ucached(UC)".</summary>
        private const uint UncachedMtype = 3;

        /// <summary>POLL_REGMEM's retries: 0xfff polls for ever (<c>sdma_v6_0_ring_emit_pipeline_sync()</c>).</summary>
        public const uint PollForever = 0xFFF;

        /// <summary><c>sdma_v6_0_buffer_funcs</c>' <c>copy_max_bytes</c> and <c>fill_max_bytes</c>: one packet's reach.</summary>
        public const uint MaxPacketBytes = 1u << 30;

        private readonly SdmaV6_0 _engine;
        private readonly IDoorbells _doorbells;
        private readonly RegisterLog _log;

        private SdmaRing(SdmaV6_0 engine, int instance, IDoorbells doorbells, RegisterLog log, GpuMemory ring, GpuMemory pointers)
            : base(ring, pointers, AlignMask)
        {
            _engine = engine;
            Instance = instance;
            _doorbells = doorbells;
            _log = log;
            DoorbellDword = DoorbellIndex.Dword(DoorbellIndex.SdmaEngine0);
        }

        public int Instance { get; }

        /// <summary><c>(sdma_engine[0] &lt;&lt; 1)</c>, the ring's doorbell in dwords.</summary>
        public uint DoorbellDword { get; }

        /// <summary>Resets that brought the ring back, and soft resets among them.</summary>
        public int Resets { get; private set; }

        public int SoftResets { get; private set; }

        public SdmaRingPlace Place => new(Ring.GpuAddress, RingBytes, ReadPointerGpu, WritePointerGpu, DoorbellDword);

        internal static SdmaRing Create(SystemMemoryHeap heap, SdmaV6_0 engine, int instance, IDoorbells doorbells, RegisterLog log)
        {
            GpuMemory ring = heap.Allocate(RingBytes, $"SDMA{instance}'s ring");
            try
            {
                return new SdmaRing(engine, instance, doorbells, log, ring, heap.Allocate(PageTableEntry.PageSize, $"SDMA{instance}'s pointers and fence"));
            }
            catch
            {
                ring.Dispose();
                throw;
            }
        }

        /// <summary>The ring set up empty and enabled, its trap on, and amdgpu's ring test passed.</summary>
        internal void Start(NbioV7_7 nbio)
        {
            _engine.ResumeQueue(Instance, Place, nbio);
            _engine.EnableTrap(Instance);
            Test();
        }

        /// <summary>
        /// <c>sdma_v6_0_ring_test_ring()</c>: one dword written through the ring, polled for amdgpu's <c>usec_timeout</c>.
        /// </summary>
        /// <exception cref="BringUpStoppedException">The engine did not write it.</exception>
        internal void Test()
        {
            Volatile.Write(ref Scratch, 0xCAFEDEAD);
            using (SdmaSubmission s = Begin())
            {
                s.WriteDword(ScratchGpu, 0xDEADBEEF);
                s.CommitWithoutFence();
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (Volatile.Read(ref Scratch) != 0xDEADBEEF)
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > RegisterLog.HandshakeTimeout)
                    throw new BringUpStoppedException($"sdma: SDMA{Instance}'s ring test: the scratch dword reads 0x{Volatile.Read(ref Scratch):x8}, not 0xdeadbeef; " +
                                                      $"read pointer {ReadPointerDwords()} of {WritePointer}");
                Thread.SpinWait(20);
            }
            _log.Line($"sdma: SDMA{Instance}'s ring test passed (0xdeadbeef written through the ring)");
        }

        /// <summary>Takes the ring for one submission; dispose the result to let it go.</summary>
        public SdmaSubmission Begin()
        {
            Take();
            return new SdmaSubmission(this);
        }

        /// <summary>
        /// Brings a hung queue back, as amdgpu does without MES's scheduler: the queue reset
        /// (<see cref="SdmaV6_0.ResetQueue"/>), else the engine's soft reset; then the ring set up again empty, every
        /// submission still pending completed as faulted, and the ring test.
        /// </summary>
        /// <returns>Whether the ring test passed afterwards; if not, only a reset of the graphics core is left.</returns>
        internal bool Recover(TimeSpan timeout, NbioV7_7 nbio)
        {
            Take();
            try
            {
                if (!_engine.ResetQueue(Instance, timeout))
                {
                    _log.Line($"sdma: SDMA{Instance}'s queue did not reset: soft reset");
                    _engine.SoftReset(Instance);
                    SoftResets++;
                }
                Rewind();
                Timeline.ForceCompletion();
                _engine.ResumeQueue(Instance, Place, nbio);
                Resets++;
            }
            finally
            {
                Release();
            }
            try
            {
                Test();
                return true;
            }
            catch (BringUpStoppedException e)
            {
                _log.Line($"sdma: after the reset: {e.Message}");
                return false;
            }
        }

        protected override ulong ReadPointerDwords() => Volatile.Read(ref ReadPointerShadow) >> 2;

        protected override void Pad(uint count)
        {
            for (uint i = 0; i < count; i++)
                EmitRaw(Header(Sdma.Op.NOP, 0));
        }

        /// <summary><c>sdma_v6_0_ring_set_wptr()</c> with a doorbell: the byte pointer to its polled copy, then to the doorbell.</summary>
        protected override void Kick()
        {
            ulong bytes = WritePointer << 2;
            Volatile.Write(ref WritePointerShadow, bytes);
            _doorbells.Ring64(DoorbellDword, bytes);
        }

        /// <summary>
        /// <c>CONSTANT_FILL</c>'s <c>fillsize</c> for whole dwords, as RADV writes it (<c>SDMA_CONSTANT_FILL_EXTRA_SIZE(2)</c>,
        /// Mesa's <c>sid.h</c>). amdgpu leaves it 0, which on the 780M repeats the value's low byte (GPU-Device-Plan.md §10, R7).
        /// </summary>
        internal const uint FillDwords = 2;

        internal static uint Header(uint op, uint subOp)
            => (op << Sdma.NOP.HEADER_op_Shift & Sdma.NOP.HEADER_op_Mask) | (subOp << Sdma.NOP.HEADER_sub_op_Shift & Sdma.NOP.HEADER_sub_op_Mask);

        internal static uint FenceHeader => Header(Sdma.Op.FENCE, 0) | (UncachedMtype << Sdma.FENCE.HEADER_mtype_Shift & Sdma.FENCE.HEADER_mtype_Mask);
    }

    /// <summary>
    /// One SDMA submission, written straight into the ring while it holds it. <see cref="Commit"/> ends it with a fence
    /// (and, by default, a trap) and starts it; dispose lets the ring go.
    /// </summary>
    public ref struct SdmaSubmission
    {
        private readonly SdmaRing _ring;
        private bool _open;

        internal SdmaSubmission(SdmaRing ring)
        {
            _ring = ring;
            _open = true;
        }

        /// <summary><c>sdma_v6_0_emit_fill_buffer()</c>: <paramref name="bytes"/> (whole dwords) at <paramref name="destination"/> filled with <paramref name="value"/>.</summary>
        public void Fill(ulong destination, uint value, ulong bytes)
        {
            Dwords(bytes);
            while (bytes > 0)
            {
                uint chunk = (uint)Math.Min(bytes, SdmaRing.MaxPacketBytes);
                _ring.Reserve(Sdma.CONSTANT_FILL.Dwords);
                _ring.EmitRaw(SdmaRing.Header(Sdma.Op.CONST_FILL, 0) | SdmaRing.FillDwords << Sdma.CONSTANT_FILL.HEADER_fillsize_Shift);
                _ring.EmitRaw((uint)destination);
                _ring.EmitRaw((uint)(destination >> 32));
                _ring.EmitRaw(value);
                _ring.EmitRaw((chunk - 1) & Sdma.CONSTANT_FILL.COUNT_count_Mask);
                destination += chunk;
                bytes -= chunk;
            }
        }

        /// <summary><c>sdma_v6_0_emit_copy_buffer()</c>: <paramref name="bytes"/> from <paramref name="source"/> to <paramref name="destination"/>.</summary>
        public void Copy(ulong source, ulong destination, ulong bytes)
        {
            while (bytes > 0)
            {
                uint chunk = (uint)Math.Min(bytes, SdmaRing.MaxPacketBytes);
                _ring.Reserve(Sdma.COPY_LINEAR.Dwords);
                _ring.EmitRaw(SdmaRing.Header(Sdma.Op.COPY, Sdma.SubOp.COPY_LINEAR));
                _ring.EmitRaw((chunk - 1) & Sdma.COPY_LINEAR.COUNT_count_Mask);
                _ring.EmitRaw(0);
                _ring.EmitRaw((uint)source);
                _ring.EmitRaw((uint)(source >> 32));
                _ring.EmitRaw((uint)destination);
                _ring.EmitRaw((uint)(destination >> 32));
                source += chunk;
                destination += chunk;
                bytes -= chunk;
            }
        }

        /// <summary>One dword written, as <c>sdma_v6_0_ring_test_ring()</c> writes its test value.</summary>
        public void WriteDword(ulong destination, uint value)
        {
            _ring.Reserve(Sdma.WRITE_UNTILED.Dwords);
            _ring.EmitRaw(SdmaRing.Header(Sdma.Op.WRITE, Sdma.SubOp.WRITE_LINEAR));
            _ring.EmitRaw((uint)destination);
            _ring.EmitRaw((uint)(destination >> 32));
            _ring.EmitRaw(0);
            _ring.EmitRaw(value);
        }

        /// <summary>
        /// The engine waits until the dword at <paramref name="address"/>, masked, equals <paramref name="reference"/>
        /// (POLL_REGMEM on memory, function 3, "equal"); with <see cref="SdmaRing.PollForever"/> it never gives up, which is
        /// how R7's hang test hangs the queue.
        /// </summary>
        public void WaitMemory(ulong address, uint reference, uint mask, uint retries = SdmaRing.PollForever, uint interval = 10)
        {
            const uint equal = 3;
            _ring.Reserve(Sdma.POLL_REGMEM.Dwords);
            _ring.EmitRaw(SdmaRing.Header(Sdma.Op.POLL_REGMEM, 0) | (equal << Sdma.POLL_REGMEM.HEADER_func_Shift & Sdma.POLL_REGMEM.HEADER_func_Mask)
                          | Sdma.POLL_REGMEM.HEADER_mem_poll_Mask);
            _ring.EmitRaw((uint)address);
            _ring.EmitRaw((uint)(address >> 32));
            _ring.EmitRaw(reference);
            _ring.EmitRaw(mask);
            _ring.EmitRaw((interval << Sdma.POLL_REGMEM.DW5_interval_Shift & Sdma.POLL_REGMEM.DW5_interval_Mask)
                          | (retries << Sdma.POLL_REGMEM.DW5_retry_count_Shift & Sdma.POLL_REGMEM.DW5_retry_count_Mask));
        }

        /// <summary>
        /// <c>sdma_v6_0_ring_emit_fence()</c> with 32-bit data: the submission's sequence number to the queue's fence, then a
        /// trap (unless <paramref name="interrupt"/> is false), padding, and the doorbell.
        /// </summary>
        /// <returns>The sequence number to wait for.</returns>
        public uint Commit(bool interrupt = true)
        {
            Ensure();
            uint sequence = _ring.Timeline.Next();
            _ring.Reserve(Sdma.FENCE.Dwords + Sdma.TRAP.Dwords);
            _ring.EmitRaw(SdmaRing.FenceHeader);
            ulong fence = _ring.Timeline.GpuAddress;
            _ring.EmitRaw((uint)fence);
            _ring.EmitRaw((uint)(fence >> 32));
            _ring.EmitRaw(sequence);
            if (interrupt)
            {
                _ring.EmitRaw(SdmaRing.Header(Sdma.Op.TRAP, 0));
                _ring.EmitRaw(0);
            }
            _ring.CommitRaw();
            return sequence;
        }

        /// <summary>The ring test's commit: padding and the doorbell, no fence.</summary>
        internal void CommitWithoutFence()
        {
            Ensure();
            _ring.CommitRaw();
        }

        public void Dispose()
        {
            if (_open)
            {
                _open = false;
                _ring.Release();
            }
        }

        private readonly void Ensure()
        {
            if (!_open)
                throw new InvalidOperationException("the submission is closed");
        }

        private static void Dwords(ulong bytes)
        {
            if (bytes % 4 != 0)
                throw new ArgumentException($"{bytes} bytes: SDMA's fills here are whole dwords", nameof(bytes));
        }
    }
}

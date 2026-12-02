using System;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// <c>VGT_EVENT_TYPE</c> values the compute path sends (<c>soc21_enum.h</c>; an enum, ported by hand as R7's
    /// <see cref="ComputeQueue.CacheFlushAndInvTsEvent"/> was).
    /// </summary>
    public static class VgtEvent
    {
        public const uint CsPartialFlush = 0x07;
        public const uint BottomOfPipeTs = 0x28;
    }

    /// <summary>
    /// PM4 packets for the MEC, written into a linear buffer: an indirect buffer a Vulkan command buffer records
    /// (GPU-Device-Plan.md R9), as RADV's command stream writes them for GFX11's compute queue. Each method writes one
    /// packet whole or, when the buffer is too short, nothing and returns false, so the caller moves to a new buffer
    /// and writes it again. Allocates nothing.
    /// </summary>
    /// <remarks>Field places come from the generated tables (<see cref="Pm4.Mec"/>, <see cref="Pm4Gcr"/>); which fields RADV
    /// sets is cited per packet.</remarks>
    public ref struct Pm4Writer
    {
        /// <summary>
        /// GFX11's largest CP DMA in one packet (<c>cp_dma_max_byte_count()</c>: 32767, rounded down to 32 for speed).
        /// </summary>
        public const uint MaxDmaBytes = 32767 & ~31u;

        private readonly Span<uint> _dwords;

        public Pm4Writer(Span<uint> dwords, int position = 0)
        {
            _dwords = dwords;
            Position = position;
        }

        /// <summary>Dwords written from the buffer's start.</summary>
        public int Position { get; private set; }

        public readonly int Room => _dwords.Length - Position;

        /// <summary><c>PACKET3(op, n)</c>: a type-3 header for <paramref name="n"/> + 2 dwords in all.</summary>
        public static uint Header(uint opcode, uint n) => ComputeQueue.Header(opcode, n);

        /// <summary>Packets written before, copied as they are (a pipeline's register writes, made once).</summary>
        public bool Raw(scoped ReadOnlySpan<uint> dwords)
        {
            if (!Fits(dwords.Length))
                return false;
            dwords.CopyTo(_dwords[Position..]);
            Position += dwords.Length;
            return true;
        }

        /// <summary>
        /// Padding to a multiple of <paramref name="multiple"/> dwords (a power of two) with NOPs, as amdgpu pads a ring
        /// (<c>gfx_v11_ring_insert_nop()</c>): one NOP packet spanning the padding, or the one-dword NOP.
        /// </summary>
        public bool PadTo(int multiple)
        {
            int count = (multiple - (Position & (multiple - 1))) & (multiple - 1);
            if (count == 0)
                return true;
            if (!Fits(count))
                return false;
            uint nop = Header(Pm4.Opcode.NOP, 0x3FFF);
            if (count == 1)
            {
                Emit(nop);
                return true;
            }
            Emit(Header(Pm4.Opcode.NOP, (uint)count - 2));
            for (int i = 1; i < count; i++)
                Emit(nop);
            return true;
        }

        /// <summary><c>SET_SH_REG</c> of consecutive registers from <paramref name="offset"/> in the SH window (the bundle's offsets).</summary>
        public bool SetShRegisters(uint offset, scoped ReadOnlySpan<uint> values)
        {
            if (!Fits(values.Length + 2))
                return false;
            Emit(Header(Pm4.Opcode.SET_SH_REG, (uint)values.Length));
            Emit(offset & Pm4.Mec.SET_SH_REG.reg_offset_Mask);
            foreach (uint value in values)
                Emit(value);
            return true;
        }

        public bool SetShRegister(uint offset, uint value) => SetShRegisters(offset, [value]);

        /// <summary><c>SET_UCONFIG_REG</c> of one register at <paramref name="offset"/> in the UCONFIG window.</summary>
        public bool SetUconfigRegister(uint offset, uint value)
        {
            if (!Fits(3))
                return false;
            Emit(Header(Pm4.Opcode.SET_UCONFIG_REG, 1));
            Emit(offset & Pm4.Mec.SET_UCONFIG_REG.reg_offset_Mask);
            Emit(value);
            return true;
        }

        /// <summary><c>radeon_event_write()</c>: an <c>EVENT_WRITE</c> without an address (CS_PARTIAL_FLUSH and the like).</summary>
        public bool EventWrite(uint eventType, uint eventIndex)
        {
            if (!Fits(2))
                return false;
            Emit(Header(Pm4.Opcode.EVENT_WRITE, 0));
            Emit((eventType << Pm4.Mec.EVENT_WRITE.event_type_Shift & Pm4.Mec.EVENT_WRITE.event_type_Mask)
                 | (eventIndex << Pm4.Mec.EVENT_WRITE.event_index_Shift & Pm4.Mec.EVENT_WRITE.event_index_Mask));
            return true;
        }

        /// <summary>
        /// <c>ac_emit_cp_acquire_mem()</c> on the compute queue (GFX10+): the caches <paramref name="gcrCntl"/> names written
        /// back and invalidated over all memory, engine 0, <c>CP_COHER_SIZE_HI</c> 0xff; it does not wait for idle.
        /// </summary>
        public bool AcquireMemory(uint gcrCntl)
        {
            if (!Fits(Pm4.Mec.ACQUIRE_MEM.Dwords))
                return false;
            Emit(Header(Pm4.Opcode.ACQUIRE_MEM, Pm4.Mec.ACQUIRE_MEM.Dwords - 2));
            Emit(0);
            Emit(0xFFFFFFFF);
            Emit(0xFF);
            Emit(0);
            Emit(0);
            Emit(0x0000000A);
            Emit(gcrCntl & Pm4.Mec.ACQUIRE_MEM.gcr_cntl_Mask);
            return true;
        }

        /// <summary><c>DISPATCH_DIRECT</c> of <paramref name="x"/> × <paramref name="y"/> × <paramref name="z"/> workgroups.</summary>
        public bool Dispatch(uint x, uint y, uint z, uint initiator)
        {
            if (!Fits(Pm4.Mec.DISPATCH_DIRECT.Dwords))
                return false;
            Emit(Header(Pm4.Opcode.DISPATCH_DIRECT, Pm4.Mec.DISPATCH_DIRECT.Dwords - 2));
            Emit(x);
            Emit(y);
            Emit(z);
            Emit(initiator);
            return true;
        }

        /// <summary>
        /// <c>radv_cs_emit_cp_dma()</c> on GFX11's compute queue: up to <see cref="MaxDmaBytes"/> copied through L2 (or, with
        /// <paramref name="fill"/>, <paramref name="source"/>'s low half written as data), <c>RAW_WAIT</c> when an earlier
        /// DMA wrote the source. The MEC always waits for its DMA (RADV's "MEC always sync"), so no <c>CP_SYNC</c>.
        /// </summary>
        public bool DmaData(ulong destination, ulong source, uint bytes, bool fill, bool rawWait)
        {
            if (bytes > MaxDmaBytes)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            if (!Fits(Pm4.Mec.DMA_DATA.Dwords))
                return false;
            uint sourceSelect = fill ? Pm4.Mec.DMA_DATA.src_sel_Values.data : Pm4.Mec.DMA_DATA.src_sel_Values.src_addr_using_l2;
            Emit(Header(Pm4.Opcode.DMA_DATA, Pm4.Mec.DMA_DATA.Dwords - 2));
            Emit((Pm4.Mec.DMA_DATA.dst_sel_Values.dst_addr_using_l2 << Pm4.Mec.DMA_DATA.dst_sel_Shift & Pm4.Mec.DMA_DATA.dst_sel_Mask)
                 | (sourceSelect << Pm4.Mec.DMA_DATA.src_sel_Shift & Pm4.Mec.DMA_DATA.src_sel_Mask));
            Emit((uint)source);
            Emit((uint)(source >> 32));
            Emit((uint)destination);
            Emit((uint)(destination >> 32));
            Emit((bytes << Pm4.Mec.DMA_DATA.byte_count_Shift & Pm4.Mec.DMA_DATA.byte_count_Mask) | (rawWait ? Pm4.Mec.DMA_DATA.raw_wait_Mask : 0));
            return true;
        }

        /// <summary><c>WRITE_DATA</c> of <paramref name="values"/> to memory at <paramref name="address"/>, write confirmed (vkCmdUpdateBuffer).</summary>
        public bool WriteData(ulong address, scoped ReadOnlySpan<uint> values)
        {
            if (values.Length == 0 || !Fits(values.Length + 4))
                return false;
            Emit(Header(Pm4.Opcode.WRITE_DATA, (uint)values.Length + 2));
            Emit(Pm4.Mec.WRITE_DATA.dst_sel_Values.memory << Pm4.Mec.WRITE_DATA.dst_sel_Shift | Pm4.Mec.WRITE_DATA.wr_confirm_Mask);
            Emit((uint)address & 0xFFFFFFFC);
            Emit((uint)(address >> 32));
            foreach (uint value in values)
                Emit(value);
            return true;
        }

        /// <summary>
        /// A bottom-of-pipe timestamp (<c>radv_write_timestamp()</c> through <c>ac_emit_cp_release_mem()</c>):
        /// <c>RELEASE_MEM</c> of <c>BOTTOM_OF_PIPE_TS</c>, the GPU's clock counter, 64 bits, to <paramref name="address"/>.
        /// </summary>
        public bool TimestampBottomOfPipe(ulong address)
        {
            if (!Fits(Pm4.Mec.RELEASE_MEM.Dwords))
                return false;
            Emit(Header(Pm4.Opcode.RELEASE_MEM, Pm4.Mec.RELEASE_MEM.Dwords - 2));
            Emit((VgtEvent.BottomOfPipeTs << Pm4.Mec.RELEASE_MEM.event_type_Shift & Pm4.Mec.RELEASE_MEM.event_type_Mask)
                 | (Pm4.Mec.RELEASE_MEM.event_index_Values.end_of_pipe << Pm4.Mec.RELEASE_MEM.event_index_Shift & Pm4.Mec.RELEASE_MEM.event_index_Mask));
            Emit(Pm4.Mec.RELEASE_MEM.data_sel_Values.send_gpu_clock_counter << Pm4.Mec.RELEASE_MEM.data_sel_Shift);
            Emit((uint)address);
            Emit((uint)(address >> 32));
            Emit(0);
            Emit(0);
            Emit(0);
            return true;
        }

        /// <summary>
        /// A top-of-pipe timestamp (<c>radv_write_timestamp()</c>): <c>COPY_DATA</c> of the GPU's clock counter, 64 bits, to
        /// <paramref name="address"/>, write confirmed.
        /// </summary>
        public bool TimestampTopOfPipe(ulong address)
        {
            if (!Fits(Pm4.Mec.COPY_DATA.Dwords))
                return false;
            Emit(Header(Pm4.Opcode.COPY_DATA, Pm4.Mec.COPY_DATA.Dwords - 2));
            Emit((Pm4.Mec.COPY_DATA.src_sel_Values.gpu_clock_count << Pm4.Mec.COPY_DATA.src_sel_Shift & Pm4.Mec.COPY_DATA.src_sel_Mask)
                 | (Pm4.Mec.COPY_DATA.dst_sel_Values.tc_l2 << Pm4.Mec.COPY_DATA.dst_sel_Shift & Pm4.Mec.COPY_DATA.dst_sel_Mask)
                 | Pm4.Mec.COPY_DATA.count_sel_Mask | Pm4.Mec.COPY_DATA.wr_confirm_Mask);
            Emit(0);
            Emit(0);
            Emit((uint)address);
            Emit((uint)(address >> 32));
            return true;
        }

        private readonly bool Fits(int dwords) => Position + dwords <= _dwords.Length;

        private void Emit(uint dword) => _dwords[Position++] = dword;
    }
}

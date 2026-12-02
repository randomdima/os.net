using System;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// <c>VGT_EVENT_TYPE</c> values the compute and graphics paths send (<c>soc21_enum.h</c>; an enum, ported by hand as R7's
    /// <see cref="ComputeQueue.CacheFlushAndInvTsEvent"/> was).
    /// </summary>
    public static class VgtEvent
    {
        public const uint CsPartialFlush = 0x07;
        public const uint VsPartialFlush = 0x0F;
        public const uint PsPartialFlush = 0x10;
        public const uint CacheFlushAndInvTsEvent = 0x14;
        public const uint BottomOfPipeTs = 0x28;
        public const uint FlushAndInvCbDataTs = 0x2D;
        public const uint FlushAndInvCbMeta = 0x2E;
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

        /// <summary><c>SET_CONTEXT_REG</c> of consecutive registers from <paramref name="offset"/> in the context window (the graphics queue's).</summary>
        public bool SetContextRegisters(uint offset, scoped ReadOnlySpan<uint> values)
        {
            if (!Fits(values.Length + 2))
                return false;
            Emit(Header(Pm4.Opcode.SET_CONTEXT_REG, (uint)values.Length));
            Emit(offset & Pm4.Pfp.SET_CONTEXT_REG.reg_offset_Mask);
            foreach (uint value in values)
                Emit(value);
            return true;
        }

        public bool SetContextRegister(uint offset, uint value) => SetContextRegisters(offset, [value]);

        /// <summary>A packet of the graphics queue with its body as given: the draw and state packets the backend builds itself.</summary>
        public bool Packet(uint opcode, scoped ReadOnlySpan<uint> body)
        {
            if (body.Length == 0 || !Fits(body.Length + 1))
                return false;
            Emit(Header(opcode, (uint)body.Length - 1));
            foreach (uint value in body)
                Emit(value);
            return true;
        }

        /// <summary>
        /// A NOP carrying <paramref name="dwords"/> of data the CP skips (RADV's upload buffer kept in the command stream):
        /// returns the data's first dword's index in the buffer, or -1 when it does not fit.
        /// </summary>
        public int Embed(int dwords)
        {
            if (dwords <= 0 || !Fits(dwords + 1))
                return -1;
            Emit(Header(Pm4.Opcode.NOP, (uint)dwords - 1));
            int at = Position;
            for (int i = 0; i < dwords; i++)
                Emit(0);
            return at;
        }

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

        /// <summary>
        /// <c>SET_UCONFIG_REG_INDEX</c> of one register with an index (<c>ac_cmdbuf_set_ucfg_reg_idx()</c>: 1 for
        /// <c>VGT_PRIMITIVE_TYPE</c>, 2 for <c>VGT_INDEX_TYPE</c>), as the graphics queue takes them on GFX9 and later.
        /// </summary>
        public bool SetUconfigRegisterIndex(uint offset, uint index, uint value)
        {
            if (!Fits(3))
                return false;
            Emit(Header(Pm4.Opcode.SET_UCONFIG_REG_INDEX, 1));
            Emit(offset & Pm4.Mec.SET_UCONFIG_REG.reg_offset_Mask | index << 28);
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
        /// <c>ac_emit_cp_acquire_mem()</c> (GFX10+): the caches <paramref name="gcrCntl"/> names written back and invalidated
        /// over all memory, by engine 0 (the prefetch parser on the graphics queue); <c>CP_COHER_SIZE_HI</c> 0xff on the
        /// compute queue, 0xffffff on GFX11's graphics queue (<paramref name="graphics"/>). It does not wait for idle.
        /// </summary>
        public bool AcquireMemory(uint gcrCntl, bool graphics = false)
        {
            if (!Fits(Pm4.Mec.ACQUIRE_MEM.Dwords))
                return false;
            Emit(Header(Pm4.Opcode.ACQUIRE_MEM, Pm4.Mec.ACQUIRE_MEM.Dwords - 2));
            Emit(0);
            Emit(0xFFFFFFFF);
            Emit(graphics ? 0xFFFFFFu : 0xFFu);
            Emit(0);
            Emit(0);
            Emit(0x0000000A);
            Emit(gcrCntl & Pm4.Mec.ACQUIRE_MEM.gcr_cntl_Mask);
            return true;
        }

        /// <summary>
        /// <c>ac_emit_cp_release_mem_pws()</c> on GFX11: <paramref name="eventType"/> at the end of the pipe with the cache
        /// actions of <paramref name="gcrCntl"/> (an <c>ACQUIRE_MEM</c> <c>GCR_CNTL</c>, re-encoded for <c>RELEASE_MEM</c>) and
        /// the pixel wait sync counter, writing nothing; <see cref="AcquireMemPixelWaitSync"/> waits for it.
        /// </summary>
        public bool ReleaseMemPixelWaitSync(uint eventType, uint gcrCntl)
        {
            if (!Fits(Pm4.Pfp.RELEASE_MEM.Dwords))
                return false;
            uint gcr = 0;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_WB) != 0)
                gcr |= Pm4Gcr.RELEASE_MEM_GCR_GLM_WB;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_INV) != 0)
                gcr |= Pm4Gcr.RELEASE_MEM_GCR_GLM_INV;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLV_INV) != 0)
                gcr |= Pm4Gcr.RELEASE_MEM_GCR_GLV_INV;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL1_INV) != 0)
                gcr |= Pm4Gcr.RELEASE_MEM_GCR_GL1_INV;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_INV) != 0)
                gcr |= Pm4Gcr.RELEASE_MEM_GCR_GL2_INV;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_WB) != 0)
                gcr |= Pm4Gcr.RELEASE_MEM_GCR_GL2_WB;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_SEQ) != 0)
                gcr |= Pm4Gcr.RELEASE_MEM_GCR_SEQ;
            if ((gcrCntl & Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLK_INV) != 0)
                gcr |= Pm4.Pfp.RELEASE_MEM.glk_inv_Mask;
            Emit(Header(Pm4.Opcode.RELEASE_MEM, Pm4.Pfp.RELEASE_MEM.Dwords - 2));
            Emit((eventType << Pm4.Pfp.RELEASE_MEM.event_type_Shift & Pm4.Pfp.RELEASE_MEM.event_type_Mask)
                 | (Pm4.Pfp.RELEASE_MEM.event_index_Values.end_of_pipe << Pm4.Pfp.RELEASE_MEM.event_index_Shift & Pm4.Pfp.RELEASE_MEM.event_index_Mask)
                 | gcr | Pm4.Pfp.RELEASE_MEM.pws_enable_Mask);
            for (int i = 0; i < 6; i++)
                Emit(0);
            return true;
        }

        /// <summary>
        /// <c>ac_emit_cp_acquire_mem_pws()</c> at the PFP: wait for the last end-of-pipe event's pixel wait sync, then the
        /// caches <paramref name="gcrCntl"/> names over all memory.
        /// </summary>
        public bool AcquireMemPixelWaitSync(uint gcrCntl)
        {
            if (!Fits(Pm4.Pfp.ACQUIRE_MEM.Dwords))
                return false;
            Emit(Header(Pm4.Opcode.ACQUIRE_MEM, Pm4.Pfp.ACQUIRE_MEM.Dwords - 2));
            Emit((Pm4.Pfp.ACQUIRE_MEM.pws_stage_sel_Values.cp_pfp << Pm4.Pfp.ACQUIRE_MEM.pws_stage_sel_Shift & Pm4.Pfp.ACQUIRE_MEM.pws_stage_sel_Mask)
                 | (Pm4.Pfp.ACQUIRE_MEM.pws_counter_sel_Values.ts_select << Pm4.Pfp.ACQUIRE_MEM.pws_counter_sel_Shift & Pm4.Pfp.ACQUIRE_MEM.pws_counter_sel_Mask)
                 | Pm4.Pfp.ACQUIRE_MEM.pws_ena2_Mask);
            Emit(0xFFFFFFFF);
            Emit(0x01FFFFFF);
            Emit(0);
            Emit(0);
            Emit(Pm4.Pfp.ACQUIRE_MEM.pws_ena_Mask);
            Emit(gcrCntl & Pm4.Pfp.ACQUIRE_MEM.gcr_cntl_Mask);
            return true;
        }

        /// <summary><c>ac_emit_cp_pfp_sync_me()</c>: the PFP waits for the ME, so a wait the ME did holds for what the PFP fetches.</summary>
        public bool PfpSyncMe()
        {
            if (!Fits(Pm4.Pfp.PFP_SYNC_ME.Dwords))
                return false;
            Emit(Header(Pm4.Opcode.PFP_SYNC_ME, 0));
            Emit(0);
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
        /// DMA wrote the source. The MEC always waits for its DMA (RADV's "MEC always sync"); on the graphics queue the last
        /// packet of a copy or fill sets <c>CP_SYNC</c> (<paramref name="sync"/>, <c>radv_cp_dma_prepare()</c>).
        /// </summary>
        public bool DmaData(ulong destination, ulong source, uint bytes, bool fill, bool rawWait, bool sync = false)
        {
            if (bytes > MaxDmaBytes)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            if (!Fits(Pm4.Mec.DMA_DATA.Dwords))
                return false;
            uint sourceSelect = fill ? Pm4.Mec.DMA_DATA.src_sel_Values.data : Pm4.Mec.DMA_DATA.src_sel_Values.src_addr_using_l2;
            Emit(Header(Pm4.Opcode.DMA_DATA, Pm4.Mec.DMA_DATA.Dwords - 2));
            Emit((Pm4.Mec.DMA_DATA.dst_sel_Values.dst_addr_using_l2 << Pm4.Mec.DMA_DATA.dst_sel_Shift & Pm4.Mec.DMA_DATA.dst_sel_Mask)
                 | (sourceSelect << Pm4.Mec.DMA_DATA.src_sel_Shift & Pm4.Mec.DMA_DATA.src_sel_Mask) | (sync ? Pm4.Pfp.DMA_DATA.cp_sync_Mask : 0));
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

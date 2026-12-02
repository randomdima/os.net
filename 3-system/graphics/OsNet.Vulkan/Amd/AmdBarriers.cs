using System;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Vulkan.Amd
{
    /// <summary>RADV's cache and wait flags a barrier sets (<c>enum radv_cmd_flush_bits</c>), the ones GFX11 and the census need.</summary>
    [Flags]
    internal enum FlushBits
    {
        None = 0,
        InvScache = 1 << 0,
        InvVcache = 1 << 1,
        InvL2 = 1 << 2,
        WbL2 = 1 << 3,
        CsPartialFlush = 1 << 4,
        InvL2Metadata = 1 << 5,
        FlushAndInvCb = 1 << 6,
        FlushAndInvDb = 1 << 7,
        PsPartialFlush = 1 << 8,
        VsPartialFlush = 1 << 9,

        /// <summary><c>radv_emit_cache_flush()</c> drops these on the compute queue.</summary>
        GraphicsOnly = InvL2Metadata | FlushAndInvCb | FlushAndInvDb | PsPartialFlush | VsPartialFlush,
    }

    /// <summary>
    /// Barriers as RADV turns them into flushes for GFX11 (Mesa 26.2.6 <c>radv_cmd_buffer.c</c>: <c>radv_stage_flush()</c>,
    /// <c>radv_src_access_flush()</c>, <c>radv_dst_access_flush()</c>; <c>radv_cs.c</c>: <c>gfx10_cs_emit_cache_flush()</c>),
    /// for buffers and for the backend's images, which have no metadata (no DCC, HTILE or CMASK) and so are coherent with
    /// L2 (<c>radv_image_is_l2_coherent()</c>: never pipe-misaligned). The CB/DB metadata flags RADV also sets change
    /// nothing GFX11 emits and are left out.
    /// </summary>
    internal static class AmdBarriers
    {
        private const ulong StageTopOfPipe = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT;
        private const ulong StageDrawIndirect = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT;
        private const ulong StageVertexInput = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT;
        private const ulong StageVertexShader = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT;
        private const ulong StageFragmentShader = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT;
        private const ulong StageEarlyTests = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT;
        private const ulong StageLateTests = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT;
        private const ulong StageColorOutput = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT;
        private const ulong StageCompute = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;
        private const ulong StageTransfer = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
        private const ulong StageBottomOfPipe = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT;
        private const ulong StageHost = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_HOST_BIT;
        private const ulong StageAllGraphics = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT;
        private const ulong StageAllCommands = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;
        private const ulong StagePreRasterization = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_PRE_RASTERIZATION_SHADERS_BIT;
        private const ulong StageCopies = (ulong)(VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COPY_BIT | VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_RESOLVE_BIT
                                                  | VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_BLIT_BIT | VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_CLEAR_BIT);
        private const ulong StageFragmentSide = StageFragmentShader | StageEarlyTests | StageLateTests | StageColorOutput;
        private const ulong StageVertexSide = StageDrawIndirect | StageVertexInput | StageVertexShader | StagePreRasterization;

        private const ulong IndirectRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT;
        private const ulong IndexRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_INDEX_READ_BIT;
        private const ulong VertexAttributeRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT;
        private const ulong UniformRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_UNIFORM_READ_BIT;
        private const ulong InputAttachmentRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_INPUT_ATTACHMENT_READ_BIT;
        private const ulong ShaderRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_READ_BIT;
        private const ulong ShaderWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_WRITE_BIT;
        private const ulong ColorRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT;
        private const ulong ColorWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT;
        private const ulong DepthRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT;
        private const ulong DepthWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
        private const ulong TransferRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_READ_BIT;
        private const ulong TransferWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_WRITE_BIT;
        private const ulong HostRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_HOST_READ_BIT;
        private const ulong HostWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_HOST_WRITE_BIT;
        private const ulong MemoryRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_MEMORY_READ_BIT;
        private const ulong MemoryWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_MEMORY_WRITE_BIT;
        private const ulong SampledRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_SAMPLED_READ_BIT;
        private const ulong StorageRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_STORAGE_READ_BIT;
        private const ulong StorageWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT;

        /// <summary>
        /// <c>radv_stage_flush()</c>: the compute engine waits for its work when a source stage could have run there; the
        /// pixel or vertex stages wait for theirs on the graphics queue.
        /// </summary>
        public static FlushBits StageFlush(ulong sourceStages)
        {
            if ((sourceStages & StageCopies) != 0)
                sourceStages |= StageTransfer;
            FlushBits bits = (sourceStages & (StageCompute | StageTransfer | StageBottomOfPipe | StageAllCommands)) != 0 ? FlushBits.CsPartialFlush : FlushBits.None;
            if ((sourceStages & (StageFragmentSide | StageTransfer | StageBottomOfPipe | StageAllGraphics | StageAllCommands)) != 0)
                bits |= FlushBits.PsPartialFlush;
            else if ((sourceStages & StageVertexSide) != 0)
                bits |= FlushBits.VsPartialFlush;
            return bits;
        }

        /// <summary>
        /// <c>radv_src_access_flush()</c>: a buffer or memory barrier (<paramref name="image"/> null) is not coherent with L2
        /// for RADV, an image of the backend's is; an image's shader writes outside a storage image are a meta operation's,
        /// whose CB or DB is flushed.
        /// </summary>
        public static FlushBits Source(ulong stages, ulong access, AmdImage image = null)
        {
            if ((access & MemoryWrite) != 0)
                access |= WritesOf(stages);
            if ((access & ShaderWrite) != 0)
                access |= StorageWrite;
            bool coherent = image != null;
            FlushBits bits = FlushBits.None;
            if ((access & StorageWrite) != 0)
            {
                if (image != null && (image.Usage & (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_STORAGE_BIT) == 0)
                    bits |= image.Format.IsDepth ? FlushBits.FlushAndInvDb : FlushBits.FlushAndInvCb;
                if (!coherent)
                    bits |= FlushBits.InvL2;
            }
            if ((access & ColorWrite) != 0)
                bits |= FlushBits.FlushAndInvCb | (coherent ? FlushBits.None : FlushBits.InvL2);
            if ((access & DepthWrite) != 0)
                bits |= FlushBits.FlushAndInvDb | (coherent ? FlushBits.None : FlushBits.InvL2);
            if ((access & TransferWrite) != 0)
                bits |= FlushBits.FlushAndInvCb | FlushBits.FlushAndInvDb | (coherent ? FlushBits.None : FlushBits.InvL2);
            return bits;
        }

        /// <summary>
        /// <c>radv_dst_access_flush()</c>: shader reads invalidate the vector and (ACO's SMEM loads of buffers) scalar caches;
        /// L2 only when not coherent (<paramref name="l2Coherent"/>, <c>can_skip_buffer_l2_flushes()</c>); a buffer's or
        /// memory's L2 metadata on the graphics queue, which images without metadata do not have; a storage image's colour
        /// or depth reads flush its CB or DB. Indirect arguments need nothing: GFX10.3 and later load the grid size from
        /// user SGPRs.
        /// </summary>
        public static FlushBits Destination(ulong stages, ulong access, bool l2Coherent, AmdImage image = null)
        {
            if ((access & MemoryRead) != 0)
                access |= ReadsOf(stages);
            if ((access & ShaderRead) != 0)
                access |= SampledRead | StorageRead;
            bool coherent = l2Coherent || image != null;
            bool storage = image == null || (image.Usage & (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_STORAGE_BIT) != 0;
            FlushBits metadata = image == null ? FlushBits.InvL2Metadata : FlushBits.None;
            FlushBits bits = FlushBits.None;
            if ((access & UniformRead) != 0)
                bits |= FlushBits.InvVcache | FlushBits.InvScache;
            if ((access & (VertexAttributeRead | InputAttachmentRead | TransferRead)) != 0)
                bits |= FlushBits.InvVcache | metadata | (coherent ? FlushBits.None : FlushBits.InvL2);
            if ((access & (StorageRead | SampledRead)) != 0)
            {
                if ((access & StorageRead) != 0 && image == null)
                    bits |= FlushBits.InvScache;
                bits |= FlushBits.InvVcache | metadata | (coherent ? FlushBits.None : FlushBits.InvL2);
            }
            if ((access & ColorRead) != 0 && storage)
                bits |= FlushBits.FlushAndInvCb;
            if ((access & DepthRead) != 0 && storage)
                bits |= FlushBits.FlushAndInvDb;
            return bits;
        }

        /// <summary>The stage flush applies unless the destination is only the bottom of the pipe or nothing (<c>radv_barrier()</c>).</summary>
        public static bool WaitsForSource(ulong destinationStages) => destinationStages != StageBottomOfPipe && destinationStages != 0;

        /// <summary><c>vk_write_access2_for_pipeline_stage_flags2()</c> (Vulkan's stage-access table), the stages the census uses.</summary>
        private static ulong WritesOf(ulong stages)
        {
            if ((stages & StageAllCommands) != 0)
                return StorageWrite | TransferWrite | HostWrite | ColorWrite | DepthWrite;
            ulong access = 0;
            if ((stages & (StageCompute | StageVertexShader | StageFragmentShader | StagePreRasterization | StageAllGraphics)) != 0)
                access |= StorageWrite | ShaderWrite;
            if ((stages & (StageColorOutput | StageAllGraphics)) != 0)
                access |= ColorWrite;
            if ((stages & (StageEarlyTests | StageLateTests | StageAllGraphics)) != 0)
                access |= DepthWrite;
            if ((stages & (StageTransfer | StageCopies)) != 0)
                access |= TransferWrite;
            if ((stages & StageHost) != 0)
                access |= HostWrite;
            return access;
        }

        /// <summary><c>vk_read_access2_for_pipeline_stage_flags2()</c>, the stages the census uses.</summary>
        private static ulong ReadsOf(ulong stages)
        {
            if ((stages & StageAllCommands) != 0)
                return IndirectRead | IndexRead | VertexAttributeRead | UniformRead | SampledRead | StorageRead | TransferRead | HostRead | ColorRead | DepthRead
                       | InputAttachmentRead;
            ulong access = 0;
            if ((stages & (StageDrawIndirect | StageAllGraphics)) != 0)
                access |= IndirectRead;
            if ((stages & (StageVertexInput | StageAllGraphics)) != 0)
                access |= IndexRead | VertexAttributeRead;
            if ((stages & (StageCompute | StageVertexShader | StageFragmentShader | StagePreRasterization | StageAllGraphics)) != 0)
                access |= UniformRead | SampledRead | StorageRead;
            if ((stages & (StageFragmentShader | StageAllGraphics)) != 0)
                access |= InputAttachmentRead;
            if ((stages & (StageColorOutput | StageAllGraphics)) != 0)
                access |= ColorRead;
            if ((stages & (StageEarlyTests | StageLateTests | StageAllGraphics)) != 0)
                access |= DepthRead;
            if ((stages & (StageTransfer | StageCopies)) != 0)
                access |= TransferRead;
            if ((stages & StageHost) != 0)
                access |= HostRead;
            return access;
        }

        /// <summary><c>gfx10_cs_emit_cache_flush()</c>'s <c>GCR_CNTL</c> for the cache flags.</summary>
        public static uint GcrCntl(FlushBits bits)
        {
            uint gcr = 0;
            if ((bits & FlushBits.InvScache) != 0)
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLK_INV;
            if ((bits & FlushBits.InvVcache) != 0)
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLV_INV;
            if ((bits & (FlushBits.InvScache | FlushBits.InvVcache)) != 0)
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL1_INV;
            if ((bits & FlushBits.InvL2) != 0)
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_WB;
            else if ((bits & FlushBits.WbL2) != 0)
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_WB;
            if ((bits & (FlushBits.InvL2 | FlushBits.WbL2 | FlushBits.InvL2Metadata)) != 0)
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_WB;
            return gcr;
        }

        /// <summary>
        /// <c>gfx10_cs_emit_cache_flush()</c> on GFX11's compute queue (<paramref name="graphics"/> false: the graphics-only
        /// flags dropped, as <c>radv_emit_cache_flush()</c> drops them) or graphics queue: CB and DB flushed by an end-of-pipe
        /// event that the PFP then waits for (pixel wait sync), else the shader stages' partial flushes; the caches by
        /// <c>ACQUIRE_MEM</c>, or just the PFP synchronised with the ME when only waits were asked for.
        /// </summary>
        public static bool Emit(ref Pm4Writer w, FlushBits bits, bool graphics)
        {
            if (!graphics)
            {
                bits &= ~FlushBits.GraphicsOnly;
                if ((bits & FlushBits.CsPartialFlush) != 0 && !w.EventWrite(VgtEvent.CsPartialFlush, Pm4.Mec.EVENT_WRITE.event_index_Values.cs_partial_flush))
                    return false;
                uint computeGcr = GcrCntl(bits);
                return computeGcr == 0 || w.AcquireMemory(computeGcr);
            }
            uint gcr = GcrCntl(bits);
            uint cbDbEvent = 0;
            if ((bits & (FlushBits.FlushAndInvCb | FlushBits.FlushAndInvDb)) != 0)
            {
                if ((bits & FlushBits.FlushAndInvCb) != 0 && !w.EventWrite(VgtEvent.FlushAndInvCbMeta, Pm4.Pfp.EVENT_WRITE.event_index_Values.other))
                    return false;
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_SEQ;
                // GFX11 has no DB-only data timestamp that flushes: the combined event serves a DB flush alone too.
                cbDbEvent = (bits & FlushBits.FlushAndInvDb) == 0 ? VgtEvent.FlushAndInvCbDataTs : VgtEvent.CacheFlushAndInvTsEvent;
            }
            else if ((bits & FlushBits.PsPartialFlush) != 0)
            {
                if (!w.EventWrite(VgtEvent.PsPartialFlush, Pm4.Pfp.EVENT_WRITE.event_index_Values.cs_vs_ps_partial_flush))
                    return false;
            }
            else if ((bits & FlushBits.VsPartialFlush) != 0 && !w.EventWrite(VgtEvent.VsPartialFlush, Pm4.Pfp.EVENT_WRITE.event_index_Values.cs_vs_ps_partial_flush))
                return false;
            if ((bits & FlushBits.CsPartialFlush) != 0 && !w.EventWrite(VgtEvent.CsPartialFlush, Pm4.Pfp.EVENT_WRITE.event_index_Values.cs_vs_ps_partial_flush))
                return false;
            if (cbDbEvent != 0)
            {
                // ac_emit_cp_release_mem_pws() then ac_emit_cp_acquire_mem_pws() at the PFP: the event's own cache actions
                // first, the rest after the wait.
                if (!w.ReleaseMemPixelWaitSync(cbDbEvent, gcr & ~Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLI_INV) || !w.AcquireMemPixelWaitSync(gcr & ~ReleaseActions))
                    return false;
                gcr = 0;
            }
            if ((gcr & ~Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_SEQ) != 0)
                return w.AcquireMemory(gcr, graphics: true);
            if (cbDbEvent != 0 || (bits & (FlushBits.PsPartialFlush | FlushBits.VsPartialFlush | FlushBits.CsPartialFlush)) != 0)
                return w.PfpSyncMe();
            return true;
        }

        /// <summary>The cache actions <c>RELEASE_MEM</c> carries out, which the PFP's wait afterwards need not repeat.</summary>
        private const uint ReleaseActions = Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLK_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLV_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_INV
                                            | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_WB | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_WB | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_INV
                                            | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL1_INV;

        public static ulong TopOfPipe => StageTopOfPipe;
    }
}

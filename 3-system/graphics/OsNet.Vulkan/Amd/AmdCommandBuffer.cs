using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>RADV's cache and wait flags a barrier sets (<c>enum radv_cmd_flush_bits</c>), the compute queue's share of them.</summary>
    [Flags]
    internal enum FlushBits
    {
        None = 0,
        InvScache = 1 << 0,
        InvVcache = 1 << 1,
        InvL2 = 1 << 2,
        WbL2 = 1 << 3,
        CsPartialFlush = 1 << 4,
    }

    /// <summary>
    /// Barriers as RADV turns them into flushes for GFX11's compute queue (Mesa 26.2.6 <c>radv_cmd_buffer.c</c>:
    /// <c>radv_stage_flush()</c>, <c>radv_src_access_flush()</c>, <c>radv_dst_access_flush()</c>; <c>radv_cs.c</c>:
    /// <c>gfx10_cs_emit_cache_flush()</c>), for buffers: R9 has no images. The colour, depth and graphics-stage flushes those
    /// functions also set are dropped on the compute queue (<c>radv_emit_cache_flush()</c>), so they are left out here.
    /// </summary>
    internal static class AmdBarriers
    {
        private const ulong StageTopOfPipe = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT;
        private const ulong StageDrawIndirect = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT;
        private const ulong StageCompute = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;
        private const ulong StageTransfer = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
        private const ulong StageBottomOfPipe = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT;
        private const ulong StageHost = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_HOST_BIT;
        private const ulong StageAllCommands = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;
        private const ulong StageCopies = (ulong)(VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COPY_BIT | VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_RESOLVE_BIT
                                                  | VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_BLIT_BIT | VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_CLEAR_BIT);

        private const ulong IndirectRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT;
        private const ulong UniformRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_UNIFORM_READ_BIT;
        private const ulong ShaderRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_READ_BIT;
        private const ulong ShaderWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_WRITE_BIT;
        private const ulong TransferRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_READ_BIT;
        private const ulong TransferWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_WRITE_BIT;
        private const ulong HostRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_HOST_READ_BIT;
        private const ulong HostWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_HOST_WRITE_BIT;
        private const ulong MemoryRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_MEMORY_READ_BIT;
        private const ulong MemoryWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_MEMORY_WRITE_BIT;
        private const ulong SampledRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_SAMPLED_READ_BIT;
        private const ulong StorageRead = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_STORAGE_READ_BIT;
        private const ulong StorageWrite = (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT;

        /// <summary><c>radv_stage_flush()</c>: the compute engine waits for its work when a source stage could have run there.</summary>
        public static FlushBits StageFlush(ulong sourceStages)
        {
            if ((sourceStages & StageCopies) != 0)
                sourceStages |= StageTransfer;
            return (sourceStages & (StageCompute | StageTransfer | StageBottomOfPipe | StageAllCommands)) != 0 ? FlushBits.CsPartialFlush : FlushBits.None;
        }

        /// <summary><c>radv_src_access_flush()</c> for a buffer: writes by shaders or transfers leave L2 to be written back and invalidated.</summary>
        public static FlushBits Source(ulong stages, ulong access)
        {
            if ((access & MemoryWrite) != 0)
                access |= WritesOf(stages);
            if ((access & ShaderWrite) != 0)
                access |= StorageWrite;
            return (access & (StorageWrite | TransferWrite)) != 0 ? FlushBits.InvL2 : FlushBits.None;
        }

        /// <summary>
        /// <c>radv_dst_access_flush()</c> for a buffer: shader reads invalidate the vector and (ACO's SMEM loads) scalar
        /// caches; L2 only when it is not coherent for buffers (<paramref name="l2Coherent"/>, <c>can_skip_buffer_l2_flushes()</c>).
        /// Indirect arguments need nothing: GFX10.3 and later load the grid size from user SGPRs.
        /// </summary>
        public static FlushBits Destination(ulong stages, ulong access, bool l2Coherent)
        {
            if ((access & MemoryRead) != 0)
                access |= ReadsOf(stages);
            if ((access & ShaderRead) != 0)
                access |= SampledRead | StorageRead;
            FlushBits bits = FlushBits.None;
            if ((access & UniformRead) != 0)
                bits |= FlushBits.InvVcache | FlushBits.InvScache;
            if ((access & TransferRead) != 0)
                bits |= FlushBits.InvVcache | (l2Coherent ? FlushBits.None : FlushBits.InvL2);
            if ((access & (StorageRead | SampledRead)) != 0)
            {
                if ((access & StorageRead) != 0)
                    bits |= FlushBits.InvScache;
                bits |= FlushBits.InvVcache | (l2Coherent ? FlushBits.None : FlushBits.InvL2);
            }
            return bits;
        }

        /// <summary>The stage flush applies unless the destination is only the bottom of the pipe or nothing (<c>radv_barrier()</c>).</summary>
        public static bool WaitsForSource(ulong destinationStages) => destinationStages != StageBottomOfPipe && destinationStages != 0;

        /// <summary><c>vk_write_access2_for_pipeline_stage_flags2()</c>, the stages R9 runs.</summary>
        private static ulong WritesOf(ulong stages)
        {
            if ((stages & StageAllCommands) != 0)
                return StorageWrite | TransferWrite | HostWrite;
            ulong access = 0;
            if ((stages & StageCompute) != 0)
                access |= StorageWrite | ShaderWrite;
            if ((stages & (StageTransfer | StageCopies)) != 0)
                access |= TransferWrite;
            if ((stages & StageHost) != 0)
                access |= HostWrite;
            return access;
        }

        /// <summary><c>vk_read_access2_for_pipeline_stage_flags2()</c>, the stages R9 runs.</summary>
        private static ulong ReadsOf(ulong stages)
        {
            if ((stages & StageAllCommands) != 0)
                return IndirectRead | UniformRead | SampledRead | StorageRead | TransferRead | HostRead;
            ulong access = 0;
            if ((stages & StageDrawIndirect) != 0)
                access |= IndirectRead;
            if ((stages & StageCompute) != 0)
                access |= UniformRead | SampledRead | StorageRead;
            if ((stages & (StageTransfer | StageCopies)) != 0)
                access |= TransferRead;
            if ((stages & StageHost) != 0)
                access |= HostRead;
            return access;
        }

        /// <summary><c>gfx10_cs_emit_cache_flush()</c>'s <c>GCR_CNTL</c> for the compute queue.</summary>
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
            if ((bits & (FlushBits.InvL2 | FlushBits.WbL2)) != 0)
                gcr |= Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_WB;
            return gcr;
        }

        public static ulong TopOfPipe => StageTopOfPipe;
    }

    /// <summary>A command pool: the segments its command buffers record into, reused once their last submission is done.</summary>
    internal sealed class AmdCommandPool(AmdDevice device, ulong handle) : AmdObject(handle)
    {
        private readonly Stack<(GpuMemory Block, FenceTimeline Timeline, uint Sequence)> _free = new(8);
        private readonly List<AmdCommandBuffer> _buffers = [];

        public AmdDevice Device => device;

        public AmdCommandBuffer Add(ulong handle)
        {
            var buffer = new AmdCommandBuffer(this, handle);
            _buffers.Add(buffer);
            return buffer;
        }

        public void Remove(AmdCommandBuffer buffer)
        {
            if (_buffers.Remove(buffer))
                buffer.ReturnSegments();
        }

        /// <summary>A segment whose last use is done, else a new one; allocates only while the pool grows.</summary>
        public GpuMemory TakeSegment()
        {
            if (_free.TryPeek(out var top) && (top.Timeline == null || top.Timeline.IsCompleted(top.Sequence)
                                               || top.Timeline != device.Backend.Gpu.Engines?.Queues?.Compute?.Timeline))
                return _free.Pop().Block;
            return device.AllocateSystem(AmdBackend.SegmentBytes, $"vulkan command pool 0x{Handle:x}'s segment");
        }

        public void GiveBack(GpuMemory block, FenceTimeline timeline, uint sequence) => _free.Push((block, timeline, sequence));

        public void Reset()
        {
            foreach (AmdCommandBuffer buffer in _buffers)
                buffer.ReturnSegments();
        }

        public void Destroy()
        {
            Reset();
            _buffers.Clear();
            while (_free.TryPop(out var segment))
                device.Release(segment.Block);
        }
    }

    /// <summary>
    /// A command buffer recorded straight into PM4 (<see cref="Pm4Writer"/>), segment by segment of its pool's memory; each
    /// segment becomes one indirect buffer at submission. Binding a pipeline writes its registers; a dispatch writes the
    /// pending barrier flushes, all user SGPRs and <c>DISPATCH_DIRECT</c>; copies and fills are the CP's DMA. Nothing is
    /// allocated once its pool has its segments.
    /// </summary>
    internal sealed unsafe class AmdCommandBuffer(AmdCommandPool pool, ulong handle) : AmdObject(handle), IGpuCommandBuffer
    {
        private const int SegmentDwords = (int)(AmdBackend.SegmentBytes / 4);

        /// <summary>Room every command makes before writing: the largest (a pipeline's registers, user data, flushes, a dispatch) fits.</summary>
        private const int CommandRoom = 512;

        private readonly List<(GpuMemory Block, int Dwords)> _segments = new(4);
        private readonly AmdDescriptorSet[] _sets = new AmdDescriptorSet[32];
        private readonly uint[] _push = new uint[64];
        private readonly uint[] _userData = new uint[32];
        private GpuMemory _current;
        private int _position;
        private FlushBits _flush;
        private AmdComputePipeline _pipeline;
        private bool _pipelineWritten;
        private FenceTimeline _lastTimeline;
        private uint _lastSequence;

        public int SegmentCount => _segments.Count;

        public (ulong Address, uint Dwords) Segment(int i) => (_segments[i].Block.GpuAddress, (uint)_segments[i].Dwords);

        internal void Submitted(FenceTimeline timeline, uint sequence)
        {
            _lastTimeline = timeline;
            _lastSequence = sequence;
        }

        internal void ReturnSegments()
        {
            foreach ((GpuMemory block, int _) in _segments)
                pool.GiveBack(block, _lastTimeline, _lastSequence);
            _segments.Clear();
            _current = null;
            _position = 0;
        }

        public void Begin(VkCommandBufferBeginInfo* info)
        {
            ReturnSegments();
            _flush = FlushBits.None;
            _pipeline = null;
            _pipelineWritten = false;
            Array.Clear(_sets);
            Array.Clear(_push);
        }

        /// <summary>The pending barrier's flushes (<c>radv_EndCommandBuffer()</c>), and the last segment padded and closed.</summary>
        public void End()
        {
            if (_flush != FlushBits.None)
            {
                Pm4Writer w = Writer(CommandRoom);
                EmitFlush(ref w);
                _position = w.Position;
            }
            Close();
        }

        public void Reset(uint flags) => ReturnSegments();

        private Pm4Writer Writer(int room)
        {
            if (_current == null || SegmentDwords - _position < room + 8)
            {
                Close();
                _current = pool.TakeSegment();
                _position = 0;
            }
            return new Pm4Writer(new Span<uint>(_current.At(0, AmdBackend.SegmentBytes), SegmentDwords), _position);
        }

        /// <summary>The current segment padded to 8 dwords (the CP fetches an IB in 32-byte blocks) and listed for submission.</summary>
        private void Close()
        {
            if (_current == null)
                return;
            if (_position > 0)
            {
                var w = new Pm4Writer(new Span<uint>(_current.At(0, AmdBackend.SegmentBytes), SegmentDwords), _position);
                w.PadTo(8);
                _segments.Add((_current, w.Position));
            }
            else
                pool.GiveBack(_current, null, 0);
            _current = null;
            _position = 0;
        }

        private void EmitFlush(ref Pm4Writer w)
        {
            if ((_flush & FlushBits.CsPartialFlush) != 0)
                Check(w.EventWrite(VgtEvent.CsPartialFlush, Pm4.Mec.EVENT_WRITE.event_index_Values.cs_partial_flush));
            uint gcr = AmdBarriers.GcrCntl(_flush);
            if (gcr != 0)
                Check(w.AcquireMemory(gcr));
            _flush = FlushBits.None;
        }

        private static void Check(bool written)
        {
            if (!written)
                throw new InvalidOperationException("amd: a command did not fit the room it made");
        }

        public void BindPipeline(VkPipelineBindPoint bindPoint, IGpuObject pipeline)
        {
            if (bindPoint != VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_COMPUTE)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: graphics is GPU-Device-Plan R10's");
            var compute = (AmdComputePipeline)pipeline;
            if (compute != _pipeline)
            {
                _pipeline = compute;
                _pipelineWritten = false;
            }
        }

        public void BindDescriptorSets(VkPipelineBindPoint bindPoint, IGpuObject layout, uint firstSet, ReadOnlySpan<IGpuObject> sets, ReadOnlySpan<uint> dynamicOffsets)
        {
            if (bindPoint != VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_COMPUTE || dynamicOffsets.Length != 0)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: only compute sets without dynamic offsets");
            for (int i = 0; i < sets.Length; i++)
                _sets[firstSet + i] = (AmdDescriptorSet)sets[i];
        }

        public void PushConstants(IGpuObject layout, uint stages, uint offset, ReadOnlySpan<byte> values)
            => values.CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(_push.AsSpan())[(int)offset..]);

        /// <summary>
        /// <c>radv_CmdDispatch()</c>'s packets: the pending flushes, the pipeline's registers when newly bound, every user
        /// SGPR as the bundle's slots say (descriptor sets' 32-bit addresses, push-constant dwords, the grid size), then
        /// <c>DISPATCH_DIRECT</c> with the pipeline's initiator.
        /// </summary>
        public void Dispatch(uint x, uint y, uint z)
        {
            AmdComputePipeline pipeline = _pipeline ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: a dispatch without a compute pipeline");
            Pm4Writer w = Writer(CommandRoom + pipeline.Registers.Length);
            EmitFlush(ref w);
            if (!_pipelineWritten)
            {
                Check(w.Raw(pipeline.Registers));
                _pipelineWritten = true;
            }
            AmdShader shader = pipeline.Shader;
            Span<uint> user = _userData.AsSpan(0, pipeline.UserSgprs);
            // Indexed: an interface's enumerator would allocate per dispatch.
            for (int i = 0; i < shader.UserData.Count; i++)
            {
                UserDataSlot slot = shader.UserData[i];
                switch (slot.Kind)
                {
                    case UserDataKind.DescriptorSet:
                        AmdDescriptorSet set = _sets[slot.Argument]
                            ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, $"amd: a dispatch without descriptor set {slot.Argument}");
                        user[slot.FirstSgpr] = set.Address32;
                        break;
                    case UserDataKind.PushConstants:
                        _push.AsSpan((int)slot.Argument, slot.Count).CopyTo(user[slot.FirstSgpr..]);
                        break;
                    case UserDataKind.GridSize:
                        user[slot.FirstSgpr] = x;
                        user[slot.FirstSgpr + 1] = y;
                        user[slot.FirstSgpr + 2] = z;
                        break;
                }
            }
            if (user.Length > 0)
                Check(w.SetShRegisters(shader.UserDataOffset, user));
            Check(w.Dispatch(x, y, z, pipeline.Record.WorkInitiator));
            _position = w.Position;
        }

        public void PipelineBarrier(uint sourceStages, uint destinationStages, uint dependencyFlags, ReadOnlySpan<VkMemoryBarrier> memory,
            ReadOnlySpan<VkBufferMemoryBarrier> buffers, ReadOnlySpan<VkImageMemoryBarrier> images)
        {
            if (images.Length != 0)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: image barriers are R10's");
            FlushBits bits = FlushBits.None;
            bool coherent = pool.Device.Backend.BufferL2Coherent;
            foreach (VkMemoryBarrier b in memory)
                bits |= AmdBarriers.Source(sourceStages, b.srcAccessMask) | AmdBarriers.Destination(destinationStages, b.dstAccessMask, coherent);
            foreach (VkBufferMemoryBarrier b in buffers)
                bits |= AmdBarriers.Source(sourceStages, b.srcAccessMask) | AmdBarriers.Destination(destinationStages, b.dstAccessMask, coherent);
            if (AmdBarriers.WaitsForSource(destinationStages))
                bits |= AmdBarriers.StageFlush(sourceStages);
            _flush |= bits;
        }

        public void PipelineBarrier2(VkDependencyInfo* dependency)
        {
            if (dependency->imageMemoryBarrierCount != 0)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: image barriers are R10's");
            FlushBits bits = FlushBits.None;
            ulong sourceStages = 0, destinationStages = 0;
            bool coherent = pool.Device.Backend.BufferL2Coherent;
            for (uint i = 0; i < dependency->memoryBarrierCount; i++)
            {
                VkMemoryBarrier2* b = &dependency->pMemoryBarriers[i];
                sourceStages |= b->srcStageMask;
                destinationStages |= b->dstStageMask;
                bits |= AmdBarriers.Source(b->srcStageMask, b->srcAccessMask) | AmdBarriers.Destination(b->dstStageMask, b->dstAccessMask, coherent);
            }
            for (uint i = 0; i < dependency->bufferMemoryBarrierCount; i++)
            {
                VkBufferMemoryBarrier2* b = &dependency->pBufferMemoryBarriers[i];
                sourceStages |= b->srcStageMask;
                destinationStages |= b->dstStageMask;
                bits |= AmdBarriers.Source(b->srcStageMask, b->srcAccessMask) | AmdBarriers.Destination(b->dstStageMask, b->dstAccessMask, coherent);
            }
            if (AmdBarriers.WaitsForSource(destinationStages))
                bits |= AmdBarriers.StageFlush(sourceStages);
            _flush |= bits;
        }

        /// <summary>
        /// <c>radv_cp_dma_copy_memory()</c> for every size: CP DMA through L2, at most <see cref="Pm4Writer.MaxDmaBytes"/> a
        /// packet, the pending flushes first with <c>RAW_WAIT</c> (<c>radv_cp_dma_prepare()</c>). RADV copies more than 4 KiB
        /// with a compute shader of its own; the bundle has none (R3), and the CP's DMA needs no pipeline.
        /// </summary>
        public void CopyBuffer(IGpuObject source, IGpuObject destination, ReadOnlySpan<VkBufferCopy> regions)
        {
            var from = (AmdBuffer)source;
            var to = (AmdBuffer)destination;
            foreach (VkBufferCopy region in regions)
                Dma(to.Address + region.dstOffset, from.Address + region.srcOffset, region.size, fill: false);
        }

        public void FillBuffer(IGpuObject destination, ulong offset, ulong size, uint data)
        {
            var to = (AmdBuffer)destination;
            if (size == VkConstants.VK_WHOLE_SIZE)
                size = (to.Size - offset) & ~3UL;
            Dma(to.Address + offset, data, size, fill: true);
        }

        private void Dma(ulong destination, ulong source, ulong bytes, bool fill)
        {
            while (bytes > 0)
            {
                uint count = (uint)Math.Min(bytes, Pm4Writer.MaxDmaBytes);
                Pm4Writer w = Writer(CommandRoom);
                bool rawWait = _flush != FlushBits.None;
                EmitFlush(ref w);
                Check(w.DmaData(destination, source, count, fill, rawWait));
                _position = w.Position;
                destination += count;
                if (!fill)
                    source += count;
                bytes -= count;
            }
        }

        /// <summary><c>WRITE_DATA</c> of the data, write confirmed, at most 1,024 dwords a packet.</summary>
        public void UpdateBuffer(IGpuObject destination, ulong offset, ReadOnlySpan<byte> data)
        {
            var to = (AmdBuffer)destination;
            ReadOnlySpan<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(data);
            ulong address = to.Address + offset;
            while (words.Length > 0)
            {
                int count = Math.Min(words.Length, 1024);
                Pm4Writer w = Writer(CommandRoom + count);
                EmitFlush(ref w);
                Check(w.WriteData(address, words[..count]));
                _position = w.Position;
                words = words[count..];
                address += (ulong)count * 4;
            }
        }

        /// <summary><c>radv_CmdResetQueryPool()</c> for timestamps: every slot to <c>TIMESTAMP_NOT_READY</c>, all ones, by the CP's DMA.</summary>
        public void ResetQueryPool(IGpuObject pool, uint firstQuery, uint queryCount)
        {
            var p = (AmdQueryPool)pool;
            Dma(p.Block.GpuAddress + firstQuery * 8UL, uint.MaxValue, queryCount * 8UL, fill: true);
        }

        /// <summary><c>radv_write_timestamp()</c>: <c>COPY_DATA</c> of the clock at the top of the pipe, else a bottom-of-pipe <c>RELEASE_MEM</c>.</summary>
        public void WriteTimestamp(uint stage, IGpuObject pool, uint query)
        {
            var p = (AmdQueryPool)pool;
            ulong address = p.Block.GpuAddress + query * 8UL;
            Pm4Writer w = Writer(CommandRoom);
            EmitFlush(ref w);
            Check(stage == AmdBarriers.TopOfPipe ? w.TimestampTopOfPipe(address) : w.TimestampBottomOfPipe(address));
            _position = w.Position;
        }

        private static VulkanException Graphics() => new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: images and graphics are GPU-Device-Plan R10's");

        public void ClearColorImage(IGpuObject image, VkImageLayout layout, VkClearColorValue* color, ReadOnlySpan<VkImageSubresourceRange> ranges) => throw Graphics();
        public void CopyBufferToImage(IGpuObject source, IGpuObject destination, VkImageLayout layout, ReadOnlySpan<VkBufferImageCopy> regions) => throw Graphics();
        public void CopyImageToBuffer(IGpuObject source, VkImageLayout layout, IGpuObject destination, ReadOnlySpan<VkBufferImageCopy> regions) => throw Graphics();
        public void CopyImage(IGpuObject source, VkImageLayout sourceLayout, IGpuObject destination, VkImageLayout destinationLayout, ReadOnlySpan<VkImageCopy> regions) => throw Graphics();
        public void BeginRendering(VkRenderingInfo* info) => throw Graphics();
        public void EndRendering() => throw Graphics();
        public void SetViewports(uint first, ReadOnlySpan<VkViewport> viewports) => throw Graphics();
        public void SetScissors(uint first, ReadOnlySpan<VkRect2D> scissors) => throw Graphics();
        public void BindVertexBuffers(uint firstBinding, ReadOnlySpan<IGpuObject> buffers, ReadOnlySpan<ulong> offsets) => throw Graphics();
        public void BindIndexBuffer(IGpuObject buffer, ulong offset, VkIndexType type) => throw Graphics();
        public void Draw(uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance) => throw Graphics();
        public void DrawIndexed(uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance) => throw Graphics();
    }

    /// <summary>
    /// A fence: a sequence number on the compute queue's timeline, armed by the submission that signals it
    /// (<see cref="FenceTimeline"/>), or signalled by the host. Waiting allocates nothing; <see cref="WaitAsync"/> reuses one
    /// pooled awaitable per fence.
    /// </summary>
    internal sealed class AmdFence(AmdDevice device, ulong handle, bool signalled) : AmdObject(handle), IGpuFence, IValueTaskSource, IThreadPoolWorkItem
    {
        private const int Unsignalled = 0, Pending = 1, HostSignalled = 2;

        private int _state = signalled ? HostSignalled : Unsignalled;
        private FenceTimeline _timeline;
        private uint _sequence;
        private long _submitted;
        private ManualResetValueTaskSourceCore<bool> _waiter;
        private CancellationToken _cancel;
        private int _awaiting;

        internal void Arm(FenceTimeline timeline, uint sequence, long submitted)
        {
            _timeline = timeline;
            _sequence = sequence;
            _submitted = submitted;
            Volatile.Write(ref _state, Pending);
        }

        internal void Reset() => Volatile.Write(ref _state, Unsignalled);

        public GpuWait Status
        {
            get
            {
                if (device.Session.IsLost)
                    return GpuWait.Lost;
                return Volatile.Read(ref _state) switch
                {
                    HostSignalled => GpuWait.Signaled,
                    Pending => device.WaitFor(_timeline, _sequence, _submitted, 0) == GpuWait.Lost ? GpuWait.Lost
                        : _timeline.IsCompleted(_sequence) ? GpuWait.Signaled : GpuWait.Timeout,
                    _ => GpuWait.Timeout,
                };
            }
        }

        public bool IsPending => Volatile.Read(ref _state) == Pending && !_timeline.IsCompleted(_sequence);

        public GpuWait Wait(ulong timeoutNanoseconds)
        {
            if (Volatile.Read(ref _state) == Pending)
            {
                GpuWait result = device.WaitFor(_timeline, _sequence, _submitted, timeoutNanoseconds);
                if (result == GpuWait.Signaled)
                    device.Reclaim();
                return result;
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (true)
            {
                if (device.Session.IsLost)
                    return GpuWait.Lost;
                int state = Volatile.Read(ref _state);
                if (state == HostSignalled)
                    return GpuWait.Signaled;
                if (state == Pending)
                    return Wait(timeoutNanoseconds);
                if (timeoutNanoseconds != ulong.MaxValue && System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks * 100 >= (long)Math.Min(timeoutNanoseconds, long.MaxValue))
                    return GpuWait.Timeout;
                Thread.Sleep(1);
            }
        }

        public void Signal() => Volatile.Write(ref _state, HostSignalled);

        /// <summary>Completes on the thread pool once the fence signals; one wait at a time per fence is pooled, a second allocates.</summary>
        public ValueTask WaitAsync(CancellationToken cancellationToken = default)
        {
            GpuWait now = Status;
            if (now == GpuWait.Signaled)
                return default;
            if (now == GpuWait.Lost)
                return ValueTask.FromException(VulkanException.DeviceLost("amd: the device was lost"));
            if (Interlocked.Exchange(ref _awaiting, 1) != 0)
                return new ValueTask(Task.Run(() => Finish(Wait(ulong.MaxValue)), cancellationToken));
            _waiter.Reset();
            _cancel = cancellationToken;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            return new ValueTask(this, _waiter.Version);
        }

        private static void Finish(GpuWait result)
        {
            if (result != GpuWait.Signaled)
                throw VulkanException.DeviceLost("amd: the device was lost");
        }

        void IThreadPoolWorkItem.Execute()
        {
            GpuWait result;
            do
            {
                result = Wait(50_000_000);
            }
            while (result == GpuWait.Timeout && !_cancel.IsCancellationRequested);
            if (result == GpuWait.Signaled)
                _waiter.SetResult(true);
            else if (_cancel.IsCancellationRequested)
                _waiter.SetException(new OperationCanceledException(_cancel));
            else
                _waiter.SetException(VulkanException.DeviceLost("amd: the device was lost"));
        }

        void IValueTaskSource.GetResult(short token)
        {
            try
            {
                _waiter.GetResult(token);
            }
            finally
            {
                Volatile.Write(ref _awaiting, 0);
            }
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _waiter.GetStatus(token);

        void IValueTaskSource.OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _waiter.OnCompleted(continuation, state, token, flags);
    }
}

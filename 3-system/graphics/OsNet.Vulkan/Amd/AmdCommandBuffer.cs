using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// A command pool: the segments its command buffers record into, reused once their last submission is done, and the
    /// queue family they are for (the compute queue's packets or the graphics ring's).
    /// </summary>
    internal sealed class AmdCommandPool(AmdDevice device, ulong handle, bool graphics) : AmdObject(handle)
    {
        private readonly Stack<(GpuMemory Block, FenceTimeline Timeline, uint Sequence)> _free = new(8);
        private readonly List<AmdCommandBuffer> _buffers = [];

        public AmdDevice Device => device;

        /// <summary>Its command buffers run on the graphics ring (queue family <see cref="AmdAdapter.GraphicsFamily"/>).</summary>
        public bool Graphics => graphics;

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
            if (_free.TryPeek(out var top) && (top.Timeline == null || top.Timeline.IsCompleted(top.Sequence) || !device.Backend.IsCurrent(top.Timeline)))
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
    /// segment becomes one indirect buffer at submission. Compute as R9 records it; on the graphics ring also rendering,
    /// as RADV records it for GFX11: a pipeline's static registers when bound, at each draw the pending flushes, the
    /// registers the draw's state decides (<see cref="AmdRenderState"/>), the vertex-buffer table, the user SGPRs and the
    /// draw packet. Nothing is allocated once its pool has its segments.
    /// </summary>
    internal sealed unsafe class AmdCommandBuffer(AmdCommandPool pool, ulong handle) : AmdObject(handle), IGpuCommandBuffer
    {
        private const int SegmentDwords = (int)(AmdBackend.SegmentBytes / 4);

        /// <summary>Room every command makes before writing: the largest (registers, user data, flushes, a draw) fits.</summary>
        private const int CommandRoom = 512;

        /// <summary><c>V_028A7C_VGT_INDEX_16</c>, <c>_32</c>: <c>VGT_INDEX_TYPE</c>'s values; no index type written yet.</summary>
        private const uint IndexType16 = 0, IndexType32 = 1, NoIndexType = uint.MaxValue;

        private readonly List<(GpuMemory Block, int Dwords)> _segments = new(4);
        private readonly AmdDescriptorSet[] _sets = new AmdDescriptorSet[32];
        private readonly AmdDescriptorSet[] _graphicsSets = new AmdDescriptorSet[32];
        private readonly uint[] _push = new uint[64];
        private readonly uint[] _userData = new uint[32];
        private readonly (AmdBuffer Buffer, ulong Offset)[] _vertexBuffers = new (AmdBuffer, ulong)[32];
        private GpuMemory _current;
        private int _position;
        private FlushBits _flush;
        private AmdComputePipeline _pipeline;
        private bool _pipelineWritten;
        private AmdGraphicsPipeline _graphics;
        private bool _graphicsWritten, _runtimeDirty, _rendering;
        private FrameState _frame;
        private AmdBuffer _indexBuffer;
        private ulong _indexOffset;
        private uint _indexType, _indexTypeWritten = NoIndexType;
        private bool _indexBufferDirty;
        private FenceTimeline _lastTimeline;
        private uint _lastSequence;

        private bool OnGraphics => pool.Graphics;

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
            _graphics = null;
            _graphicsWritten = _runtimeDirty = _rendering = false;
            _frame = default;
            _indexBuffer = null;
            _indexTypeWritten = NoIndexType;
            _indexBufferDirty = false;
            Array.Clear(_sets);
            Array.Clear(_graphicsSets);
            Array.Clear(_push);
            Array.Clear(_vertexBuffers);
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
                // A new segment is another indirect buffer: whatever the previous one wrote stays in the registers.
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
            if (_flush != FlushBits.None)
                Check(AmdBarriers.Emit(ref w, _flush, OnGraphics));
            _flush = FlushBits.None;
        }

        private static void Check(bool written)
        {
            if (!written)
                throw new InvalidOperationException("amd: a command did not fit the room it made");
        }

        public void BindPipeline(VkPipelineBindPoint bindPoint, IGpuObject pipeline)
        {
            if (bindPoint == VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_GRAPHICS)
            {
                var graphics = (AmdGraphicsPipeline)pipeline;
                if (graphics != _graphics)
                {
                    _graphics = graphics;
                    _graphicsWritten = false;
                    _runtimeDirty = true;
                }
                return;
            }
            var compute = (AmdComputePipeline)pipeline;
            if (compute != _pipeline)
            {
                _pipeline = compute;
                _pipelineWritten = false;
            }
        }

        public void BindDescriptorSets(VkPipelineBindPoint bindPoint, IGpuObject layout, uint firstSet, ReadOnlySpan<IGpuObject> sets, ReadOnlySpan<uint> dynamicOffsets)
        {
            if (dynamicOffsets.Length != 0)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: dynamic offsets (not in the census)");
            AmdDescriptorSet[] bound = bindPoint == VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_GRAPHICS ? _graphicsSets : _sets;
            for (int i = 0; i < sets.Length; i++)
                bound[firstSet + i] = (AmdDescriptorSet)sets[i];
        }

        public void PushConstants(IGpuObject layout, uint stages, uint offset, ReadOnlySpan<byte> values)
            => values.CopyTo(MemoryMarshal.AsBytes(_push.AsSpan())[(int)offset..]);

        /// <summary>
        /// <c>radv_CmdDispatch()</c>'s packets: the pending flushes, the pipeline's registers when newly bound, every user
        /// SGPR as the bundle's slots say (descriptor sets' 32-bit addresses, push-constant dwords, the grid size), then
        /// <c>DISPATCH_DIRECT</c> with the pipeline's initiator; on either queue, since the graphics ring's state holds the
        /// compute state too.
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
                        user[slot.FirstSgpr] = Set(_sets, slot.Argument).Address32;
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

        private static AmdDescriptorSet Set(AmdDescriptorSet[] sets, uint index)
            => sets[index] ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, $"amd: work without descriptor set {index}");

        // ---- barriers ----

        public void PipelineBarrier(uint sourceStages, uint destinationStages, uint dependencyFlags, ReadOnlySpan<VkMemoryBarrier> memory,
            ReadOnlySpan<VkBufferMemoryBarrier> buffers, ReadOnlySpan<VkImageMemoryBarrier> images)
        {
            FlushBits bits = FlushBits.None;
            bool coherent = pool.Device.Backend.BufferL2Coherent;
            foreach (VkMemoryBarrier b in memory)
                bits |= AmdBarriers.Source(sourceStages, b.srcAccessMask) | AmdBarriers.Destination(destinationStages, b.dstAccessMask, coherent);
            foreach (VkBufferMemoryBarrier b in buffers)
                bits |= AmdBarriers.Source(sourceStages, b.srcAccessMask) | AmdBarriers.Destination(destinationStages, b.dstAccessMask, coherent);
            foreach (VkImageMemoryBarrier b in images)
            {
                AmdImage image = pool.Device.Find<AmdImage>(b.image);
                bits |= AmdBarriers.Source(sourceStages, b.srcAccessMask, image) | AmdBarriers.Destination(destinationStages, b.dstAccessMask, coherent, image);
            }
            if (AmdBarriers.WaitsForSource(destinationStages))
                bits |= AmdBarriers.StageFlush(sourceStages);
            _flush |= bits;
        }

        /// <summary>
        /// Synchronization2's barrier, each with its own stages (<c>radv_CmdPipelineBarrier2()</c>). An image's layout
        /// transition is its flushes alone: the backend's images carry no metadata to decompress or initialise.
        /// </summary>
        public void PipelineBarrier2(VkDependencyInfo* dependency)
        {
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
            for (uint i = 0; i < dependency->imageMemoryBarrierCount; i++)
            {
                VkImageMemoryBarrier2* b = &dependency->pImageMemoryBarriers[i];
                AmdImage image = pool.Device.Find<AmdImage>(b->image);
                sourceStages |= b->srcStageMask;
                destinationStages |= b->dstStageMask;
                bits |= AmdBarriers.Source(b->srcStageMask, b->srcAccessMask, image) | AmdBarriers.Destination(b->dstStageMask, b->dstAccessMask, coherent, image);
            }
            if (AmdBarriers.WaitsForSource(destinationStages))
                bits |= AmdBarriers.StageFlush(sourceStages);
            _flush |= bits;
        }

        // ---- copies and fills ----

        /// <summary>
        /// <c>radv_cp_dma_copy_memory()</c> for every size: CP DMA through L2, at most <see cref="Pm4Writer.MaxDmaBytes"/> a
        /// packet, the pending flushes first with <c>RAW_WAIT</c> (<c>radv_cp_dma_prepare()</c>), the last packet synchronised
        /// on the graphics ring. RADV copies more than 4 KiB with a compute shader of its own; the bundle has none (R3), and
        /// the CP's DMA needs no pipeline.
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
                Check(w.DmaData(destination, source, count, fill, rawWait, sync: OnGraphics && count == bytes));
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
            ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(data);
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

        /// <summary>
        /// A buffer's rows into a linear image's, one CP DMA per row (one for all when the rows are as long as the image's
        /// pitch): the backend lays out every image that is copied linearly (<see cref="AmdImage"/>).
        /// </summary>
        public void CopyBufferToImage(IGpuObject source, IGpuObject destination, VkImageLayout layout, ReadOnlySpan<VkBufferImageCopy> regions)
        {
            var from = (AmdBuffer)source;
            var to = (AmdImage)destination;
            foreach (VkBufferImageCopy region in regions)
                CopyRows(to, from, region, toImage: true);
        }

        public void CopyImageToBuffer(IGpuObject source, VkImageLayout layout, IGpuObject destination, ReadOnlySpan<VkBufferImageCopy> regions)
        {
            var from = (AmdImage)source;
            var to = (AmdBuffer)destination;
            foreach (VkBufferImageCopy region in regions)
                CopyRows(from, to, region, toImage: false);
        }

        private void CopyRows(AmdImage image, AmdBuffer buffer, in VkBufferImageCopy region, bool toImage)
        {
            if (!image.Layout.IsLinear)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: a copy of a tiled image (Tech-Debt S124)");
            ulong bpe = image.Layout.BytesPerElement;
            ulong rowBytes = region.imageExtent.width * bpe;
            ulong bufferRow = (region.bufferRowLength == 0 ? region.imageExtent.width : region.bufferRowLength) * bpe;
            ulong bufferSlice = (region.bufferImageHeight == 0 ? region.imageExtent.height : region.bufferImageHeight) * bufferRow;
            uint layers = region.imageSubresource.layerCount == VkConstants.VK_REMAINING_ARRAY_LAYERS
                ? image.Layers - region.imageSubresource.baseArrayLayer : region.imageSubresource.layerCount;
            for (uint layer = 0; layer < layers; layer++)
            {
                ulong imageStart = image.Address + image.Layout.SliceBytes * (region.imageSubresource.baseArrayLayer + layer)
                                   + (ulong)region.imageOffset.y * image.RowPitch + (ulong)region.imageOffset.x * bpe;
                ulong bufferStart = buffer.Address + region.bufferOffset + bufferSlice * layer;
                if (bufferRow == image.RowPitch && rowBytes == image.RowPitch)
                {
                    ulong bytes = rowBytes * region.imageExtent.height;
                    Dma(toImage ? imageStart : bufferStart, toImage ? bufferStart : imageStart, bytes, fill: false);
                    continue;
                }
                for (uint y = 0; y < region.imageExtent.height; y++)
                {
                    ulong imageRow = imageStart + y * image.RowPitch, bufferRowStart = bufferStart + y * bufferRow;
                    Dma(toImage ? imageRow : bufferRowStart, toImage ? bufferRowStart : imageRow, rowBytes, fill: false);
                }
            }
        }

        public void CopyImage(IGpuObject source, VkImageLayout sourceLayout, IGpuObject destination, VkImageLayout destinationLayout, ReadOnlySpan<VkImageCopy> regions)
            => throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: image-to-image copies (not in the census)");

        /// <summary>A clear of whole layers: the clear value's texel repeated over their memory by the CP's DMA (see <see cref="Fill(AmdImage, uint, uint, uint)"/>).</summary>
        public void ClearColorImage(IGpuObject image, VkImageLayout layout, VkClearColorValue* color, ReadOnlySpan<VkImageSubresourceRange> ranges)
        {
            var i = (AmdImage)image;
            uint texel = Texel(i.Format, color);
            foreach (VkImageSubresourceRange range in ranges)
            {
                uint count = range.layerCount == VkConstants.VK_REMAINING_ARRAY_LAYERS ? i.Layers - range.baseArrayLayer : range.layerCount;
                Fill(i, range.baseArrayLayer, count, texel);
            }
        }

        /// <summary>
        /// Whole layers of an uncompressed 32-bit image set to <paramref name="texel"/>: every 32-bit word of their slices,
        /// whatever the swizzle mode, since each texel is one word. RADV clears by drawing or through DCC/HTILE's fast clear;
        /// the backend's images have neither, and a fill needs no pipeline.
        /// </summary>
        private void Fill(AmdImage image, uint baseLayer, uint layers, uint texel)
        {
            if (image.Layout.BytesPerElement != 4)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: a clear of a {image.Layout.BytesPerElement}-byte format (Tech-Debt S124)");
            Dma(image.Address + image.Layout.SliceBytes * baseLayer, texel, image.Layout.SliceBytes * layers, fill: true);
        }

        /// <summary>A colour as the format's 32-bit texel: unorm channels rounded to 8 bits, in the format's byte order.</summary>
        private static uint Texel(ImageFormat format, VkClearColorValue* color)
        {
            static uint Unorm8(float v) => (uint)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);
            uint r = Unorm8(color->float32[0]), g = Unorm8(color->float32[1]), b = Unorm8(color->float32[2]), a = Unorm8(color->float32[3]);
            return format.VkFormat switch
            {
                ImageFormats.VkFormatB8G8R8A8Unorm => b | g << 8 | r << 16 | a << 24,
                ImageFormats.VkFormatR8G8B8A8Unorm => r | g << 8 | b << 16 | a << 24,
                _ => throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: a clear of format {format.VkFormat}"),
            };
        }

        // ---- rendering ----

        /// <summary>
        /// <c>radv_CmdBeginRendering()</c> for the census's rendering: one colour attachment, at most a depth one. The render
        /// area and attachments go into the draw's state (the framebuffer and window-scissor registers are written at the next
        /// draw); a <c>CLEAR</c> load fills the attachment, which must then cover the whole image.
        /// </summary>
        public void BeginRendering(VkRenderingInfo* info)
        {
            if (!OnGraphics)
                throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: rendering on the compute queue");
            if (info->colorAttachmentCount > 1 || info->pStencilAttachment != null && info->pStencilAttachment->imageView != 0 || info->viewMask != 0)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: rendering beyond one colour and a depth attachment (not in the census)");
            _frame.Color = info->colorAttachmentCount == 1 && info->pColorAttachments[0].imageView != 0
                ? pool.Device.Find<AmdImageView>(info->pColorAttachments[0].imageView) : null;
            _frame.Depth = info->pDepthAttachment != null && info->pDepthAttachment->imageView != 0 ? pool.Device.Find<AmdImageView>(info->pDepthAttachment->imageView) : null;
            _frame.Area = info->renderArea;
            _rendering = true;
            _runtimeDirty = true;
            if (_frame.Color != null && info->pColorAttachments[0].loadOp == VkAttachmentLoadOp.VK_ATTACHMENT_LOAD_OP_CLEAR)
            {
                VkClearValue clear = info->pColorAttachments[0].clearValue;
                Clear(_frame.Color, Texel(_frame.Color.Image.Format, &clear.color));
            }
            if (_frame.Depth != null && info->pDepthAttachment->loadOp == VkAttachmentLoadOp.VK_ATTACHMENT_LOAD_OP_CLEAR)
                Clear(_frame.Depth, BitConverter.SingleToUInt32Bits(info->pDepthAttachment->clearValue.depthStencil.depth));
        }

        private void Clear(AmdImageView view, uint texel)
        {
            AmdImage image = view.Image;
            if (_frame.Area.offset.x != 0 || _frame.Area.offset.y != 0 || _frame.Area.extent.width != image.Width || _frame.Area.extent.height != image.Height)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: a clear of part of an attachment (Tech-Debt S124)");
            Fill(image, view.BaseLayer, view.LayerCount, texel);
        }

        public void EndRendering()
        {
            _rendering = false;
            _frame.Color = _frame.Depth = null;
        }

        public void SetViewports(uint first, ReadOnlySpan<VkViewport> viewports)
        {
            if (first != 0 || viewports.Length != 1)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: one viewport (the census's)");
            _frame.Viewport = viewports[0];
            _runtimeDirty = true;
        }

        public void SetScissors(uint first, ReadOnlySpan<VkRect2D> scissors)
        {
            if (first != 0 || scissors.Length != 1)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: one scissor (the census's)");
            _frame.Scissor = scissors[0];
            _runtimeDirty = true;
        }

        public void BindVertexBuffers(uint firstBinding, ReadOnlySpan<IGpuObject> buffers, ReadOnlySpan<ulong> offsets)
        {
            for (int i = 0; i < buffers.Length; i++)
                _vertexBuffers[firstBinding + i] = ((AmdBuffer)buffers[i], offsets[i]);
        }

        public void BindIndexBuffer(IGpuObject buffer, ulong offset, VkIndexType type)
        {
            _indexBuffer = (AmdBuffer)buffer;
            _indexOffset = offset;
            _indexType = type switch
            {
                VkIndexType.VK_INDEX_TYPE_UINT16 => IndexType16,
                VkIndexType.VK_INDEX_TYPE_UINT32 => IndexType32,
                _ => throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: index type {type}"),
            };
            _indexBufferDirty = true;
        }

        /// <summary><c>radv_cs_emit_draw_packet()</c>: the draw's state, then <c>DRAW_INDEX_AUTO</c> with the pipeline's initiator (auto index).</summary>
        public void Draw(uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance)
        {
            Pm4Writer w = DrawState(firstVertex, firstInstance, instanceCount);
            Check(w.Packet(Pm4.Opcode.DRAW_INDEX_AUTO, [vertexCount, _graphics.Record.WorkInitiator]));
            _position = w.Position;
        }

        /// <summary>
        /// <c>radv_CmdDrawIndexed()</c>: <c>VGT_INDEX_TYPE</c> when it changed (<c>SET_UCONFIG_REG_INDEX</c>, index 2), the index
        /// buffer (<c>radv_emit_index_buffer()</c>), then <c>DRAW_INDEX_2</c> from the first index, with the indices left
        /// past it, the initiator's source select DMA (<c>radv_cs_emit_draw_indexed_packet()</c>).
        /// </summary>
        public void DrawIndexed(uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance)
        {
            AmdBuffer indices = _indexBuffer ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: an indexed draw without an index buffer");
            Pm4Writer w = DrawState((uint)vertexOffset, firstInstance, instanceCount);
            uint indexBytes = _indexType == IndexType16 ? 2u : 4u;
            uint maxIndices = (uint)((indices.Size - _indexOffset) / indexBytes);
            ulong indexBase = indices.Address + _indexOffset;
            if (_indexType != _indexTypeWritten)
            {
                Check(w.SetUconfigRegisterIndex(pool.Device.Backend.VgtIndexTypeOffset, 2, _indexType));
                _indexTypeWritten = _indexType;
            }
            if (_indexBufferDirty)
            {
                Check(w.Packet(Pm4.Opcode.INDEX_BASE, [(uint)indexBase, (uint)(indexBase >> 32)]));
                Check(w.Packet(Pm4.Opcode.INDEX_BUFFER_SIZE, [maxIndices]));
                _indexBufferDirty = false;
            }
            uint remaining = Math.Max(maxIndices, firstIndex) - firstIndex;
            ulong from = indexBase + (ulong)firstIndex * indexBytes;
            uint initiator = _graphics.Record.WorkInitiator & ~GcRegisters.VGT_DRAW_INITIATOR__SOURCE_SELECT_MASK;
            Check(w.Packet(Pm4.Opcode.DRAW_INDEX_2, [remaining, (uint)from, (uint)(from >> 32), indexCount, initiator]));
            _position = w.Position;
        }

        /// <summary>
        /// What every draw writes before its packet, in RADV's order (<c>radv_before_draw()</c>): the pending flushes, the
        /// pipeline's registers when newly bound, the draw-time registers when their state changed, the vertex-buffer table
        /// (in the command stream, where the shader's SMEM loads read it through the 32-bit window), the user SGPRs of both
        /// shaders, <c>NUM_INSTANCES</c>.
        /// </summary>
        private Pm4Writer DrawState(uint baseVertex, uint startInstance, uint instances)
        {
            AmdGraphicsPipeline p = _graphics ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: a draw without a graphics pipeline");
            if (!_rendering)
                throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: a draw outside vkCmdBeginRendering");
            Pm4Writer w = Writer(CommandRoom + p.Registers.Length + 3 * p.Runtime.Length + 4 * p.VertexBindings.Length);
            EmitFlush(ref w);
            if (!_graphicsWritten)
            {
                Check(w.Raw(p.Registers));
                _graphicsWritten = true;
            }
            if (_runtimeDirty)
            {
                foreach (RuntimeEntry r in p.Runtime)
                {
                    uint value = AmdRenderState.Value(r.Kind, _frame);
                    Check(r.Space switch
                    {
                        RegisterSpace.Sh => w.SetShRegister(r.Offset, value),
                        RegisterSpace.Context => w.SetContextRegister(r.Offset, value),
                        _ => w.SetUconfigRegister(r.Offset, value),
                    });
                }
                _runtimeDirty = false;
            }
            uint table = 0;
            if (p.VertexBindings.Length != 0)
            {
                int at = w.Embed(BufferDescriptor.Dwords * p.VertexBindings.Length);
                Check(at >= 0);
                Span<uint> words = new Span<uint>(_current.At(0, AmdBackend.SegmentBytes), SegmentDwords).Slice(at, BufferDescriptor.Dwords * p.VertexBindings.Length);
                for (int i = 0; i < p.VertexBindings.Length; i++)
                {
                    (uint binding, uint stride) = p.VertexBindings[i];
                    (AmdBuffer buffer, ulong offset) = _vertexBuffers[binding];
                    if (buffer == null)
                        throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, $"amd: a draw without vertex buffer {binding}");
                    BufferDescriptor.Vertex(words.Slice(i * BufferDescriptor.Dwords, BufferDescriptor.Dwords), buffer.Address + offset, buffer.Size - offset, stride);
                }
                table = _current.Address32 + (uint)at * 4;
            }
            UserData(ref w, p.VertexShader, table, baseVertex, startInstance);
            UserData(ref w, p.PixelShader, table, baseVertex, startInstance);
            Check(w.Packet(Pm4.Opcode.NUM_INSTANCES, [instances]));
            return w;
        }

        /// <summary>A graphics shader's user SGPRs as the bundle's slots say, in one <c>SET_SH_REG</c>.</summary>
        private void UserData(ref Pm4Writer w, AmdShader shader, uint vertexTable, uint baseVertex, uint startInstance)
        {
            int count = 0;
            for (int i = 0; i < shader.UserData.Count; i++)
                count = Math.Max(count, shader.UserData[i].FirstSgpr + shader.UserData[i].Count);
            if (count == 0)
                return;
            Span<uint> user = _userData.AsSpan(0, count);
            ulong rings = pool.Device.Backend.RingTableAddress;
            for (int i = 0; i < shader.UserData.Count; i++)
            {
                UserDataSlot slot = shader.UserData[i];
                switch (slot.Kind)
                {
                    case UserDataKind.DescriptorSet:
                        user[slot.FirstSgpr] = Set(_graphicsSets, slot.Argument).Address32;
                        break;
                    case UserDataKind.PushConstants:
                        _push.AsSpan((int)slot.Argument, slot.Count).CopyTo(user[slot.FirstSgpr..]);
                        break;
                    case UserDataKind.RingTableAddress:
                        user[slot.FirstSgpr] = (uint)rings;
                        user[slot.FirstSgpr + 1] = (uint)(rings >> 32);
                        break;
                    case UserDataKind.VertexBufferTable:
                        user[slot.FirstSgpr] = vertexTable;
                        break;
                    case UserDataKind.BaseVertex:
                        user[slot.FirstSgpr] = baseVertex;
                        break;
                    case UserDataKind.StartInstance:
                        user[slot.FirstSgpr] = startInstance;
                        break;
                    case UserDataKind.DrawId:
                        user[slot.FirstSgpr] = 0;
                        break;
                    case UserDataKind.Constant:
                        user[slot.FirstSgpr] = slot.Argument;
                        break;
                }
            }
            Check(w.SetShRegisters(shader.UserDataOffset, user));
        }

        // ---- queries ----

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
    }
}

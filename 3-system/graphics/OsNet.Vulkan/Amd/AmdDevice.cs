using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Drivers.Hardware;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// A logical device on the AMD backend. It owns every block of GPU memory made through it, and gives a block back only
    /// once no submission that may use it is still running (<see cref="Release"/>): the GPU never reaches memory that was
    /// reused (GPU-Plan.md §4.4).
    /// </summary>
    internal sealed unsafe partial class AmdDevice : AmdObject, IGpuDevice
    {
        private readonly Lock _lock = new Lock();
        private readonly HashSet<GpuMemory> _owned = [];
        private readonly List<(GpuMemory Block, FenceTimeline Timeline, uint Sequence)> _pending = new(16);
        private FenceTimeline _lastTimeline;
        private uint _lastSequence;
        private int _torn;

        public AmdDevice(AmdSession session, ulong handle) : base(handle)
        {
            Session = session;
            Backend = session.Backend;
        }

        public AmdSession Session { get; }
        public AmdBackend Backend { get; }

        /// <summary>Blocks the device holds, freed or not yet reclaimed.</summary>
        public int OwnedBlocks
        {
            get
            {
                lock (_lock)
                    return _owned.Count + _pending.Count;
            }
        }

        internal void ThrowIfLost()
        {
            if (Session.IsLost)
                throw VulkanException.DeviceLost("amd: " + Session.LostReason);
        }

        internal T Find<T>(ulong handle) where T : class, IGpuObject
            => Session.Objects.Find(handle) as T ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, $"amd: no {typeof(T).Name} 0x{handle:x}");

        // ---- memory ownership ----

        /// <summary>A block of the pinned block, owned by the device until <see cref="Release"/>d.</summary>
        internal GpuMemory AllocateSystem(ulong bytes, string owner)
        {
            GpuMemory block;
            try
            {
                block = Backend.SystemMemory.Allocate(bytes, owner);
            }
            catch (OutOfMemoryException e)
            {
                Reclaim();
                throw new VulkanException(VkResult.VK_ERROR_OUT_OF_DEVICE_MEMORY, "amd: " + e.Message);
            }
            lock (_lock)
                _owned.Add(block);
            return block;
        }

        internal GpuMemory AllocateCarveOut(ulong bytes, string owner)
        {
            GpuMemory block;
            try
            {
                block = Backend.CarveOut.Allocate(bytes, PageTableEntry.PageSize, owner);
            }
            catch (OutOfMemoryException e)
            {
                Reclaim();
                throw new VulkanException(VkResult.VK_ERROR_OUT_OF_DEVICE_MEMORY, "amd: " + e.Message);
            }
            lock (_lock)
                _owned.Add(block);
            return block;
        }

        /// <summary>
        /// Gives <paramref name="block"/> back: at once when nothing this device submitted can still be running, else once
        /// the last submission is done (checked at the next submission, wait or free).
        /// </summary>
        internal void Release(GpuMemory block)
        {
            lock (_lock)
            {
                if (!_owned.Remove(block))
                    return;
                if (IsDone(_lastTimeline, _lastSequence))
                    block.Dispose();
                else
                    _pending.Add((block, _lastTimeline, _lastSequence));
            }
        }

        /// <summary>Gives back the blocks whose last submission is done; allocates nothing.</summary>
        internal void Reclaim()
        {
            lock (_lock)
            {
                for (int i = _pending.Count - 1; i >= 0; i--)
                {
                    if (IsDone(_pending[i].Timeline, _pending[i].Sequence))
                    {
                        _pending[i].Block.Dispose();
                        _pending.RemoveAt(i);
                    }
                }
            }
        }

        /// <summary>Done when it completed, or when its queue is gone (a reset of the graphics core ended all its work).</summary>
        private bool IsDone(FenceTimeline timeline, uint sequence)
            => timeline == null || timeline != Backend.Gpu.Engines?.Queues?.Compute?.Timeline || timeline.IsCompleted(sequence);

        internal void Submitted(FenceTimeline timeline, uint sequence)
        {
            lock (_lock)
            {
                _lastTimeline = timeline;
                _lastSequence = sequence;
            }
        }

        internal (FenceTimeline Timeline, uint Sequence) Last
        {
            get
            {
                lock (_lock)
                    return (_lastTimeline, _lastSequence);
            }
        }

        /// <summary>
        /// Waits for <paramref name="sequence"/> on <paramref name="timeline"/> up to <paramref name="timeoutNanoseconds"/>
        /// (<see cref="ulong.MaxValue"/>: no limit), in short steps so a lost session wakes it; a submission older than the
        /// hang timeout (<paramref name="submitted"/>, a <see cref="Stopwatch"/> timestamp) resets the queue and is lost.
        /// </summary>
        internal GpuWait WaitFor(FenceTimeline timeline, uint sequence, long submitted, ulong timeoutNanoseconds)
        {
            long started = Stopwatch.GetTimestamp();
            TimeSpan limit = timeoutNanoseconds == ulong.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromTicks((long)Math.Min(timeoutNanoseconds / 100, (ulong)TimeSpan.MaxValue.Ticks));
            TimeSpan hang = Backend.Options.HangTimeout, step = TimeSpan.FromMilliseconds(50);
            while (true)
            {
                if (timeline != Backend.Gpu.Engines?.Queues?.Compute?.Timeline)
                    return GpuWait.Lost;
                FenceResult result = timeline.Wait(sequence, TimeSpan.Zero, FenceWaitMode.Poll);
                if (result == FenceResult.Signaled)
                    return GpuWait.Signaled;
                if (result == FenceResult.Faulted)
                {
                    Session.Lose("its work was cut short by a queue reset");
                    return GpuWait.Lost;
                }
                if (Session.IsLost)
                    return GpuWait.Lost;
                TimeSpan waited = Stopwatch.GetElapsedTime(started);
                if (waited >= limit)
                    return GpuWait.Timeout;
                if (Stopwatch.GetElapsedTime(submitted) >= hang)
                {
                    Backend.Recover($"a submission ran {hang.TotalSeconds:F0} s without its fence");
                    return GpuWait.Lost;
                }
                TimeSpan left = limit - waited;
                timeline.Wait(sequence, left < step ? left : step, Backend.Options.WaitMode);
            }
        }

        // ---- the interface ----

        public IGpuQueue OpenQueue(uint family, uint index, uint flags, ulong handle) => new AmdQueue(this, handle);

        public IGpuMemory AllocateMemory(VkMemoryAllocateInfo* info, bool hostVisible, ulong handle)
        {
            ThrowIfLost();
            ulong size = info->allocationSize;
            string owner = $"vulkan memory 0x{handle:x}";
            GpuMemory block = info->memoryTypeIndex == AmdAdapter.DeviceLocalType ? AllocateCarveOut(size, owner) : AllocateSystem(size, owner);
            return new AmdMemory(handle, block, size);
        }

        public IGpuObject CreateBuffer(VkBufferCreateInfo* info, ulong handle) => new AmdBuffer(handle, info->size);

        /// <summary>RADV's: 16-byte alignment, the size rounded up to it, either memory type.</summary>
        public void GetBufferMemoryRequirements(IGpuObject buffer, VkMemoryRequirements* requirements)
            => *requirements = new VkMemoryRequirements { size = (((AmdBuffer)buffer).Size + 15) & ~15UL, alignment = 16, memoryTypeBits = 0b11 };

        public void BindBufferMemory(IGpuObject buffer, IGpuMemory memory, ulong offset)
        {
            var b = (AmdBuffer)buffer;
            b.Memory = (AmdMemory)memory;
            b.Offset = offset;
        }

        private static VulkanException ImagesAreR10() => new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: images are GPU-Device-Plan R10's");

        public IGpuObject CreateImage(VkImageCreateInfo* info, ulong handle) => throw ImagesAreR10();
        public void GetImageMemoryRequirements(IGpuObject image, VkMemoryRequirements* requirements) => throw ImagesAreR10();
        public void BindImageMemory(IGpuObject image, IGpuMemory memory, ulong offset) => throw ImagesAreR10();
        public void GetImageSubresourceLayout(IGpuObject image, VkImageSubresource* subresource, VkSubresourceLayout* layout) => throw ImagesAreR10();
        public IGpuObject CreateImageView(VkImageViewCreateInfo* info, ulong handle) => throw ImagesAreR10();

        public IGpuObject CreateSampler(VkSamplerCreateInfo* info, ulong handle) => new AmdSampler(handle, new SamplerDescription
        {
            Flags = info->flags,
            MagFilter = (uint)info->magFilter,
            MinFilter = (uint)info->minFilter,
            MipmapMode = (uint)info->mipmapMode,
            AddressModeU = (uint)info->addressModeU,
            AddressModeV = (uint)info->addressModeV,
            AddressModeW = (uint)info->addressModeW,
            MipLodBias = info->mipLodBias,
            AnisotropyEnable = info->anisotropyEnable != 0,
            MaxAnisotropy = info->maxAnisotropy,
            CompareEnable = info->compareEnable != 0,
            CompareOp = (uint)info->compareOp,
            MinLod = info->minLod,
            MaxLod = info->maxLod,
            BorderColor = (uint)info->borderColor,
            UnnormalizedCoordinates = info->unnormalizedCoordinates != 0,
        });

        /// <summary>
        /// A set layout the bundle has a pipeline with: its memory layout is RADV's (GPU-Pipeline-Format.md §5.3), which
        /// only the bundle knows, so a layout no compiled pipeline uses is refused here, naming Tech-Debt S105.
        /// </summary>
        public IGpuObject CreateDescriptorSetLayout(VkDescriptorSetLayoutCreateInfo* info, ulong handle)
        {
            var bindings = new DescriptorBindingDescription[info->bindingCount];
            for (uint i = 0; i < info->bindingCount; i++)
            {
                VkDescriptorSetLayoutBinding* b = &info->pBindings[i];
                var samplers = new List<SamplerDescription>();
                if (b->pImmutableSamplers != null)
                {
                    for (uint s = 0; s < b->descriptorCount; s++)
                        samplers.Add(Find<AmdSampler>(b->pImmutableSamplers[s]).Description);
                }
                bindings[i] = new DescriptorBindingDescription
                {
                    Binding = b->binding,
                    Type = (uint)b->descriptorType,
                    Count = b->descriptorCount,
                    Stages = b->stageFlags,
                    ImmutableSamplers = samplers,
                };
            }
            var description = new DescriptorSetLayoutDescription { Flags = info->flags, Bindings = bindings };
            DescriptorSetLayout layout = Backend.SetLayout(description)
                ?? throw Refused(
                    "amd: no pipeline in the bundle uses this descriptor set layout, so its memory layout is unknown (Tech-Debt S105: only the pipelines compiled at build time run)");
            return new AmdSetLayout(handle, description, layout);
        }

        /// <summary>One block for the pool's sets: every descriptor at 64 bytes (a combined image sampler's, the largest) and each set's alignment.</summary>
        public IGpuObject CreateDescriptorPool(VkDescriptorPoolCreateInfo* info, ulong handle)
        {
            ThrowIfLost();
            ulong bytes = info->maxSets * AmdDescriptorPool.SetAlignment;
            for (uint i = 0; i < info->poolSizeCount; i++)
                bytes += info->pPoolSizes[i].descriptorCount * 64UL;
            GpuMemory block = AllocateSystem(Math.Max(bytes, PageTableEntry.PageSize), $"vulkan descriptor pool 0x{handle:x}");
            bool free = (info->flags & (uint)VkDescriptorPoolCreateFlagBits.VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT) != 0;
            return new AmdDescriptorPool(handle, block, free);
        }

        public void AllocateDescriptorSets(VkDescriptorSetAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuObject> sets)
        {
            var pool = Find<AmdDescriptorPool>(info->descriptorPool);
            int made = 0;
            try
            {
                for (int i = 0; i < handles.Length; i++)
                {
                    var layout = Find<AmdSetLayout>(info->pSetLayouts[i]);
                    ulong bytes = Math.Max(layout.Layout.Size, 4u);
                    ulong offset = pool.Ranges.Allocate(bytes, AmdDescriptorPool.SetAlignment, fromTop: false);
                    if (offset == RangeAllocator.None)
                        throw new VulkanException(VkResult.VK_ERROR_OUT_OF_POOL_MEMORY, "amd: the descriptor pool is full");
                    var set = new AmdDescriptorSet(handles[i], pool, layout, offset, bytes);
                    pool.Block.Span(offset, (int)bytes).Clear();
                    WriteImmutableSamplers(set);
                    pool.Sets.Add(set);
                    sets[i] = set;
                    made++;
                }
            }
            catch
            {
                for (int i = 0; i < made; i++)
                    FreeSet(pool, (AmdDescriptorSet)sets[i]);
                throw;
            }
        }

        /// <summary>RADV writes a layout's immutable samplers into each set it allocates (<c>radv_descriptor_set_create()</c>).</summary>
        private static void WriteImmutableSamplers(AmdDescriptorSet set)
        {
            foreach (DescriptorBindingLayout b in set.Layout.Layout.Bindings)
            {
                if (b.ImmutableSamplerWords.Length == 0 || b.SamplerOffset == DescriptorBindingLayout.None)
                    continue;
                for (uint e = 0; e < b.Count; e++)
                {
                    uint* words = set.At(b.Offset + e * b.Stride + b.SamplerOffset);
                    for (int k = 0; k < 4; k++)
                        words[k] = b.ImmutableSamplerWords[e * 4 + k];
                }
            }
        }

        public void FreeDescriptorSets(IGpuObject pool, ReadOnlySpan<ulong> sets)
        {
            var p = (AmdDescriptorPool)pool;
            foreach (ulong handle in sets)
            {
                if (handle != 0 && Session.Objects.Find(handle) is AmdDescriptorSet set)
                    FreeSet(p, set);
            }
        }

        private static void FreeSet(AmdDescriptorPool pool, AmdDescriptorSet set)
        {
            if (pool.Sets.Remove(set))
                pool.Ranges.Free(set.Offset, set.Bytes);
        }

        public void ResetDescriptorPool(IGpuObject pool)
        {
            var p = (AmdDescriptorPool)pool;
            p.Sets.Clear();
            p.Ranges = new RangeAllocator(p.Block.Length, AmdDescriptorPool.SetAlignment);
        }

        /// <summary>
        /// Buffer descriptors as RADV writes them (<see cref="BufferDescriptor.Raw"/>, <c>radv_write_buffer_descriptor()</c>),
        /// at RADV's offsets; copies byte for byte. Image and sampler descriptors are R10's; dynamic buffers are not in the
        /// census and refused.
        /// </summary>
        public void UpdateDescriptorSets(ReadOnlySpan<VkWriteDescriptorSet> writes, ReadOnlySpan<VkCopyDescriptorSet> copies)
        {
            foreach (VkWriteDescriptorSet write in writes)
            {
                var set = Find<AmdDescriptorSet>(write.dstSet);
                DescriptorBindingLayout binding = set.Layout.Binding(write.dstBinding);
                if (write.descriptorType is not (VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER or VkDescriptorType.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER))
                    throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {write.descriptorType} descriptors are not written yet (R10, or not in the census)");
                for (uint i = 0; i < write.descriptorCount; i++)
                {
                    VkDescriptorBufferInfo* info = &write.pBufferInfo[i];
                    var buffer = Find<AmdBuffer>(info->buffer);
                    ulong range = info->range == VkConstants.VK_WHOLE_SIZE ? buffer.Size - info->offset : info->range;
                    BufferDescriptor.Raw(new Span<uint>(set.At(binding.Offset + (write.dstArrayElement + i) * binding.Stride), BufferDescriptor.Dwords),
                        buffer.Address + info->offset, range);
                }
            }
            foreach (VkCopyDescriptorSet copy in copies)
            {
                var source = Find<AmdDescriptorSet>(copy.srcSet);
                var destination = Find<AmdDescriptorSet>(copy.dstSet);
                DescriptorBindingLayout from = source.Layout.Binding(copy.srcBinding), to = destination.Layout.Binding(copy.dstBinding);
                for (uint i = 0; i < copy.descriptorCount; i++)
                {
                    new ReadOnlySpan<byte>(source.At(from.Offset + (copy.srcArrayElement + i) * from.Stride), (int)from.Stride)
                        .CopyTo(new Span<byte>(destination.At(to.Offset + (copy.dstArrayElement + i) * to.Stride), (int)to.Stride));
                }
            }
        }

        public IGpuObject CreatePipelineLayout(VkPipelineLayoutCreateInfo* info, ulong handle)
        {
            var sets = new AmdSetLayout[info->setLayoutCount];
            for (uint i = 0; i < info->setLayoutCount; i++)
                sets[i] = Find<AmdSetLayout>(info->pSetLayouts[i]);
            var push = new PushConstantRangeDescription[info->pushConstantRangeCount];
            for (uint i = 0; i < info->pushConstantRangeCount; i++)
            {
                VkPushConstantRange* r = &info->pPushConstantRanges[i];
                push[i] = new PushConstantRangeDescription { Stages = r->stageFlags, Offset = r->offset, Size = r->size };
            }
            return new AmdPipelineLayout(handle, sets, push);
        }

        public IGpuObject CreateShaderModule(VkShaderModuleCreateInfo* info, ulong handle)
        {
            var words = new ReadOnlySpan<uint>(info->pCode, (int)(info->codeSize / 4));
            return new AmdShaderModule(handle, ShaderStageDescription.HashSpirv(words), (uint)words.Length);
        }

        public IGpuObject CreateGraphicsPipeline(VkGraphicsPipelineCreateInfo* info, ulong handle)
            => throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: graphics pipelines are GPU-Device-Plan R10's");

        public IGpuObject CreateCommandPool(VkCommandPoolCreateInfo* info, ulong handle) => new AmdCommandPool(this, handle);

        public void ResetCommandPool(IGpuObject pool, uint flags) => ((AmdCommandPool)pool).Reset();

        public void AllocateCommandBuffers(VkCommandBufferAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuCommandBuffer> buffers)
        {
            var pool = Find<AmdCommandPool>(info->commandPool);
            for (int i = 0; i < handles.Length; i++)
                buffers[i] = pool.Add(handles[i]);
        }

        public void FreeCommandBuffers(IGpuObject pool, ReadOnlySpan<ulong> buffers)
        {
            var p = (AmdCommandPool)pool;
            foreach (ulong handle in buffers)
            {
                if (handle != 0 && Session.Objects.Find(handle) is AmdCommandBuffer buffer)
                    p.Remove(buffer);
            }
        }

        public IGpuFence CreateFence(VkFenceCreateInfo* info, ulong handle)
            => new AmdFence(this, handle, (info->flags & (uint)VkFenceCreateFlagBits.VK_FENCE_CREATE_SIGNALED_BIT) != 0);

        public void ResetFences(ReadOnlySpan<ulong> fences)
        {
            foreach (ulong handle in fences)
            {
                if (Session.Objects.Find(handle) is AmdFence fence)
                    fence.Reset();
            }
        }

        public IGpuObject CreateSemaphore(VkSemaphoreCreateInfo* info, ulong handle) => new AmdSemaphore(handle);

        public IGpuObject CreateQueryPool(VkQueryPoolCreateInfo* info, ulong handle)
        {
            ThrowIfLost();
            if (info->queryType != VkQueryType.VK_QUERY_TYPE_TIMESTAMP)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {info->queryType} queries");
            GpuMemory block = AllocateSystem(Math.Max(info->queryCount, 1) * 8UL, $"vulkan query pool 0x{handle:x}");
            new Span<ulong>(block.At(0, info->queryCount * 8UL), (int)info->queryCount).Fill(AmdQueryPool.NotReady);
            return new AmdQueryPool(handle, block, info->queryCount);
        }

        public VkResult GetQueryPoolResults(IGpuObject pool, uint firstQuery, uint queryCount, nuint dataSize, void* data, ulong stride, uint flags)
        {
            var p = (AmdQueryPool)pool;
            bool wide = (flags & (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_64_BIT) != 0, wait = (flags & (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_WAIT_BIT) != 0,
                availability = (flags & (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_WITH_AVAILABILITY_BIT) != 0;
            VkResult result = VkResult.VK_SUCCESS;
            for (uint i = 0; i < queryCount; i++)
            {
                ref ulong slot = ref *(ulong*)p.Block.At((firstQuery + i) * 8UL, 8);
                ulong value = Volatile.Read(ref slot);
                if (value == AmdQueryPool.NotReady && wait)
                {
                    (FenceTimeline timeline, uint sequence) = Last;
                    if (timeline != null && WaitFor(timeline, sequence, Stopwatch.GetTimestamp(), ulong.MaxValue) == GpuWait.Lost)
                        return VkResult.VK_ERROR_DEVICE_LOST;
                    value = Volatile.Read(ref slot);
                }
                bool available = value != AmdQueryPool.NotReady;
                if (!available)
                    result = VkResult.VK_NOT_READY;
                byte* at = (byte*)data + i * stride;
                if (wide)
                {
                    if (available)
                        *(ulong*)at = value;
                    if (availability)
                        ((ulong*)at)[1] = available ? 1UL : 0;
                }
                else
                {
                    if (available)
                        *(uint*)at = (uint)value;
                    if (availability)
                        ((uint*)at)[1] = available ? 1u : 0;
                }
            }
            return result;
        }

        public void Destroy(IGpuObject obj)
        {
            switch (obj)
            {
                case AmdMemory memory:
                    Release(memory.Block);
                    break;
                case AmdComputePipeline pipeline:
                    Release(pipeline.Code);
                    break;
                case AmdDescriptorPool pool:
                    Release(pool.Block);
                    break;
                case AmdQueryPool pool:
                    Release(pool.Block);
                    break;
                case AmdCommandPool pool:
                    pool.Destroy();
                    break;
            }
            Reclaim();
        }

        public void WaitIdle()
        {
            (FenceTimeline timeline, uint sequence) = Last;
            if (timeline != null && WaitFor(timeline, sequence, Stopwatch.GetTimestamp(), ulong.MaxValue) == GpuWait.Lost)
                throw VulkanException.DeviceLost("amd: " + (Session.LostReason ?? "the device was lost"));
            Reclaim();
        }

        public void DestroyDevice() => Teardown();

        /// <summary>
        /// The device goes, with work in flight or not: its last submission is drained for up to
        /// <see cref="AmdBackendOptions.DrainTimeout"/>, else the queue is reset under it; then every block it holds goes back
        /// to its heap. When even the reset fails, the blocks are kept for good instead, since the GPU may still reach them.
        /// </summary>
        internal void Teardown()
        {
            if (Interlocked.Exchange(ref _torn, 1) != 0)
                return;
            (FenceTimeline timeline, uint sequence) = Last;
            string how = "idle";
            if (!IsDone(timeline, sequence))
            {
                timeline.Wait(sequence, Backend.Options.DrainTimeout, Backend.Options.WaitMode);
                if (!IsDone(timeline, sequence))
                {
                    how = "its work in flight stopped by a queue reset";
                    if (!Backend.Recover($"device 0x{Handle:x} was destroyed with work in flight past {Backend.Options.DrainTimeout.TotalMilliseconds:F0} ms"))
                    {
                        lock (_lock)
                        {
                            var all = new List<GpuMemory>(_owned);
                            foreach (var p in _pending)
                                all.Add(p.Block);
                            Backend.Keep(all);
                            Backend.Options.Log?.Invoke($"amd: device 0x{Handle:x}: its work could not be stopped; {all.Count} blocks kept for good");
                            _owned.Clear();
                            _pending.Clear();
                        }
                        Session.Remove(this);
                        return;
                    }
                }
                else
                    how = "its work in flight drained";
            }
            int blocks;
            ulong bytes = 0;
            lock (_lock)
            {
                blocks = _owned.Count + _pending.Count;
                foreach (GpuMemory block in _owned)
                {
                    bytes += block.Length;
                    block.Dispose();
                }
                foreach (var p in _pending)
                {
                    bytes += p.Block.Length;
                    p.Block.Dispose();
                }
                _owned.Clear();
                _pending.Clear();
            }
            Session.Remove(this);
            Backend.Options.Log?.Invoke($"amd: device 0x{Handle:x} released ({how}): {blocks} blocks, {bytes >> 10} KiB back to the heaps");
        }
    }

    /// <summary>
    /// A VkQueue: the driver's one compute queue. A submission is one job as amdgpu schedules it: the cache sync, the
    /// backend's queue state, each command buffer's segments as indirect buffers, the end-of-pipe fence. Allocates nothing.
    /// </summary>
    internal sealed class AmdQueue(AmdDevice device, ulong handle) : AmdObject(handle), IGpuQueue
    {
        public void Submit(in GpuSubmission submission, IGpuFence fence)
        {
            device.ThrowIfLost();
            AmdBackend backend = device.Backend;
            ComputeQueue queue = backend.Queue;
            uint sequence;
            try
            {
                using ComputeSubmission s = queue.Begin();
                s.AcquireMemory();
                s.IndirectBuffer(backend.PreambleAddress, backend.PreambleDwords);
                foreach (IGpuCommandBuffer buffer in submission.CommandBuffers)
                {
                    var commands = (AmdCommandBuffer)buffer;
                    for (int i = 0; i < commands.SegmentCount; i++)
                    {
                        (ulong address, uint dwords) = commands.Segment(i);
                        s.IndirectBuffer(address, dwords);
                    }
                }
                sequence = s.Commit();
            }
            catch (TimeoutException e)
            {
                // The ring stayed full: the CP stopped reading it, which a fence's wait would find as a hang too.
                backend.Recover(e.Message);
                throw VulkanException.DeviceLost("amd: the compute queue hung: " + e.Message);
            }
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            device.Submitted(queue.Timeline, sequence);
            foreach (IGpuCommandBuffer buffer in submission.CommandBuffers)
                ((AmdCommandBuffer)buffer).Submitted(queue.Timeline, sequence);
            ((AmdFence)fence)?.Arm(queue.Timeline, sequence, now);
            device.Reclaim();
        }

        public void WaitIdle() => device.WaitIdle();
    }
}

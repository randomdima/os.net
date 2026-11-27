using System;
using System.Threading;
using OsNet.Drivers.Virtio;
using OsNet.Vulkan.Backend;
using static OsNet.Vulkan.Venus.VenusProtocol;

namespace OsNet.Vulkan.Venus
{
    /// <summary>What a Venus object is, so it can be destroyed with the right command.</summary>
    internal enum VenusKind
    {
        Buffer,
        DescriptorSetLayout,
        DescriptorPool,
        DescriptorSet,
        PipelineLayout,
        ShaderModule,
        Pipeline,
        CommandPool,
        Fence,
    }

    /// <summary>A host object named by its front-end handle, which is its Venus object id.</summary>
    internal class VenusObject(ulong handle, VenusKind kind) : IGpuObject
    {
        public ulong Handle { get; } = handle;
        public VenusKind Kind { get; } = kind;
    }

    /// <summary>A host device. Creations are calls (their result is the host's); destructions and updates join the stream.</summary>
    internal sealed unsafe class VenusDevice(VenusSession session, ulong handle) : IGpuDevice
    {
        /// <summary>Host-visible allocations are blobs, whose size the guest's mapping rounds to pages.</summary>
        private const ulong PageBytes = 4096;

        public ulong Handle => handle;
        public VenusSession Session => session;
        private VenusConnection Connection => session.Connection;

        private static void Check(VkResult result, string function)
        {
            if (result != VkResult.VK_SUCCESS)
                throw new VulkanException(result, "venus: " + function + " failed in the host: " + result);
        }

        public IGpuQueue OpenQueue(uint family, uint index, uint flags, ulong queue)
        {
            int ring = Connection.AllocateRing();
            var timeline = new VkDeviceQueueTimelineInfoMESA { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_TIMELINE_INFO_MESA, ringIdx = (uint)ring };
            var info = new VkDeviceQueueInfo2
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_INFO_2,
                pNext = &timeline,
                flags = flags,
                queueFamilyIndex = family,
                queueIndex = index,
            };
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetDeviceQueue2(enc, VenusConnection.Flags(true), handle, &info, &queue);
                }
                while (Connection.Retry());
                vn_decode_vkGetDeviceQueue2_reply(Connection.Call(), handle, &info, &queue);
                Connection.EndCall();
            }
            return new VenusQueue(this, queue, ring);
        }

        public IGpuMemory AllocateMemory(VkMemoryAllocateInfo* info, bool hostVisible, ulong memory)
        {
            ulong size = info->allocationSize;
            VkMemoryAllocateInfo host = *info;
            if (hostVisible)
                host.allocationSize = (size + PageBytes - 1) & ~(PageBytes - 1);
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkAllocateMemory(enc, VenusConnection.Flags(true), handle, &host, null, &memory);
                }
                while (Connection.Retry());
                result = vn_decode_vkAllocateMemory_reply(Connection.Call(), handle, &host, null, &memory);
                Connection.EndCall();
            }
            Check(result, "vkAllocateMemory");
            if (!hostVisible)
                return new VenusMemory(this, memory, size, null);
            VirtioGpuBlob blob = null;
            try
            {
                // The renderer exports a host-visible allocation for mapping; a blob of the context names it by its id.
                blob = Connection.Gpu.CreateBlob(Connection.Context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, host.allocationSize, memory);
                return new VenusMemory(this, memory, size, blob);
            }
            catch (Exception e) when (e is VirtioGpuException or OutOfMemoryException)
            {
                blob?.Dispose();
                FreeMemory(memory);
                throw new VulkanException(VkResult.VK_ERROR_OUT_OF_DEVICE_MEMORY, "venus: no blob for host-visible memory: " + e.Message);
            }
        }

        private void FreeMemory(ulong memory)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: false);
                    vn_encode_vkFreeMemory(enc, 0, handle, memory, null);
                }
                while (Connection.Retry());
                Connection.Commit();
            }
        }

        public IGpuObject CreateBuffer(VkBufferCreateInfo* info, ulong buffer)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateBuffer(enc, VenusConnection.Flags(true), handle, info, null, &buffer);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateBuffer_reply(Connection.Call(), handle, info, null, &buffer);
                Connection.EndCall();
            }
            Check(result, "vkCreateBuffer");
            return new VenusObject(buffer, VenusKind.Buffer);
        }

        public void GetBufferMemoryRequirements(IGpuObject buffer, VkMemoryRequirements* requirements)
        {
            ulong id = buffer.Handle;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetBufferMemoryRequirements(enc, VenusConnection.Flags(true), handle, id, requirements);
                }
                while (Connection.Retry());
                vn_decode_vkGetBufferMemoryRequirements_reply(Connection.Call(), handle, id, requirements);
                Connection.EndCall();
            }
        }

        public void BindBufferMemory(IGpuObject buffer, IGpuMemory memory, ulong offset)
        {
            ulong id = buffer.Handle, memoryId = memory.Handle;
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkBindBufferMemory(enc, VenusConnection.Flags(true), handle, id, memoryId, offset);
                }
                while (Connection.Retry());
                result = vn_decode_vkBindBufferMemory_reply(Connection.Call(), handle, id, memoryId, offset);
                Connection.EndCall();
            }
            Check(result, "vkBindBufferMemory");
        }

        public IGpuObject CreateDescriptorSetLayout(VkDescriptorSetLayoutCreateInfo* info, ulong layout)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateDescriptorSetLayout(enc, VenusConnection.Flags(true), handle, info, null, &layout);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateDescriptorSetLayout_reply(Connection.Call(), handle, info, null, &layout);
                Connection.EndCall();
            }
            Check(result, "vkCreateDescriptorSetLayout");
            return new VenusObject(layout, VenusKind.DescriptorSetLayout);
        }

        public IGpuObject CreateDescriptorPool(VkDescriptorPoolCreateInfo* info, ulong pool)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateDescriptorPool(enc, VenusConnection.Flags(true), handle, info, null, &pool);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateDescriptorPool_reply(Connection.Call(), handle, info, null, &pool);
                Connection.EndCall();
            }
            Check(result, "vkCreateDescriptorPool");
            return new VenusObject(pool, VenusKind.DescriptorPool);
        }

        public void AllocateDescriptorSets(VkDescriptorSetAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuObject> sets)
        {
            ulong* ids = stackalloc ulong[handles.Length];
            handles.CopyTo(new Span<ulong>(ids, handles.Length));
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkAllocateDescriptorSets(enc, VenusConnection.Flags(true), handle, info, ids);
                }
                while (Connection.Retry());
                result = vn_decode_vkAllocateDescriptorSets_reply(Connection.Call(), handle, info, ids);
                Connection.EndCall();
            }
            Check(result, "vkAllocateDescriptorSets");
            for (int i = 0; i < handles.Length; i++)
                sets[i] = new VenusObject(handles[i], VenusKind.DescriptorSet);
        }

        public void FreeDescriptorSets(IGpuObject pool, ReadOnlySpan<ulong> sets)
        {
            ulong poolId = pool.Handle;
            fixed (ulong* ids = sets)
            {
                lock (Connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = Connection.Begin(reply: false);
                        vn_encode_vkFreeDescriptorSets(enc, 0, handle, poolId, (uint)sets.Length, ids);
                    }
                    while (Connection.Retry());
                    Connection.Commit();
                }
            }
        }

        public void ResetDescriptorPool(IGpuObject pool)
        {
            ulong poolId = pool.Handle;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: false);
                    vn_encode_vkResetDescriptorPool(enc, 0, handle, poolId, 0);
                }
                while (Connection.Retry());
                Connection.Commit();
            }
        }

        public void UpdateDescriptorSets(ReadOnlySpan<VkWriteDescriptorSet> writes, ReadOnlySpan<VkCopyDescriptorSet> copies)
        {
            fixed (VkWriteDescriptorSet* pWrites = writes)
            fixed (VkCopyDescriptorSet* pCopies = copies)
            {
                lock (Connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = Connection.Begin(reply: false);
                        vn_encode_vkUpdateDescriptorSets(enc, 0, handle, (uint)writes.Length, pWrites, (uint)copies.Length, pCopies);
                    }
                    while (Connection.Retry());
                    Connection.Commit();
                }
            }
        }

        public IGpuObject CreatePipelineLayout(VkPipelineLayoutCreateInfo* info, ulong layout)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreatePipelineLayout(enc, VenusConnection.Flags(true), handle, info, null, &layout);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreatePipelineLayout_reply(Connection.Call(), handle, info, null, &layout);
                Connection.EndCall();
            }
            Check(result, "vkCreatePipelineLayout");
            return new VenusObject(layout, VenusKind.PipelineLayout);
        }

        public IGpuObject CreateShaderModule(VkShaderModuleCreateInfo* info, ulong module)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateShaderModule(enc, VenusConnection.Flags(true), handle, info, null, &module);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateShaderModule_reply(Connection.Call(), handle, info, null, &module);
                Connection.EndCall();
            }
            Check(result, "vkCreateShaderModule");
            return new VenusObject(module, VenusKind.ShaderModule);
        }

        public IGpuObject CreateComputePipeline(VkComputePipelineCreateInfo* info, ulong pipeline)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateComputePipelines(enc, VenusConnection.Flags(true), handle, 0, 1, info, null, &pipeline);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateComputePipelines_reply(Connection.Call(), handle, 0, 1, info, null, &pipeline);
                Connection.EndCall();
            }
            Check(result, "vkCreateComputePipelines");
            return new VenusObject(pipeline, VenusKind.Pipeline);
        }

        public IGpuObject CreateCommandPool(VkCommandPoolCreateInfo* info, ulong pool)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateCommandPool(enc, VenusConnection.Flags(true), handle, info, null, &pool);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateCommandPool_reply(Connection.Call(), handle, info, null, &pool);
                Connection.EndCall();
            }
            Check(result, "vkCreateCommandPool");
            return new VenusObject(pool, VenusKind.CommandPool);
        }

        public void ResetCommandPool(IGpuObject pool, uint flags)
        {
            ulong poolId = pool.Handle;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: false);
                    vn_encode_vkResetCommandPool(enc, 0, handle, poolId, flags);
                }
                while (Connection.Retry());
                Connection.Commit();
            }
        }

        public void AllocateCommandBuffers(VkCommandBufferAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuCommandBuffer> buffers)
        {
            ulong* ids = stackalloc ulong[handles.Length];
            handles.CopyTo(new Span<ulong>(ids, handles.Length));
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkAllocateCommandBuffers(enc, VenusConnection.Flags(true), handle, info, ids);
                }
                while (Connection.Retry());
                result = vn_decode_vkAllocateCommandBuffers_reply(Connection.Call(), handle, info, ids);
                Connection.EndCall();
            }
            Check(result, "vkAllocateCommandBuffers");
            for (int i = 0; i < handles.Length; i++)
                buffers[i] = new VenusCommandBuffer(Connection, handles[i]);
        }

        public void FreeCommandBuffers(IGpuObject pool, ReadOnlySpan<ulong> buffers)
        {
            ulong poolId = pool.Handle;
            fixed (ulong* ids = buffers)
            {
                lock (Connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = Connection.Begin(reply: false);
                        vn_encode_vkFreeCommandBuffers(enc, 0, handle, poolId, (uint)buffers.Length, ids);
                    }
                    while (Connection.Retry());
                    Connection.Commit();
                }
            }
        }

        public IGpuFence CreateFence(VkFenceCreateInfo* info, ulong fence)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateFence(enc, VenusConnection.Flags(true), handle, info, null, &fence);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateFence_reply(Connection.Call(), handle, info, null, &fence);
                Connection.EndCall();
            }
            Check(result, "vkCreateFence");
            return new VenusFence(Connection, fence, (info->flags & (uint)VkFenceCreateFlagBits.VK_FENCE_CREATE_SIGNALED_BIT) != 0);
        }

        public void ResetFences(ReadOnlySpan<ulong> fences)
        {
            foreach (ulong fence in fences)
                (session.Objects.Find(fence) as VenusFence)?.Unsignal();
            fixed (ulong* ids = fences)
            {
                lock (Connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = Connection.Begin(reply: false);
                        vn_encode_vkResetFences(enc, 0, handle, (uint)fences.Length, ids);
                    }
                    while (Connection.Retry());
                    Connection.Commit();
                }
            }
        }

        public void Destroy(IGpuObject obj)
        {
            if (obj is VenusMemory memory)
            {
                memory.Release();
                FreeMemory(memory.Handle);
                return;
            }
            ulong id = obj.Handle;
            VenusKind kind = obj switch
            {
                VenusFence => VenusKind.Fence,
                VenusObject venus => venus.Kind,
                _ => throw new ArgumentException("venus: not a Venus object", nameof(obj)),
            };
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: false);
                    switch (kind)
                    {
                        case VenusKind.Buffer:
                            vn_encode_vkDestroyBuffer(enc, 0, handle, id, null);
                            break;
                        case VenusKind.DescriptorSetLayout:
                            vn_encode_vkDestroyDescriptorSetLayout(enc, 0, handle, id, null);
                            break;
                        case VenusKind.DescriptorPool:
                            vn_encode_vkDestroyDescriptorPool(enc, 0, handle, id, null);
                            break;
                        case VenusKind.PipelineLayout:
                            vn_encode_vkDestroyPipelineLayout(enc, 0, handle, id, null);
                            break;
                        case VenusKind.ShaderModule:
                            vn_encode_vkDestroyShaderModule(enc, 0, handle, id, null);
                            break;
                        case VenusKind.Pipeline:
                            vn_encode_vkDestroyPipeline(enc, 0, handle, id, null);
                            break;
                        case VenusKind.CommandPool:
                            vn_encode_vkDestroyCommandPool(enc, 0, handle, id, null);
                            break;
                        case VenusKind.Fence:
                            vn_encode_vkDestroyFence(enc, 0, handle, id, null);
                            break;
                    }
                }
                while (Connection.Retry());
                Connection.Commit();
            }
        }

        public void WaitIdle()
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkDeviceWaitIdle(enc, VenusConnection.Flags(true), handle);
                }
                while (Connection.Retry());
                Check(vn_decode_vkDeviceWaitIdle_reply(Connection.Call(), handle), "vkDeviceWaitIdle");
                Connection.EndCall();
            }
        }

        public void DestroyDevice()
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: false);
                    vn_encode_vkDestroyDevice(enc, 0, handle, null);
                }
                while (Connection.Retry());
                Connection.Commit();
                Connection.Flush();
            }
        }
    }

    /// <summary>Host-visible memory is a blob of the context, mapped on first use; device-local memory has none.</summary>
    internal sealed unsafe class VenusMemory(VenusDevice device, ulong handle, ulong size, VirtioGpuBlob blob) : IGpuMemory
    {
        public ulong Handle => handle;
        public ulong Size => size;

        public byte* Map()
        {
            if (blob == null)
                throw new VulkanException(VkResult.VK_ERROR_MEMORY_MAP_FAILED, "venus: device-local memory is not mappable");
            lock (device.Session.Connection.Sync)
            {
                if (!blob.IsMapped)
                {
                    try
                    {
                        blob.Map();
                    }
                    catch (Exception e) when (e is VirtioGpuException or OutOfMemoryException)
                    {
                        throw new VulkanException(VkResult.VK_ERROR_MEMORY_MAP_FAILED, "venus: mapping a blob failed: " + e.Message);
                    }
                }
                return blob.At(0, size);
            }
        }

        public void Release() => blob?.Dispose();
    }

    /// <summary>A host queue bound to a ring of the context: its submissions fence on the ring, so waiting needs no host call.</summary>
    internal sealed unsafe class VenusQueue(VenusDevice device, ulong handle, int ring) : IGpuQueue
    {
        private readonly VirtioGpuFenceTimeline _timeline = device.Session.Connection.Context.Ring(ring);
        private long _last;

        public ulong Handle => handle;
        public int Ring => ring;

        public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers, IGpuFence fence)
        {
            VenusConnection connection = device.Session.Connection;
            ulong* buffers = stackalloc ulong[commandBuffers.Length];
            for (int i = 0; i < commandBuffers.Length; i++)
                buffers[i] = commandBuffers[i].Handle;
            var submit = new VkSubmitInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO,
                commandBufferCount = (uint)commandBuffers.Length,
                pCommandBuffers = buffers,
            };
            ulong fenceId = fence?.Handle ?? 0;
            var venusFence = (VenusFence)fence;
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkQueueSubmit(enc, 0, handle, commandBuffers.Length != 0 ? 1u : 0u, &submit, fenceId);
                }
                while (connection.Retry());
                connection.Commit();
                long submitted = connection.Fence(ring);
                Volatile.Write(ref _last, submitted);
                venusFence?.Submitted(_timeline, submitted);
            }
        }

        public void WaitIdle()
        {
            try
            {
                _timeline.Wait(Volatile.Read(ref _last), -1);
            }
            catch (VirtioGpuException e)
            {
                throw device.Session.Connection.Lose(e.Message);
            }
        }
    }

    /// <summary>
    /// A fence signalled by the ring fence of the submission it went with: the ring retires that fence once the host queue
    /// ran everything before it, which signals the host's fence too (an empty submission after the work signals only when
    /// the queue drained), so its state is known without asking the host.
    /// </summary>
    internal sealed class VenusFence(VenusConnection connection, ulong handle, bool signaled) : IGpuFence
    {
        private VirtioGpuFenceTimeline _timeline;
        private long _fence;
        private volatile bool _signaled = signaled;

        public ulong Handle => handle;

        internal void Submitted(VirtioGpuFenceTimeline timeline, long fence)
        {
            Volatile.Write(ref _timeline, timeline);
            Volatile.Write(ref _fence, fence);
        }

        internal void Unsignal()
        {
            Volatile.Write(ref _fence, 0);
            _signaled = false;
        }

        public GpuWait Status
        {
            get
            {
                if (connection.IsLost)
                    return GpuWait.Lost;
                long fence = Volatile.Read(ref _fence);
                if (fence == 0)
                    return _signaled ? GpuWait.Signaled : GpuWait.Timeout;
                VirtioGpuFenceTimeline timeline = Volatile.Read(ref _timeline);
                if (timeline.Failure != null)
                    return GpuWait.Lost;
                return timeline.IsComplete(fence) ? GpuWait.Signaled : GpuWait.Timeout;
            }
        }

        public bool IsPending => Volatile.Read(ref _fence) != 0 && Status == GpuWait.Timeout;

        public GpuWait Wait(ulong timeoutNanoseconds)
        {
            long deadline = timeoutNanoseconds == ulong.MaxValue ? long.MaxValue : Environment.TickCount64 + (long)Math.Min((timeoutNanoseconds + 999_999) / 1_000_000, int.MaxValue);
            while (true)
            {
                GpuWait status = Status;
                if (status != GpuWait.Timeout)
                    return status;
                long fence = Volatile.Read(ref _fence);
                long remaining = deadline == long.MaxValue ? -1 : deadline - Environment.TickCount64;
                if (remaining == 0 || remaining < -1)
                    return GpuWait.Timeout;
                if (fence == 0)
                {
                    Thread.Sleep(1);                // not submitted yet: another thread may submit it
                    continue;
                }
                try
                {
                    if (!Volatile.Read(ref _timeline).Wait(fence, (int)Math.Min(remaining, int.MaxValue)))
                        return GpuWait.Timeout;
                }
                catch (VirtioGpuException e)
                {
                    connection.Lose(e.Message);
                    return GpuWait.Lost;
                }
            }
        }
    }

    /// <summary>Recording goes straight into the connection's stream; the host records as it runs the commands.</summary>
    internal sealed unsafe class VenusCommandBuffer(VenusConnection connection, ulong handle) : IGpuCommandBuffer
    {
        public ulong Handle => handle;

        public void Begin(VkCommandBufferBeginInfo* info)
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkBeginCommandBuffer(enc, 0, handle, info);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void End()
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkEndCommandBuffer(enc, 0, handle);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void Reset(uint flags)
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkResetCommandBuffer(enc, 0, handle, flags);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void BindPipeline(VkPipelineBindPoint bindPoint, IGpuObject pipeline)
        {
            ulong id = pipeline.Handle;
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdBindPipeline(enc, 0, handle, bindPoint, id);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void BindDescriptorSets(VkPipelineBindPoint bindPoint, IGpuObject layout, uint firstSet, ReadOnlySpan<IGpuObject> sets, ReadOnlySpan<uint> dynamicOffsets)
        {
            ulong layoutId = layout.Handle;
            ulong* ids = stackalloc ulong[sets.Length];
            for (int i = 0; i < sets.Length; i++)
                ids[i] = sets[i].Handle;
            fixed (uint* offsets = dynamicOffsets)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdBindDescriptorSets(enc, 0, handle, bindPoint, layoutId, firstSet, (uint)sets.Length, ids, (uint)dynamicOffsets.Length, offsets);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void PushConstants(IGpuObject layout, uint stages, uint offset, ReadOnlySpan<byte> values)
        {
            ulong layoutId = layout.Handle;
            fixed (byte* data = values)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdPushConstants(enc, 0, handle, layoutId, stages, offset, (uint)values.Length, data);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void Dispatch(uint x, uint y, uint z)
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdDispatch(enc, 0, handle, x, y, z);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void PipelineBarrier(uint sourceStages, uint destinationStages, uint dependencyFlags, ReadOnlySpan<VkMemoryBarrier> memory, ReadOnlySpan<VkBufferMemoryBarrier> buffers)
        {
            fixed (VkMemoryBarrier* pMemory = memory)
            fixed (VkBufferMemoryBarrier* pBuffers = buffers)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdPipelineBarrier(enc, 0, handle, sourceStages, destinationStages, dependencyFlags, (uint)memory.Length, pMemory,
                            (uint)buffers.Length, pBuffers, 0, null);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void CopyBuffer(IGpuObject source, IGpuObject destination, ReadOnlySpan<VkBufferCopy> regions)
        {
            ulong sourceId = source.Handle, destinationId = destination.Handle;
            fixed (VkBufferCopy* pRegions = regions)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdCopyBuffer(enc, 0, handle, sourceId, destinationId, (uint)regions.Length, pRegions);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void FillBuffer(IGpuObject destination, ulong offset, ulong size, uint data)
        {
            ulong id = destination.Handle;
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdFillBuffer(enc, 0, handle, id, offset, size, data);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void UpdateBuffer(IGpuObject destination, ulong offset, ReadOnlySpan<byte> data)
        {
            ulong id = destination.Handle;
            fixed (byte* bytes = data)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdUpdateBuffer(enc, 0, handle, id, offset, (ulong)data.Length, bytes);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }
    }
}

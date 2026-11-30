using System;
using System.Threading;
using System.Threading.Tasks;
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
        Image,
        ImageView,
        Semaphore,
        Sampler,
        QueryPool,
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

        public IGpuObject CreateImage(VkImageCreateInfo* info, ulong image)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateImage(enc, VenusConnection.Flags(true), handle, info, null, &image);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateImage_reply(Connection.Call(), handle, info, null, &image);
                Connection.EndCall();
            }
            Check(result, "vkCreateImage");
            return new VenusObject(image, VenusKind.Image);
        }

        public void GetImageMemoryRequirements(IGpuObject image, VkMemoryRequirements* requirements)
        {
            ulong id = image.Handle;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetImageMemoryRequirements(enc, VenusConnection.Flags(true), handle, id, requirements);
                }
                while (Connection.Retry());
                vn_decode_vkGetImageMemoryRequirements_reply(Connection.Call(), handle, id, requirements);
                Connection.EndCall();
            }
        }

        public void BindImageMemory(IGpuObject image, IGpuMemory memory, ulong offset)
        {
            ulong id = image.Handle, memoryId = memory.Handle;
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkBindImageMemory(enc, VenusConnection.Flags(true), handle, id, memoryId, offset);
                }
                while (Connection.Retry());
                result = vn_decode_vkBindImageMemory_reply(Connection.Call(), handle, id, memoryId, offset);
                Connection.EndCall();
            }
            Check(result, "vkBindImageMemory");
        }

        public void GetImageSubresourceLayout(IGpuObject image, VkImageSubresource* subresource, VkSubresourceLayout* layout)
        {
            ulong id = image.Handle;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetImageSubresourceLayout(enc, VenusConnection.Flags(true), handle, id, subresource, layout);
                }
                while (Connection.Retry());
                vn_decode_vkGetImageSubresourceLayout_reply(Connection.Call(), handle, id, subresource, layout);
                Connection.EndCall();
            }
        }

        public IGpuObject CreateImageView(VkImageViewCreateInfo* info, ulong view)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateImageView(enc, VenusConnection.Flags(true), handle, info, null, &view);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateImageView_reply(Connection.Call(), handle, info, null, &view);
                Connection.EndCall();
            }
            Check(result, "vkCreateImageView");
            return new VenusObject(view, VenusKind.ImageView);
        }

        public IGpuObject CreateSampler(VkSamplerCreateInfo* info, ulong sampler)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateSampler(enc, VenusConnection.Flags(true), handle, info, null, &sampler);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateSampler_reply(Connection.Call(), handle, info, null, &sampler);
                Connection.EndCall();
            }
            Check(result, "vkCreateSampler");
            return new VenusObject(sampler, VenusKind.Sampler);
        }

        public IGpuObject CreateQueryPool(VkQueryPoolCreateInfo* info, ulong pool)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateQueryPool(enc, VenusConnection.Flags(true), handle, info, null, &pool);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateQueryPool_reply(Connection.Call(), handle, info, null, &pool);
                Connection.EndCall();
            }
            Check(result, "vkCreateQueryPool");
            return new VenusObject(pool, VenusKind.QueryPool);
        }

        /// <summary>Above this many bytes of packed results, the scratch they are read into comes from the heap.</summary>
        private const int StackResultBytes = 1024;

        /// <summary>
        /// As Mesa's Venus driver reads results (<c>vn_get_query_pool_results</c>): the reply carries the whole array, so
        /// unless the host writes every result (a wait), availability is asked for and only available results are copied
        /// out, leaving the others unwritten as the specification says.
        /// </summary>
        public VkResult GetQueryPoolResults(IGpuObject pool, uint firstQuery, uint queryCount, nuint dataSize, void* data, ulong stride, uint flags)
        {
            const uint Bits64 = (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_64_BIT;
            const uint Availability = (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_WITH_AVAILABILITY_BIT;
            const uint Written = (uint)(VkQueryResultFlagBits.VK_QUERY_RESULT_WAIT_BIT | VkQueryResultFlagBits.VK_QUERY_RESULT_PARTIAL_BIT);
            ulong id = pool.Handle;
            int width = (flags & Bits64) != 0 ? 8 : 4;
            bool allWritten = (flags & Written) != 0;
            uint packedFlags = allWritten ? flags : flags | Availability;
            int packedStride = (packedFlags & Availability) != 0 ? 2 * width : width;
            if (allWritten && (ulong)packedStride == stride)
                return ReadQueryResults(id, firstQuery, queryCount, dataSize, data, stride, flags);

            int packedSize = packedStride * (int)queryCount;
            Span<byte> scratch = packedSize <= StackResultBytes ? stackalloc byte[StackResultBytes] : new byte[packedSize];
            fixed (byte* packed = scratch)
            {
                VkResult result = ReadQueryResults(id, firstQuery, queryCount, (nuint)packedSize, packed, (ulong)packedStride, packedFlags);
                if (result is not (VkResult.VK_SUCCESS or VkResult.VK_NOT_READY))
                    return result;
                int copied = (flags & Availability) != 0 ? 2 * width : width;
                byte* source = packed, destination = (byte*)data;
                for (uint i = 0; i < queryCount; i++, source += packedStride, destination += stride)
                {
                    bool available = result == VkResult.VK_SUCCESS || (width == 8 ? *(ulong*)(source + width) != 0 : *(uint*)(source + width) != 0);
                    if (available)
                        System.Buffer.MemoryCopy(source, destination, copied, copied);
                    else if ((flags & Availability) != 0)
                        new Span<byte>(destination + width, width).Clear();
                }
                return result;
            }
        }

        private VkResult ReadQueryResults(ulong pool, uint firstQuery, uint queryCount, nuint dataSize, void* data, ulong stride, uint flags)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetQueryPoolResults(enc, VenusConnection.Flags(true), handle, pool, firstQuery, queryCount, dataSize, data, stride, flags);
                }
                while (Connection.Retry());
                VkResult result = vn_decode_vkGetQueryPoolResults_reply(Connection.Call(), handle, pool, firstQuery, queryCount, dataSize, data, stride, flags);
                Connection.EndCall();
                return result;
            }
        }

        public IGpuObject CreateSemaphore(VkSemaphoreCreateInfo* info, ulong semaphore)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateSemaphore(enc, VenusConnection.Flags(true), handle, info, null, &semaphore);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateSemaphore_reply(Connection.Call(), handle, info, null, &semaphore);
                Connection.EndCall();
            }
            Check(result, "vkCreateSemaphore");
            return new VenusObject(semaphore, VenusKind.Semaphore);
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

        public IGpuObject CreateGraphicsPipeline(VkGraphicsPipelineCreateInfo* info, ulong pipeline)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateGraphicsPipelines(enc, VenusConnection.Flags(true), handle, 0, 1, info, null, &pipeline);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateGraphicsPipelines_reply(Connection.Call(), handle, 0, 1, info, null, &pipeline);
                Connection.EndCall();
            }
            Check(result, "vkCreateGraphicsPipelines");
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
                        case VenusKind.Image:
                            vn_encode_vkDestroyImage(enc, 0, handle, id, null);
                            break;
                        case VenusKind.ImageView:
                            vn_encode_vkDestroyImageView(enc, 0, handle, id, null);
                            break;
                        case VenusKind.Semaphore:
                            vn_encode_vkDestroySemaphore(enc, 0, handle, id, null);
                            break;
                        case VenusKind.Sampler:
                            vn_encode_vkDestroySampler(enc, 0, handle, id, null);
                            break;
                        case VenusKind.QueryPool:
                            vn_encode_vkDestroyQueryPool(enc, 0, handle, id, null);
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

        /// <summary>The blob: the renderer exports host-visible memory as a dma-buf, which QEMU's virgl device scans out (SET_SCANOUT_BLOB).</summary>
        public ulong ScanoutResource => blob?.Id ?? 0;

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

        /// <summary>Above this many handles a submission's id arrays come from the heap rather than the stack.</summary>
        private const int StackIds = 256;

        public void Submit(in GpuSubmission submission, IGpuFence fence)
        {
            VenusConnection connection = device.Session.Connection;
            ReadOnlySpan<GpuBatch> batches = submission.Batches;
            int idCount = submission.CommandBuffers.Length + submission.Waits.Length + submission.Signals.Length;
            Span<ulong> ids = idCount <= StackIds ? stackalloc ulong[StackIds] : new ulong[idCount];
            Span<VkSubmitInfo> infos = batches.Length <= 16 ? stackalloc VkSubmitInfo[16] : new VkSubmitInfo[batches.Length];
            int waitsAt = 0, buffersAt = submission.Waits.Length, signalsAt = buffersAt + submission.CommandBuffers.Length;
            for (int i = 0; i < submission.Waits.Length; i++)
                ids[waitsAt + i] = submission.Waits[i].Handle;
            for (int i = 0; i < submission.CommandBuffers.Length; i++)
                ids[buffersAt + i] = submission.CommandBuffers[i].Handle;
            for (int i = 0; i < submission.Signals.Length; i++)
                ids[signalsAt + i] = submission.Signals[i].Handle;
            ulong fenceId = fence?.Handle ?? 0;
            var venusFence = (VenusFence)fence;
            fixed (ulong* pIds = ids)
            fixed (uint* stages = submission.WaitStages)
            fixed (VkSubmitInfo* pInfos = infos)
            {
                for (int i = 0; i < batches.Length; i++)
                {
                    GpuBatch batch = batches[i];
                    pInfos[i] = new VkSubmitInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO,
                        waitSemaphoreCount = (uint)batch.WaitCount,
                        pWaitSemaphores = batch.WaitCount != 0 ? pIds + waitsAt + batch.FirstWait : null,
                        pWaitDstStageMask = batch.WaitCount != 0 ? stages + batch.FirstWait : null,
                        commandBufferCount = (uint)batch.CommandBufferCount,
                        pCommandBuffers = batch.CommandBufferCount != 0 ? pIds + buffersAt + batch.FirstCommandBuffer : null,
                        signalSemaphoreCount = (uint)batch.SignalCount,
                        pSignalSemaphores = batch.SignalCount != 0 ? pIds + signalsAt + batch.FirstSignal : null,
                    };
                }
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkQueueSubmit(enc, 0, handle, (uint)batches.Length, batches.Length != 0 ? pInfos : null, fenceId);
                    }
                    while (connection.Retry());
                    connection.Commit();
                    long submitted = connection.Fence(ring);
                    Volatile.Write(ref _last, submitted);
                    venusFence?.Submitted(_timeline, submitted);
                }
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

        /// <summary>The host's fence stays unsignalled, which a later reset and submission expect anyway.</summary>
        public void Signal()
        {
            Volatile.Write(ref _fence, 0);
            _signaled = true;
        }

        public ValueTask WaitAsync(CancellationToken cancellationToken = default)
        {
            if (Status != GpuWait.Timeout)
                return default;
            long fence = Volatile.Read(ref _fence);
            if (fence == 0)
                return new ValueTask(Task.Run(() => Wait(ulong.MaxValue), cancellationToken));     // not submitted yet: rare, may allocate
            return Volatile.Read(ref _timeline).WaitAsync(fence, cancellationToken);
        }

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

        public void PipelineBarrier(uint sourceStages, uint destinationStages, uint dependencyFlags, ReadOnlySpan<VkMemoryBarrier> memory,
            ReadOnlySpan<VkBufferMemoryBarrier> buffers, ReadOnlySpan<VkImageMemoryBarrier> images)
        {
            fixed (VkMemoryBarrier* pMemory = memory)
            fixed (VkBufferMemoryBarrier* pBuffers = buffers)
            fixed (VkImageMemoryBarrier* pImages = images)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdPipelineBarrier(enc, 0, handle, sourceStages, destinationStages, dependencyFlags, (uint)memory.Length, pMemory,
                            (uint)buffers.Length, pBuffers, (uint)images.Length, pImages);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void PipelineBarrier2(VkDependencyInfo* dependency)
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdPipelineBarrier2(enc, 0, handle, dependency);
                }
                while (connection.Retry());
                connection.Commit();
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

        public void ClearColorImage(IGpuObject image, VkImageLayout layout, VkClearColorValue* color, ReadOnlySpan<VkImageSubresourceRange> ranges)
        {
            ulong id = image.Handle;
            fixed (VkImageSubresourceRange* pRanges = ranges)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdClearColorImage(enc, 0, handle, id, layout, color, (uint)ranges.Length, pRanges);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void CopyBufferToImage(IGpuObject source, IGpuObject destination, VkImageLayout layout, ReadOnlySpan<VkBufferImageCopy> regions)
        {
            ulong sourceId = source.Handle, destinationId = destination.Handle;
            fixed (VkBufferImageCopy* pRegions = regions)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdCopyBufferToImage(enc, 0, handle, sourceId, destinationId, layout, (uint)regions.Length, pRegions);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void CopyImageToBuffer(IGpuObject source, VkImageLayout layout, IGpuObject destination, ReadOnlySpan<VkBufferImageCopy> regions)
        {
            ulong sourceId = source.Handle, destinationId = destination.Handle;
            fixed (VkBufferImageCopy* pRegions = regions)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdCopyImageToBuffer(enc, 0, handle, sourceId, layout, destinationId, (uint)regions.Length, pRegions);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void CopyImage(IGpuObject source, VkImageLayout sourceLayout, IGpuObject destination, VkImageLayout destinationLayout, ReadOnlySpan<VkImageCopy> regions)
        {
            ulong sourceId = source.Handle, destinationId = destination.Handle;
            fixed (VkImageCopy* pRegions = regions)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdCopyImage(enc, 0, handle, sourceId, sourceLayout, destinationId, destinationLayout, (uint)regions.Length, pRegions);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void BeginRendering(VkRenderingInfo* info)
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdBeginRendering(enc, 0, handle, info);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void EndRendering()
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdEndRendering(enc, 0, handle);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void SetViewports(uint first, ReadOnlySpan<VkViewport> viewports)
        {
            fixed (VkViewport* pViewports = viewports)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdSetViewport(enc, 0, handle, first, (uint)viewports.Length, pViewports);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void SetScissors(uint first, ReadOnlySpan<VkRect2D> scissors)
        {
            fixed (VkRect2D* pScissors = scissors)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdSetScissor(enc, 0, handle, first, (uint)scissors.Length, pScissors);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void BindVertexBuffers(uint firstBinding, ReadOnlySpan<IGpuObject> buffers, ReadOnlySpan<ulong> offsets)
        {
            ulong* ids = stackalloc ulong[buffers.Length];
            for (int i = 0; i < buffers.Length; i++)
                ids[i] = buffers[i].Handle;
            fixed (ulong* pOffsets = offsets)
            {
                lock (connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = connection.Begin(reply: false);
                        vn_encode_vkCmdBindVertexBuffers(enc, 0, handle, firstBinding, (uint)buffers.Length, ids, pOffsets);
                    }
                    while (connection.Retry());
                    connection.Commit();
                }
            }
        }

        public void BindIndexBuffer(IGpuObject buffer, ulong offset, VkIndexType type)
        {
            ulong id = buffer.Handle;
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdBindIndexBuffer(enc, 0, handle, id, offset, type);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void Draw(uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance)
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdDraw(enc, 0, handle, vertexCount, instanceCount, firstVertex, firstInstance);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void DrawIndexed(uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance)
        {
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdDrawIndexed(enc, 0, handle, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void ResetQueryPool(IGpuObject pool, uint firstQuery, uint queryCount)
        {
            ulong id = pool.Handle;
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdResetQueryPool(enc, 0, handle, id, firstQuery, queryCount);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }

        public void WriteTimestamp(uint stage, IGpuObject pool, uint query)
        {
            ulong id = pool.Handle;
            lock (connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = connection.Begin(reply: false);
                    vn_encode_vkCmdWriteTimestamp(enc, 0, handle, (VkPipelineStageFlagBits)stage, id, query);
                }
                while (connection.Retry());
                connection.Commit();
            }
        }
    }
}

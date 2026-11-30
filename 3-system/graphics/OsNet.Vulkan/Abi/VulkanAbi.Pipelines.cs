using System;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;
using Buffer = OsNet.Vulkan.FrontEnd.Buffer;

namespace OsNet.Vulkan.Abi
{
    public static unsafe partial class VulkanAbi
    {
        private const uint SpirvMagic = 0x07230203;
        /// <summary>Binding numbers a set layout may use: enough for any compute shader, and a bounded table per layout.</summary>
        private const uint MaxBinding = 64;

        /// <summary>Descriptor writes as the backend gets them, with the members their type ignores cleared; per thread, as vkUpdateDescriptorSets is not synchronised per device.</summary>
        [ThreadStatic]
        private static VkWriteDescriptorSet[] t_writes;

        /// <summary>The image writes' infos, copied once from the app and checked and cleared in the copy.</summary>
        [ThreadStatic]
        private static VkDescriptorImageInfo[] t_imageInfos;

        /// <summary>Image descriptors one vkUpdateDescriptorSets may write: bounds the scratch a call can make the front end allocate.</summary>
        private const int MaxImageInfosPerUpdate = 1 << 16;

        private static bool IsBufferDescriptor(VkDescriptorType type) => type is VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER or VkDescriptorType.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER
            or VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC or VkDescriptorType.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC;

        /// <summary>Input attachments are not among them: they need render passes (or dynamic rendering local read), which the front end lacks.</summary>
        private static bool IsImageDescriptor(VkDescriptorType type) => type is VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER or VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER
            or VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;

        private static bool HasSampler(VkDescriptorType type) => type is VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER or VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;

        // ---- descriptors ----

        public static VkResult vkCreateDescriptorSetLayout(nint device, VkDescriptorSetLayoutCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pSetLayout)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pSetLayout == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO
                    || pCreateInfo->flags != 0 || (pCreateInfo->bindingCount != 0 && pCreateInfo->pBindings == null) || pCreateInfo->bindingCount > MaxBinding)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                uint size = 0;
                for (uint i = 0; i < pCreateInfo->bindingCount; i++)
                {
                    VkDescriptorSetLayoutBinding* binding = &pCreateInfo->pBindings[i];
                    if (binding->binding >= MaxBinding || !(IsBufferDescriptor(binding->descriptorType) || IsImageDescriptor(binding->descriptorType)))
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    if (HasSampler(binding->descriptorType) && binding->pImmutableSamplers != null)
                    {
                        for (uint s = 0; s < binding->descriptorCount; s++)
                        {
                            if (ChildOf<Sampler>(target, binding->pImmutableSamplers[s]) == null)
                                return VkResult.VK_ERROR_VALIDATION_FAILED;
                        }
                    }
                    size = Math.Max(size, binding->binding + 1);
                }
                var types = new VkDescriptorType[size];
                var counts = new uint[size];
                var immutable = new bool[size];
                for (uint i = 0; i < pCreateInfo->bindingCount; i++)
                {
                    VkDescriptorSetLayoutBinding* binding = &pCreateInfo->pBindings[i];
                    if (counts[binding->binding] != 0)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    types[binding->binding] = binding->descriptorType;
                    counts[binding->binding] = binding->descriptorCount;
                    immutable[binding->binding] = HasSampler(binding->descriptorType) && binding->pImmutableSamplers != null && binding->descriptorCount != 0;
                }
                var layout = new DescriptorSetLayout(target, types, counts, immutable);
                Driver.Add(layout);
                try
                {
                    // pImmutableSamplers is ignored for types without a sampler, and Venus would follow it.
                    VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[(int)pCreateInfo->bindingCount];
                    for (uint i = 0; i < pCreateInfo->bindingCount; i++)
                    {
                        bindings[i] = pCreateInfo->pBindings[i];
                        if (!HasSampler(bindings[i].descriptorType))
                            bindings[i].pImmutableSamplers = null;
                    }
                    VkDescriptorSetLayoutCreateInfo info = *pCreateInfo;
                    info.pNext = null;                  // binding flags: none
                    info.pBindings = pCreateInfo->bindingCount != 0 ? bindings : null;
                    layout.Backend = target.Backend.CreateDescriptorSetLayout(&info, layout.Handle);
                }
                catch
                {
                    Driver.Remove(layout);
                    throw;
                }
                *pSetLayout = layout.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyDescriptorSetLayout(nint device, ulong descriptorSetLayout, VkAllocationCallbacks* pAllocator)
            => DestroyChild<DescriptorSetLayout>(device, descriptorSetLayout, nameof(vkDestroyDescriptorSetLayout));

        public static VkResult vkCreateDescriptorPool(nint device, VkDescriptorPoolCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pDescriptorPool)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pDescriptorPool == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO
                    || pCreateInfo->maxSets == 0 || (pCreateInfo->poolSizeCount != 0 && pCreateInfo->pPoolSizes == null))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var pool = new DescriptorPool(target, pCreateInfo->flags);
                Driver.Add(pool);
                try
                {
                    VkDescriptorPoolCreateInfo info = *pCreateInfo;
                    info.pNext = null;
                    pool.Backend = target.Backend.CreateDescriptorPool(&info, pool.Handle);
                }
                catch
                {
                    Driver.Remove(pool);
                    throw;
                }
                *pDescriptorPool = pool.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyDescriptorPool(nint device, ulong descriptorPool, VkAllocationCallbacks* pAllocator)
        {
            Device target = Driver?.Get<Device>((ulong)device);
            DescriptorPool pool = target != null ? ChildOf<DescriptorPool>(target, descriptorPool) : null;
            if (pool != null)
                ForgetSets(pool);
            DestroyChild<DescriptorPool>(device, descriptorPool, nameof(vkDestroyDescriptorPool));
        }

        private static void ForgetSets(DescriptorPool pool)
        {
            DescriptorSet[] sets;
            lock (pool.Instance.Lock)
            {
                sets = pool.Sets.ToArray();
                pool.Sets.Clear();
            }
            foreach (DescriptorSet set in sets)
                Driver.Remove(set);
        }

        public static VkResult vkResetDescriptorPool(nint device, ulong descriptorPool, uint flags)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                DescriptorPool pool = ChildOf<DescriptorPool>(target, descriptorPool);
                if (pool == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                ForgetSets(pool);
                target.Backend.ResetDescriptorPool(pool.Backend);
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkAllocateDescriptorSets(nint device, VkDescriptorSetAllocateInfo* pAllocateInfo, ulong* pDescriptorSets)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pAllocateInfo == null || pDescriptorSets == null || pAllocateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO
                    || pAllocateInfo->descriptorSetCount == 0 || pAllocateInfo->pSetLayouts == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                DescriptorPool pool = ChildOf<DescriptorPool>(target, pAllocateInfo->descriptorPool);
                if (pool == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                int count = (int)pAllocateInfo->descriptorSetCount;
                var sets = new DescriptorSet[count];
                for (int i = 0; i < count; i++)
                {
                    DescriptorSetLayout layout = ChildOf<DescriptorSetLayout>(target, pAllocateInfo->pSetLayouts[i]);
                    if (layout == null)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    sets[i] = new DescriptorSet(pool, layout);
                }
                var handles = new ulong[count];
                for (int i = 0; i < count; i++)
                    handles[i] = Driver.Add(sets[i]);
                var backends = new IGpuObject[count];
                try
                {
                    VkDescriptorSetAllocateInfo info = *pAllocateInfo;
                    info.pNext = null;                  // variable descriptor counts: none in V3
                    target.Backend.AllocateDescriptorSets(&info, handles, backends);
                }
                catch
                {
                    foreach (DescriptorSet set in sets)
                        Driver.Remove(set);
                    throw;
                }
                lock (pool.Instance.Lock)
                {
                    for (int i = 0; i < count; i++)
                    {
                        sets[i].Backend = backends[i];
                        pool.Sets.Add(sets[i]);
                        pDescriptorSets[i] = handles[i];
                    }
                }
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkFreeDescriptorSets(nint device, ulong descriptorPool, uint descriptorSetCount, ulong* pDescriptorSets)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                DescriptorPool pool = ChildOf<DescriptorPool>(target, descriptorPool);
                if (pool == null || (pool.Flags & (uint)VkDescriptorPoolCreateFlagBits.VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT) == 0
                    || (descriptorSetCount != 0 && pDescriptorSets == null))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                for (uint i = 0; i < descriptorSetCount; i++)
                {
                    DescriptorSet set = pDescriptorSets[i] == 0 ? null : ChildOf<DescriptorSet>(target, pDescriptorSets[i]);
                    if (pDescriptorSets[i] != 0 && (set == null || set.Pool != pool))
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                }
                target.Backend.FreeDescriptorSets(pool.Backend, new ReadOnlySpan<ulong>(pDescriptorSets, (int)descriptorSetCount));
                for (uint i = 0; i < descriptorSetCount; i++)
                {
                    DescriptorSet set = pDescriptorSets[i] == 0 ? null : ChildOf<DescriptorSet>(target, pDescriptorSets[i]);
                    if (set == null)
                        continue;
                    lock (pool.Instance.Lock)
                        pool.Sets.Remove(set);
                    Driver.Remove(set);
                }
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>
        /// Checks every write against its set's layout and the objects it names, then hands the backend copies whose
        /// members the descriptor type ignores are null (or VK_NULL_HANDLE): the spec lets an app leave garbage there,
        /// and Venus would follow it.
        /// </summary>
        /// <remarks>
        /// Each write, and each image write's infos, is read from the app once into scratch and checked there: the app
        /// may change its arrays meanwhile from another thread. Buffer infos are checked in place (V3's rule).
        /// </remarks>
        public static void vkUpdateDescriptorSets(nint device, uint descriptorWriteCount, VkWriteDescriptorSet* pDescriptorWrites, uint descriptorCopyCount, VkCopyDescriptorSet* pDescriptorCopies)
        {
            Device target = DeviceOf(device);
            if (target == null || (descriptorWriteCount != 0 && pDescriptorWrites == null) || (descriptorCopyCount != 0 && pDescriptorCopies == null))
            {
                Driver?.Invalid("vkUpdateDescriptorSets of an unknown device or without its arrays");
                return;
            }
            VkWriteDescriptorSet[] writes = t_writes;
            if (writes == null || writes.Length < descriptorWriteCount)
                t_writes = writes = new VkWriteDescriptorSet[Math.Max(descriptorWriteCount, 16)];
            long imageCount = 0;
            for (uint i = 0; i < descriptorWriteCount; i++)
            {
                VkWriteDescriptorSet write = pDescriptorWrites[i];
                if (!ValidTarget(target, &write))
                {
                    Driver.Invalid("vkUpdateDescriptorSets with an invalid write");
                    return;
                }
                if (IsImageDescriptor(write.descriptorType))
                    imageCount += write.descriptorCount;
                writes[i] = write;
            }
            if (imageCount > MaxImageInfosPerUpdate)
            {
                Driver.Invalid("vkUpdateDescriptorSets with more image descriptors than " + MaxImageInfosPerUpdate);
                return;
            }
            VkDescriptorImageInfo[] images = t_imageInfos;
            if (images == null || images.Length < imageCount)
                t_imageInfos = images = new VkDescriptorImageInfo[Math.Max((int)imageCount, 16)];
            fixed (VkDescriptorImageInfo* imageInfos = images)
            fixed (VkWriteDescriptorSet* snapshot = writes)
            {
                VkDescriptorImageInfo* next = imageInfos;
                for (uint i = 0; i < descriptorWriteCount; i++)
                {
                    VkWriteDescriptorSet* write = &snapshot[i];
                    write->pNext = null;
                    write->pTexelBufferView = null;
                    bool valid;
                    if (IsImageDescriptor(write->descriptorType))
                    {
                        // The set may have gone since ValidTarget: freeing it now is the app's race, not a crash of the front end.
                        DescriptorSet set = ChildOf<DescriptorSet>(target, write->dstSet);
                        valid = set != null && write->pImageInfo != null;
                        if (valid)
                        {
                            int count = (int)write->descriptorCount;
                            new ReadOnlySpan<VkDescriptorImageInfo>(write->pImageInfo, count).CopyTo(new Span<VkDescriptorImageInfo>(next, count));
                            write->pImageInfo = next;
                            write->pBufferInfo = null;
                            next += count;
                            valid = ValidImageWrite(target, set.Layout, write);
                        }
                    }
                    else
                    {
                        write->pImageInfo = null;
                        valid = ValidBufferWrite(target, write);
                    }
                    if (!valid)
                    {
                        Driver.Invalid("vkUpdateDescriptorSets with an invalid write");
                        return;
                    }
                }
                if (!ValidCopies(target, descriptorCopyCount, pDescriptorCopies))
                {
                    Driver.Invalid("vkUpdateDescriptorSets with an invalid copy");
                    return;
                }
                try
                {
                    target.Backend.UpdateDescriptorSets(new ReadOnlySpan<VkWriteDescriptorSet>(writes, 0, (int)descriptorWriteCount),
                        new ReadOnlySpan<VkCopyDescriptorSet>(pDescriptorCopies, (int)descriptorCopyCount));
                }
                catch (Exception e)
                {
                    Ignored(nameof(vkUpdateDescriptorSets), e);
                }
            }
        }

        private static bool ValidCopies(Device target, uint descriptorCopyCount, VkCopyDescriptorSet* pDescriptorCopies)
        {
            for (uint i = 0; i < descriptorCopyCount; i++)
            {
                VkCopyDescriptorSet* copy = &pDescriptorCopies[i];
                DescriptorSet source = ChildOf<DescriptorSet>(target, copy->srcSet);
                DescriptorSet destination = ChildOf<DescriptorSet>(target, copy->dstSet);
                if (copy->sType != VkStructureType.VK_STRUCTURE_TYPE_COPY_DESCRIPTOR_SET || source == null || destination == null
                    || !InBinding(source.Layout, copy->srcBinding, copy->srcArrayElement, copy->descriptorCount)
                    || !InBinding(destination.Layout, copy->dstBinding, copy->dstArrayElement, copy->descriptorCount)
                    || source.Layout.Types[copy->srcBinding] != destination.Layout.Types[copy->dstBinding]
                    || (destination.Layout.Types[copy->dstBinding] == VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER && destination.Layout.ImmutableSamplers[copy->dstBinding]))
                    return false;
            }
            return true;
        }

        private static bool InBinding(DescriptorSetLayout layout, uint binding, uint element, uint count)
            => binding < layout.Counts.Length && count != 0 && element < layout.Counts[binding] && count <= layout.Counts[binding] - element;

        /// <summary>The write's set, binding range and type agree with the set's layout.</summary>
        private static bool ValidTarget(Device device, VkWriteDescriptorSet* write)
        {
            if (write->sType != VkStructureType.VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET
                || !(IsBufferDescriptor(write->descriptorType) || IsImageDescriptor(write->descriptorType)))
                return false;
            DescriptorSet set = ChildOf<DescriptorSet>(device, write->dstSet);
            return set != null && InBinding(set.Layout, write->dstBinding, write->dstArrayElement, write->descriptorCount)
                   && set.Layout.Types[write->dstBinding] == write->descriptorType;
        }

        private static bool ValidBufferWrite(Device device, VkWriteDescriptorSet* write)
        {
            if (write->pBufferInfo == null)
                return false;
            for (uint i = 0; i < write->descriptorCount; i++)
            {
                VkDescriptorBufferInfo* info = &write->pBufferInfo[i];
                Buffer buffer = ChildOf<Buffer>(device, info->buffer);
                if (buffer == null || info->offset >= buffer.Size
                    || (info->range != VkConstants.VK_WHOLE_SIZE && (info->range == 0 || info->range > buffer.Size - info->offset)))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Checks the write's image infos (the front end's own copy) and clears what its type ignores: the image of a
        /// sampler, the sampler of an image, and a sampler the binding's immutable samplers replace. Samplers must be the
        /// device's; views must be of the device's images, with the usage their type needs, in a layout it may be read
        /// (or, for storage, written) in.
        /// </summary>
        private static bool ValidImageWrite(Device device, DescriptorSetLayout layout, VkWriteDescriptorSet* write)
        {
            VkDescriptorType type = write->descriptorType;
            bool immutable = layout.ImmutableSamplers[write->dstBinding];
            if (type == VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER && immutable)
                return false;
            bool sampler = HasSampler(type) && !immutable, image = type != VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER;
            bool storage = type == VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
            uint usage = (uint)(storage ? VkImageUsageFlagBits.VK_IMAGE_USAGE_STORAGE_BIT : VkImageUsageFlagBits.VK_IMAGE_USAGE_SAMPLED_BIT);
            for (uint i = 0; i < write->descriptorCount; i++)
            {
                VkDescriptorImageInfo* info = &write->pImageInfo[i];
                if (!sampler)
                    info->sampler = 0;
                else if (ChildOf<Sampler>(device, info->sampler) == null)
                    return false;
                if (!image)
                {
                    info->imageView = 0;
                    info->imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED;
                    continue;
                }
                ImageView view = ChildOf<ImageView>(device, info->imageView);
                if (view == null || (view.Image.Usage & usage) == 0
                    || !(storage ? info->imageLayout == VkImageLayout.VK_IMAGE_LAYOUT_GENERAL : IsReadLayout(info->imageLayout)))
                    return false;
            }
            return true;
        }

        private static bool IsReadLayout(VkImageLayout layout) => layout is VkImageLayout.VK_IMAGE_LAYOUT_GENERAL or VkImageLayout.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL
            or VkImageLayout.VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL or VkImageLayout.VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
            or VkImageLayout.VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL or VkImageLayout.VK_IMAGE_LAYOUT_STENCIL_READ_ONLY_OPTIMAL
            or VkImageLayout.VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_STENCIL_ATTACHMENT_OPTIMAL or VkImageLayout.VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_STENCIL_READ_ONLY_OPTIMAL;

        // ---- pipelines ----

        public static VkResult vkCreatePipelineLayout(nint device, VkPipelineLayoutCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pPipelineLayout)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pPipelineLayout == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO
                    || (pCreateInfo->setLayoutCount != 0 && pCreateInfo->pSetLayouts == null)
                    || (pCreateInfo->pushConstantRangeCount != 0 && pCreateInfo->pPushConstantRanges == null))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                for (uint i = 0; i < pCreateInfo->setLayoutCount; i++)
                {
                    if (ChildOf<DescriptorSetLayout>(target, pCreateInfo->pSetLayouts[i]) == null)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                }
                uint pushBytes = 0;
                for (uint i = 0; i < pCreateInfo->pushConstantRangeCount; i++)
                {
                    VkPushConstantRange* range = &pCreateInfo->pPushConstantRanges[i];
                    if (range->size == 0 || range->offset % 4 != 0 || range->size % 4 != 0 || range->stageFlags == 0 || range->offset + (ulong)range->size > 4096)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    pushBytes = Math.Max(pushBytes, range->offset + range->size);
                }
                var layout = new PipelineLayout(target, pCreateInfo->setLayoutCount, pushBytes);
                Driver.Add(layout);
                try
                {
                    VkPipelineLayoutCreateInfo info = *pCreateInfo;
                    info.pNext = null;
                    layout.Backend = target.Backend.CreatePipelineLayout(&info, layout.Handle);
                }
                catch
                {
                    Driver.Remove(layout);
                    throw;
                }
                *pPipelineLayout = layout.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyPipelineLayout(nint device, ulong pipelineLayout, VkAllocationCallbacks* pAllocator)
            => DestroyChild<PipelineLayout>(device, pipelineLayout, nameof(vkDestroyPipelineLayout));

        public static VkResult vkCreateShaderModule(nint device, VkShaderModuleCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pShaderModule)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pShaderModule == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO
                    || pCreateInfo->codeSize < 20 || pCreateInfo->codeSize % 4 != 0 || pCreateInfo->pCode == null || pCreateInfo->pCode[0] != SpirvMagic)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var module = new ShaderModule(target);
                Driver.Add(module);
                try
                {
                    VkShaderModuleCreateInfo info = *pCreateInfo;
                    info.pNext = null;
                    module.Backend = target.Backend.CreateShaderModule(&info, module.Handle);
                }
                catch
                {
                    Driver.Remove(module);
                    throw;
                }
                *pShaderModule = module.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyShaderModule(nint device, ulong shaderModule, VkAllocationCallbacks* pAllocator)
            => DestroyChild<ShaderModule>(device, shaderModule, nameof(vkDestroyShaderModule));

        /// <summary>No pipeline caches in V3: <paramref name="pipelineCache"/> must be VK_NULL_HANDLE.</summary>
        public static VkResult vkCreateComputePipelines(nint device, ulong pipelineCache, uint createInfoCount, VkComputePipelineCreateInfo* pCreateInfos, VkAllocationCallbacks* pAllocator, ulong* pPipelines)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pipelineCache != 0 || createInfoCount == 0 || pCreateInfos == null || pPipelines == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                for (uint i = 0; i < createInfoCount; i++)
                {
                    VkComputePipelineCreateInfo* info = &pCreateInfos[i];
                    VkPipelineShaderStageCreateInfo* stage = &info->stage;
                    if (info->sType != VkStructureType.VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO
                        || stage->sType != VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO
                        || stage->stage != VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT || stage->pName == null
                        || ChildOf<ShaderModule>(target, stage->module) == null || ChildOf<PipelineLayout>(target, info->layout) == null
                        || (info->basePipelineHandle != 0 && ChildOf<Pipeline>(target, info->basePipelineHandle) == null))
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    pPipelines[i] = 0;
                }
                for (uint i = 0; i < createInfoCount; i++)
                {
                    var pipeline = new Pipeline(target, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_COMPUTE);
                    Driver.Add(pipeline);
                    try
                    {
                        VkComputePipelineCreateInfo info = pCreateInfos[i];
                        info.pNext = null;
                        info.stage.pNext = null;        // required subgroup sizes, module identifiers: none in V3
                        pipeline.Backend = target.Backend.CreateComputePipeline(&info, pipeline.Handle);
                    }
                    catch
                    {
                        Driver.Remove(pipeline);
                        throw;
                    }
                    pPipelines[i] = pipeline.Handle;
                }
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyPipeline(nint device, ulong pipeline, VkAllocationCallbacks* pAllocator)
            => DestroyChild<Pipeline>(device, pipeline, nameof(vkDestroyPipeline));

        // ---- command pools and buffers ----

        public static VkResult vkCreateCommandPool(nint device, VkCommandPoolCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pCommandPool)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pCommandPool == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO
                    || pCreateInfo->queueFamilyIndex >= target.PhysicalDevice.QueueFamilies.Length)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var pool = new CommandPool(target, pCreateInfo->flags, pCreateInfo->queueFamilyIndex);
                Driver.Add(pool);
                try
                {
                    VkCommandPoolCreateInfo info = *pCreateInfo;
                    info.pNext = null;
                    pool.Backend = target.Backend.CreateCommandPool(&info, pool.Handle);
                }
                catch
                {
                    Driver.Remove(pool);
                    throw;
                }
                *pCommandPool = pool.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyCommandPool(nint device, ulong commandPool, VkAllocationCallbacks* pAllocator)
        {
            Device target = Driver?.Get<Device>((ulong)device);
            CommandPool pool = target != null ? ChildOf<CommandPool>(target, commandPool) : null;
            if (pool != null)
            {
                CommandBuffer[] buffers;
                lock (pool.Instance.Lock)
                {
                    buffers = pool.Buffers.ToArray();
                    pool.Buffers.Clear();
                }
                foreach (CommandBuffer buffer in buffers)
                    Driver.Remove(buffer);
            }
            DestroyChild<CommandPool>(device, commandPool, nameof(vkDestroyCommandPool));
        }

        public static VkResult vkResetCommandPool(nint device, ulong commandPool, uint flags)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                CommandPool pool = ChildOf<CommandPool>(target, commandPool);
                if (pool == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                target.Backend.ResetCommandPool(pool.Backend, flags);
                lock (pool.Instance.Lock)
                {
                    foreach (CommandBuffer buffer in pool.Buffers)
                    {
                        buffer.State = CommandBufferState.Initial;
                        buffer.RecordingFailed = false;
                    }
                }
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkAllocateCommandBuffers(nint device, VkCommandBufferAllocateInfo* pAllocateInfo, nint* pCommandBuffers)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pAllocateInfo == null || pCommandBuffers == null || pAllocateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO
                    || pAllocateInfo->commandBufferCount == 0)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                CommandPool pool = ChildOf<CommandPool>(target, pAllocateInfo->commandPool);
                if (pool == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                int count = (int)pAllocateInfo->commandBufferCount;
                var buffers = new CommandBuffer[count];
                var handles = new ulong[count];
                for (int i = 0; i < count; i++)
                {
                    buffers[i] = new CommandBuffer(pool, pAllocateInfo->level);
                    handles[i] = Driver.Add(buffers[i]);
                }
                var backends = new IGpuCommandBuffer[count];
                try
                {
                    VkCommandBufferAllocateInfo info = *pAllocateInfo;
                    info.pNext = null;
                    target.Backend.AllocateCommandBuffers(&info, handles, backends);
                }
                catch
                {
                    foreach (CommandBuffer buffer in buffers)
                        Driver.Remove(buffer);
                    throw;
                }
                lock (pool.Instance.Lock)
                {
                    for (int i = 0; i < count; i++)
                    {
                        buffers[i].Backend = backends[i];
                        pool.Buffers.Add(buffers[i]);
                        pCommandBuffers[i] = (nint)handles[i];
                    }
                }
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkFreeCommandBuffers(nint device, ulong commandPool, uint commandBufferCount, nint* pCommandBuffers)
        {
            Device target = Driver?.Get<Device>((ulong)device);
            CommandPool pool = target != null ? ChildOf<CommandPool>(target, commandPool) : null;
            if (pool == null || (commandBufferCount != 0 && pCommandBuffers == null))
            {
                Driver?.UnknownDestroyed();
                return;
            }
            Span<ulong> handles = commandBufferCount <= 64 ? stackalloc ulong[(int)commandBufferCount] : new ulong[commandBufferCount];
            int count = 0;
            for (uint i = 0; i < commandBufferCount; i++)
            {
                CommandBuffer buffer = Driver.Get<CommandBuffer>((ulong)pCommandBuffers[i]);
                if (buffer == null || buffer.Pool != pool)
                    continue;
                handles[count++] = buffer.Handle;
                lock (pool.Instance.Lock)
                    pool.Buffers.Remove(buffer);
                Driver.Remove(buffer);
            }
            if (target.Instance.IsLost || count == 0)
                return;
            try
            {
                target.Backend.FreeCommandBuffers(pool.Backend, handles[..count]);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkFreeCommandBuffers), e);
            }
        }

        public static VkResult vkBeginCommandBuffer(nint commandBuffer, VkCommandBufferBeginInfo* pBeginInfo)
        {
            try
            {
                CommandBuffer buffer = Driver?.Get<CommandBuffer>((ulong)commandBuffer);
                if (buffer == null || buffer.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pBeginInfo == null || pBeginInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO || buffer.State == CommandBufferState.Recording
                    || (buffer.State != CommandBufferState.Initial && (buffer.Pool.Flags & (uint)VkCommandPoolCreateFlagBits.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT) == 0))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                VkCommandBufferBeginInfo info = *pBeginInfo;
                info.pNext = null;
                info.pInheritanceInfo = null;           // primary command buffers only
                buffer.Backend.Begin(&info);
                buffer.State = CommandBufferState.Recording;
                buffer.RecordingFailed = false;
                buffer.Rendering = false;
                buffer.GraphicsBound = false;
                buffer.OneTimeSubmit = (info.flags & (uint)VkCommandBufferUsageFlagBits.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT) != 0;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkEndCommandBuffer(nint commandBuffer)
        {
            try
            {
                CommandBuffer buffer = Driver?.Get<CommandBuffer>((ulong)commandBuffer);
                if (buffer == null || buffer.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (buffer.State != CommandBufferState.Recording)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                if (buffer.Rendering)
                {
                    buffer.Backend.EndRendering();      // keep the host's recording well formed; the recording fails anyway
                    buffer.Rendering = false;
                    buffer.RecordingFailed = true;
                }
                buffer.Backend.End();
                buffer.State = buffer.RecordingFailed ? CommandBufferState.Invalid : CommandBufferState.Executable;
                return buffer.RecordingFailed ? VkResult.VK_ERROR_VALIDATION_FAILED : VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkResetCommandBuffer(nint commandBuffer, uint flags)
        {
            try
            {
                CommandBuffer buffer = Driver?.Get<CommandBuffer>((ulong)commandBuffer);
                if (buffer == null || buffer.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if ((buffer.Pool.Flags & (uint)VkCommandPoolCreateFlagBits.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT) == 0)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                buffer.Backend.Reset(flags);
                buffer.State = CommandBufferState.Initial;
                buffer.RecordingFailed = false;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        // ---- recording ----

        /// <summary>The command buffer a vkCmd* call records into, if it is recording; an invalid call fails the recording instead.</summary>
        /// <remarks>
        /// Device loss is not asked about per command (an interface call into the session each time): recording into a
        /// lost device fails in the backend, which fails the recording, and vkEndCommandBuffer reports the loss.
        /// </remarks>
        private static CommandBuffer Recording(nint handle, string function)
        {
            CommandBuffer buffer = Driver?.Get<CommandBuffer>((ulong)handle);
            if (buffer == null)
                return null;
            if (buffer.State == CommandBufferState.Recording)
                return buffer;
            Driver.Invalid(function + " outside recording");
            return null;
        }

        private static void Refuse(CommandBuffer buffer, string function)
        {
            buffer.RecordingFailed = true;
            Driver.Invalid(function + " with an invalid argument");
        }

        private static void Record(CommandBuffer buffer, string function, Exception e)
        {
            buffer.RecordingFailed = true;
            Ignored(function, e);
        }

        public static void vkCmdBindPipeline(nint commandBuffer, VkPipelineBindPoint pipelineBindPoint, ulong pipeline)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdBindPipeline));
            if (buffer == null)
                return;
            Pipeline target = ChildOf<Pipeline>(buffer.Device, pipeline);
            if (target == null || target.BindPoint != pipelineBindPoint)
            {
                Refuse(buffer, nameof(vkCmdBindPipeline));
                return;
            }
            try
            {
                buffer.Backend.BindPipeline(pipelineBindPoint, target.Backend);
                if (pipelineBindPoint == VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_GRAPHICS)
                    buffer.GraphicsBound = true;
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdBindPipeline), e);
            }
        }

        public static void vkCmdBindDescriptorSets(nint commandBuffer, VkPipelineBindPoint pipelineBindPoint, ulong layout, uint firstSet, uint descriptorSetCount,
            ulong* pDescriptorSets, uint dynamicOffsetCount, uint* pDynamicOffsets)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdBindDescriptorSets));
            if (buffer == null)
                return;
            PipelineLayout pipelineLayout = ChildOf<PipelineLayout>(buffer.Device, layout);
            bool valid = pipelineLayout != null && pipelineLayout.Backend != null && descriptorSetCount != 0 && pDescriptorSets != null
                         && firstSet + (ulong)descriptorSetCount <= pipelineLayout.SetCount && (dynamicOffsetCount == 0 || pDynamicOffsets != null);
            if (valid && buffer.Sets.Length < descriptorSetCount)
                buffer.Sets = new IGpuObject[descriptorSetCount];
            IGpuObject[] sets = buffer.Sets;
            for (uint i = 0; valid && i < descriptorSetCount; i++)
                valid = (sets[i] = ChildOf<DescriptorSet>(buffer.Device, pDescriptorSets[i])?.Backend) != null;
            try
            {
                if (valid)
                    buffer.Backend.BindDescriptorSets(pipelineBindPoint, pipelineLayout.Backend, firstSet, new ReadOnlySpan<IGpuObject>(sets, 0, (int)descriptorSetCount),
                        new ReadOnlySpan<uint>(pDynamicOffsets, (int)dynamicOffsetCount));
                else
                    Refuse(buffer, nameof(vkCmdBindDescriptorSets));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdBindDescriptorSets), e);
            }
            finally
            {
                Array.Clear(sets);
            }
        }

        public static void vkCmdPushConstants(nint commandBuffer, ulong layout, uint stageFlags, uint offset, uint size, void* pValues)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdPushConstants));
            if (buffer == null)
                return;
            PipelineLayout pipelineLayout = ChildOf<PipelineLayout>(buffer.Device, layout);
            if (pipelineLayout == null || pValues == null || size == 0 || offset % 4 != 0 || size % 4 != 0 || offset + (ulong)size > pipelineLayout.PushConstantBytes)
            {
                Refuse(buffer, nameof(vkCmdPushConstants));
                return;
            }
            try
            {
                buffer.Backend.PushConstants(pipelineLayout.Backend, stageFlags, offset, new ReadOnlySpan<byte>(pValues, (int)size));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdPushConstants), e);
            }
        }

        public static void vkCmdDispatch(nint commandBuffer, uint groupCountX, uint groupCountY, uint groupCountZ)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdDispatch));
            if (buffer == null)
                return;
            try
            {
                buffer.Backend.Dispatch(groupCountX, groupCountY, groupCountZ);
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdDispatch), e);
            }
        }

        /// <summary>Memory, buffer and image barriers; a swapchain image's present layout becomes the host's (GENERAL).</summary>
        public static void vkCmdPipelineBarrier(nint commandBuffer, uint srcStageMask, uint dstStageMask, uint dependencyFlags, uint memoryBarrierCount,
            VkMemoryBarrier* pMemoryBarriers, uint bufferMemoryBarrierCount, VkBufferMemoryBarrier* pBufferMemoryBarriers, uint imageMemoryBarrierCount,
            VkImageMemoryBarrier* pImageMemoryBarriers)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdPipelineBarrier));
            if (buffer == null)
                return;
            bool valid = srcStageMask != 0 && dstStageMask != 0
                         && (memoryBarrierCount == 0 || pMemoryBarriers != null) && (bufferMemoryBarrierCount == 0 || pBufferMemoryBarriers != null);
            for (uint i = 0; valid && i < memoryBarrierCount; i++)
                valid = pMemoryBarriers[i].sType == VkStructureType.VK_STRUCTURE_TYPE_MEMORY_BARRIER && pMemoryBarriers[i].pNext == null;
            for (uint i = 0; valid && i < bufferMemoryBarrierCount; i++)
            {
                VkBufferMemoryBarrier* barrier = &pBufferMemoryBarriers[i];
                Buffer target = ChildOf<Buffer>(buffer.Device, barrier->buffer);
                valid = barrier->sType == VkStructureType.VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER && barrier->pNext == null && target != null
                        && barrier->offset < target.Size && (barrier->size == VkConstants.VK_WHOLE_SIZE || (barrier->size != 0 && barrier->size <= target.Size - barrier->offset));
            }
            if (!valid || !ImageBarriers(buffer, imageMemoryBarrierCount, pImageMemoryBarriers))
            {
                Refuse(buffer, nameof(vkCmdPipelineBarrier));
                return;
            }
            try
            {
                buffer.Backend.PipelineBarrier(srcStageMask, dstStageMask, dependencyFlags, new ReadOnlySpan<VkMemoryBarrier>(pMemoryBarriers, (int)memoryBarrierCount),
                    new ReadOnlySpan<VkBufferMemoryBarrier>(pBufferMemoryBarriers, (int)bufferMemoryBarrierCount),
                    new ReadOnlySpan<VkImageMemoryBarrier>(buffer.ImageBarriers, 0, (int)imageMemoryBarrierCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdPipelineBarrier), e);
            }
        }

        public static void vkCmdCopyBuffer(nint commandBuffer, ulong srcBuffer, ulong dstBuffer, uint regionCount, VkBufferCopy* pRegions)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdCopyBuffer));
            if (buffer == null)
                return;
            Buffer source = ChildOf<Buffer>(buffer.Device, srcBuffer);
            Buffer destination = ChildOf<Buffer>(buffer.Device, dstBuffer);
            bool valid = source != null && destination != null && regionCount != 0 && pRegions != null;
            for (uint i = 0; valid && i < regionCount; i++)
            {
                VkBufferCopy* region = &pRegions[i];
                valid = region->size != 0 && region->srcOffset < source.Size && region->size <= source.Size - region->srcOffset
                        && region->dstOffset < destination.Size && region->size <= destination.Size - region->dstOffset;
            }
            if (!valid)
            {
                Refuse(buffer, nameof(vkCmdCopyBuffer));
                return;
            }
            try
            {
                buffer.Backend.CopyBuffer(source.Backend, destination.Backend, new ReadOnlySpan<VkBufferCopy>(pRegions, (int)regionCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdCopyBuffer), e);
            }
        }

        public static void vkCmdFillBuffer(nint commandBuffer, ulong dstBuffer, ulong dstOffset, ulong size, uint data)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdFillBuffer));
            if (buffer == null)
                return;
            Buffer destination = ChildOf<Buffer>(buffer.Device, dstBuffer);
            if (destination == null || dstOffset % 4 != 0 || dstOffset >= destination.Size
                || (size != VkConstants.VK_WHOLE_SIZE && (size == 0 || size % 4 != 0 || size > destination.Size - dstOffset)))
            {
                Refuse(buffer, nameof(vkCmdFillBuffer));
                return;
            }
            try
            {
                buffer.Backend.FillBuffer(destination.Backend, dstOffset, size, data);
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdFillBuffer), e);
            }
        }

        public static void vkCmdUpdateBuffer(nint commandBuffer, ulong dstBuffer, ulong dstOffset, ulong dataSize, void* pData)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdUpdateBuffer));
            if (buffer == null)
                return;
            Buffer destination = ChildOf<Buffer>(buffer.Device, dstBuffer);
            if (destination == null || pData == null || dataSize == 0 || dataSize > 65536 || dataSize % 4 != 0 || dstOffset % 4 != 0
                || dstOffset >= destination.Size || dataSize > destination.Size - dstOffset)
            {
                Refuse(buffer, nameof(vkCmdUpdateBuffer));
                return;
            }
            try
            {
                buffer.Backend.UpdateBuffer(destination.Backend, dstOffset, new ReadOnlySpan<byte>(pData, (int)dataSize));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdUpdateBuffer), e);
            }
        }
    }
}

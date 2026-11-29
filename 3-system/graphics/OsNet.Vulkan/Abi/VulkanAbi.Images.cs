using System;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;
using Buffer = OsNet.Vulkan.FrontEnd.Buffer;

namespace OsNet.Vulkan.Abi
{
    public static unsafe partial class VulkanAbi
    {
        private const uint ColorAspect = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT;

        /// <summary>
        /// Bytes per texel of the uncompressed single-aspect formats copies are checked for; 0 for the rest (compressed,
        /// planar, combined depth-stencil), whose copies the front end refuses.
        /// </summary>
        internal static uint TexelBytes(VkFormat format) => (int)format switch
        {
            >= 9 and <= 15 => 1,                                // R8
            >= 2 and <= 8 or >= 16 and <= 22 or >= 70 and <= 76 or 124 => 2,     // packed 16-bit, R8G8, R16, D16
            >= 23 and <= 36 => 3,                               // R8G8B8, B8G8R8
            >= 37 and <= 69 or >= 77 and <= 83 or >= 98 and <= 100 or >= 122 and <= 123 or 125 or 126 => 4,
            >= 84 and <= 90 => 6,                               // R16G16B16
            >= 91 and <= 97 or >= 101 and <= 103 or >= 110 and <= 112 => 8,
            >= 104 and <= 106 => 12,                            // R32G32B32
            >= 107 and <= 109 or >= 113 and <= 115 => 16,
            >= 116 and <= 118 => 24,
            >= 119 and <= 121 => 32,
            _ => 0,
        };

        /// <summary>
        /// The host device has no swapchain extension: a swapchain image there is a plain image, and its present layout
        /// is GENERAL (as Mesa's Venus driver does for its WSI images).
        /// </summary>
        private static VkImageLayout HostLayout(VkImageLayout layout)
            => layout == VkImageLayout.VK_IMAGE_LAYOUT_PRESENT_SRC_KHR ? VkImageLayout.VK_IMAGE_LAYOUT_GENERAL : layout;

        private static bool InRange(Image image, in VkImageSubresourceRange range)
            => range.aspectMask != 0 && range.baseMipLevel < image.MipLevels && range.baseArrayLayer < image.ArrayLayers
               && (range.levelCount == VkConstants.VK_REMAINING_MIP_LEVELS || (range.levelCount != 0 && range.levelCount <= image.MipLevels - range.baseMipLevel))
               && (range.layerCount == VkConstants.VK_REMAINING_ARRAY_LAYERS || (range.layerCount != 0 && range.layerCount <= image.ArrayLayers - range.baseArrayLayer));

        private static bool InLayers(Image image, in VkImageSubresourceLayers layers)
            => layers.aspectMask != 0 && (layers.aspectMask & (layers.aspectMask - 1)) == 0 && layers.mipLevel < image.MipLevels
               && layers.baseArrayLayer < image.ArrayLayers && layers.layerCount != 0 && layers.layerCount <= image.ArrayLayers - layers.baseArrayLayer;

        /// <summary>A region of <paramref name="extent"/> at <paramref name="offset"/> lies inside the mip level <paramref name="layers"/> names.</summary>
        private static bool InImage(Image image, in VkImageSubresourceLayers layers, in VkOffset3D offset, in VkExtent3D extent)
        {
            if (!InLayers(image, layers) || offset.x < 0 || offset.y < 0 || offset.z < 0 || extent.width == 0 || extent.height == 0 || extent.depth == 0)
                return false;
            VkExtent3D level = image.Level(layers.mipLevel);
            return (ulong)offset.x + extent.width <= level.width && (ulong)offset.y + extent.height <= level.height && (ulong)offset.z + extent.depth <= level.depth;
        }

        /// <summary>The buffer side of a buffer-image copy fits in <paramref name="buffer"/>.</summary>
        private static bool InBuffer(Buffer buffer, Image image, in VkBufferImageCopy region)
        {
            uint texel = TexelBytes(image.Format);
            if (texel == 0 || region.bufferOffset % texel != 0 || !InImage(image, region.imageSubresource, region.imageOffset, region.imageExtent))
                return false;
            ulong rowLength = region.bufferRowLength == 0 ? region.imageExtent.width : region.bufferRowLength;
            ulong imageHeight = region.bufferImageHeight == 0 ? region.imageExtent.height : region.bufferImageHeight;
            if (rowLength < region.imageExtent.width || imageHeight < region.imageExtent.height)
                return false;
            ulong slices = (ulong)region.imageExtent.depth * region.imageSubresource.layerCount;
            ulong texels = (slices - 1) * imageHeight * rowLength + (region.imageExtent.height - 1) * rowLength + region.imageExtent.width;
            return region.bufferOffset < buffer.Size && texels <= (buffer.Size - region.bufferOffset) / texel;
        }

        // ---- formats ----

        public static VkResult vkGetPhysicalDeviceImageFormatProperties(nint physicalDevice, VkFormat format, VkImageType type, VkImageTiling tiling, uint usage, uint flags,
            VkImageFormatProperties* pImageFormatProperties)
        {
            try
            {
                PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
                if (device == null || device.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pImageFormatProperties == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                return device.Adapter.GetImageFormatProperties(format, type, tiling, usage, flags, pImageFormatProperties);
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        // ---- images and views ----

        public static VkResult vkCreateImage(nint device, VkImageCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pImage)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pImage == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO
                    || pCreateInfo->extent.width == 0 || pCreateInfo->extent.height == 0 || pCreateInfo->extent.depth == 0
                    || pCreateInfo->mipLevels == 0 || pCreateInfo->arrayLayers == 0 || pCreateInfo->usage == 0
                    || ((uint)pCreateInfo->samples & ((uint)pCreateInfo->samples - 1)) != 0 || pCreateInfo->samples == 0
                    || (pCreateInfo->sharingMode == VkSharingMode.VK_SHARING_MODE_CONCURRENT && (pCreateInfo->queueFamilyIndexCount < 2 || pCreateInfo->pQueueFamilyIndices == null)))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var image = new Image(target, *pCreateInfo);
                Driver.Add(image);
                try
                {
                    VkImageCreateInfo info = *pCreateInfo;
                    info.pNext = null;                  // external memory, format lists, modifiers: none
                    image.Backend = target.Backend.CreateImage(&info, image.Handle);
                }
                catch
                {
                    Driver.Remove(image);
                    throw;
                }
                *pImage = image.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyImage(nint device, ulong image, VkAllocationCallbacks* pAllocator)
            => DestroyChild<Image>(device, image, nameof(vkDestroyImage));

        public static void vkGetImageMemoryRequirements(nint device, ulong image, VkMemoryRequirements* pMemoryRequirements)
        {
            Device target = DeviceOf(device);
            Image child = target != null ? ChildOf<Image>(target, image) : null;
            if (child == null || pMemoryRequirements == null)
            {
                Driver?.Invalid("vkGetImageMemoryRequirements of an unknown image");
                return;
            }
            try
            {
                target.Backend.GetImageMemoryRequirements(child.Backend, pMemoryRequirements);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetImageMemoryRequirements), e);
            }
        }

        public static VkResult vkBindImageMemory(nint device, ulong image, ulong memory, ulong memoryOffset)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                Image child = ChildOf<Image>(target, image);
                DeviceMemory allocation = ChildOf<DeviceMemory>(target, memory);
                if (child == null || allocation == null || child.Memory != null || memoryOffset >= allocation.Size)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                VkMemoryRequirements requirements;
                target.Backend.GetImageMemoryRequirements(child.Backend, &requirements);
                if ((requirements.memoryTypeBits & (1u << (int)allocation.TypeIndex)) == 0
                    || (requirements.alignment != 0 && memoryOffset % requirements.alignment != 0) || requirements.size > allocation.Size - memoryOffset)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                target.Backend.BindImageMemory(child.Backend, allocation.Memory, memoryOffset);
                child.Memory = allocation;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>Linear images only, as the specification has it: an optimal image's layout is the driver's.</summary>
        public static void vkGetImageSubresourceLayout(nint device, ulong image, VkImageSubresource* pSubresource, VkSubresourceLayout* pLayout)
        {
            Device target = DeviceOf(device);
            Image child = target != null ? ChildOf<Image>(target, image) : null;
            if (child == null || pSubresource == null || pLayout == null || child.Tiling != VkImageTiling.VK_IMAGE_TILING_LINEAR
                || pSubresource->aspectMask == 0 || pSubresource->mipLevel >= child.MipLevels || pSubresource->arrayLayer >= child.ArrayLayers)
            {
                Driver?.Invalid("vkGetImageSubresourceLayout of an unknown or optimal image, or outside it");
                return;
            }
            try
            {
                target.Backend.GetImageSubresourceLayout(child.Backend, pSubresource, pLayout);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetImageSubresourceLayout), e);
            }
        }

        public static VkResult vkCreateImageView(nint device, VkImageViewCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pView)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pView == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                Image image = ChildOf<Image>(target, pCreateInfo->image);
                if (image == null || image.Memory == null || !InRange(image, pCreateInfo->subresourceRange))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var view = new ImageView(target, image);
                Driver.Add(view);
                try
                {
                    VkImageViewCreateInfo info = *pCreateInfo;
                    info.pNext = null;                  // usage subsets, sampler conversions: none
                    view.Backend = target.Backend.CreateImageView(&info, view.Handle);
                }
                catch
                {
                    Driver.Remove(view);
                    throw;
                }
                *pView = view.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyImageView(nint device, ulong imageView, VkAllocationCallbacks* pAllocator)
            => DestroyChild<ImageView>(device, imageView, nameof(vkDestroyImageView));

        // ---- samplers ----

        /// <summary>
        /// Core Vulkan 1.0 samplers: no chained structures (reduction modes, Y'CbCr conversions, custom border colours),
        /// no flags, no mirror-clamp-to-edge (a 1.2 feature) or cubic filtering.
        /// </summary>
        public static VkResult vkCreateSampler(nint device, VkSamplerCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pSampler)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pSampler == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO || pCreateInfo->pNext != null
                    || !ValidSampler(target, pCreateInfo))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var sampler = new Sampler(target);
                Driver.Add(sampler);
                try
                {
                    sampler.Backend = target.Backend.CreateSampler(pCreateInfo, sampler.Handle);
                }
                catch
                {
                    Driver.Remove(sampler);
                    throw;
                }
                *pSampler = sampler.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        private static bool ValidSampler(Device device, VkSamplerCreateInfo* info)
        {
            static bool Filter(VkFilter filter) => filter is VkFilter.VK_FILTER_NEAREST or VkFilter.VK_FILTER_LINEAR;
            static bool Address(VkSamplerAddressMode mode) => mode is >= VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_REPEAT and <= VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER;
            static bool Clamped(VkSamplerAddressMode mode) => mode is VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE or VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER;

            PhysicalDevice physical = device.PhysicalDevice;
            if (info->flags != 0 || !Filter(info->magFilter) || !Filter(info->minFilter)
                || info->mipmapMode is not (VkSamplerMipmapMode.VK_SAMPLER_MIPMAP_MODE_NEAREST or VkSamplerMipmapMode.VK_SAMPLER_MIPMAP_MODE_LINEAR)
                || !Address(info->addressModeU) || !Address(info->addressModeV) || !Address(info->addressModeW)
                || info->borderColor is < VkBorderColor.VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK or > VkBorderColor.VK_BORDER_COLOR_INT_OPAQUE_WHITE
                || !(Math.Abs(info->mipLodBias) <= physical.MaxSamplerLodBias) || !(info->minLod <= info->maxLod))
                return false;
            if (info->anisotropyEnable != 0 && (!device.SamplerAnisotropy || !(info->maxAnisotropy >= 1 && info->maxAnisotropy <= physical.MaxSamplerAnisotropy)))
                return false;
            if (info->compareEnable != 0 && info->compareOp is < VkCompareOp.VK_COMPARE_OP_NEVER or > VkCompareOp.VK_COMPARE_OP_ALWAYS)
                return false;
            return info->unnormalizedCoordinates == 0
                   || (info->minFilter == info->magFilter && info->mipmapMode == VkSamplerMipmapMode.VK_SAMPLER_MIPMAP_MODE_NEAREST && info->minLod == 0 && info->maxLod == 0
                       && Clamped(info->addressModeU) && Clamped(info->addressModeV) && info->anisotropyEnable == 0 && info->compareEnable == 0);
        }

        public static void vkDestroySampler(nint device, ulong sampler, VkAllocationCallbacks* pAllocator)
            => DestroyChild<Sampler>(device, sampler, nameof(vkDestroySampler));

        // ---- semaphores ----

        /// <summary>Binary semaphores only: a timeline semaphore is refused.</summary>
        public static VkResult vkCreateSemaphore(nint device, VkSemaphoreCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pSemaphore)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pSemaphore == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                for (var next = (VkBaseStructure*)pCreateInfo->pNext; next != null; next = (VkBaseStructure*)next->pNext)
                {
                    if (next->sType == VkStructureType.VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO
                        && ((VkSemaphoreTypeCreateInfo*)next)->semaphoreType != VkSemaphoreType.VK_SEMAPHORE_TYPE_BINARY)
                        return VkResult.VK_ERROR_FEATURE_NOT_PRESENT;
                }
                var semaphore = new Semaphore(target);
                Driver.Add(semaphore);
                try
                {
                    VkSemaphoreCreateInfo info = *pCreateInfo;
                    info.pNext = null;
                    semaphore.Backend = target.Backend.CreateSemaphore(&info, semaphore.Handle);
                }
                catch
                {
                    Driver.Remove(semaphore);
                    throw;
                }
                *pSemaphore = semaphore.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroySemaphore(nint device, ulong semaphore, VkAllocationCallbacks* pAllocator)
            => DestroyChild<Semaphore>(device, semaphore, nameof(vkDestroySemaphore));

        // ---- recording: barriers, clears, copies ----

        /// <summary>The image barriers of a vkCmdPipelineBarrier, checked and with host layouts, in the command buffer's scratch.</summary>
        private static bool ImageBarriers(CommandBuffer buffer, uint count, VkImageMemoryBarrier* barriers)
        {
            if (count == 0)
                return true;
            if (barriers == null)
                return false;
            if (buffer.ImageBarriers.Length < count)
                buffer.ImageBarriers = new VkImageMemoryBarrier[Math.Max(count, buffer.ImageBarriers.Length * 2)];
            for (uint i = 0; i < count; i++)
            {
                VkImageMemoryBarrier barrier = barriers[i];
                Image image = ChildOf<Image>(buffer.Device, barrier.image);
                if (barrier.sType != VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER || barrier.pNext != null || image == null || !InRange(image, barrier.subresourceRange))
                    return false;
                barrier.oldLayout = HostLayout(barrier.oldLayout);
                barrier.newLayout = HostLayout(barrier.newLayout);
                buffer.ImageBarriers[i] = barrier;
            }
            return true;
        }

        public static void vkCmdPipelineBarrier2(nint commandBuffer, VkDependencyInfo* pDependencyInfo)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdPipelineBarrier2));
            if (buffer == null)
                return;
            VkDependencyInfo* source = pDependencyInfo;
            bool valid = source != null && source->sType == VkStructureType.VK_STRUCTURE_TYPE_DEPENDENCY_INFO
                         && (source->memoryBarrierCount == 0 || source->pMemoryBarriers != null)
                         && (source->bufferMemoryBarrierCount == 0 || source->pBufferMemoryBarriers != null)
                         && (source->imageMemoryBarrierCount == 0 || source->pImageMemoryBarriers != null);
            for (uint i = 0; valid && i < source->memoryBarrierCount; i++)
                valid = source->pMemoryBarriers[i].sType == VkStructureType.VK_STRUCTURE_TYPE_MEMORY_BARRIER_2 && source->pMemoryBarriers[i].pNext == null;
            for (uint i = 0; valid && i < source->bufferMemoryBarrierCount; i++)
            {
                VkBufferMemoryBarrier2* barrier = &source->pBufferMemoryBarriers[i];
                Buffer target = ChildOf<Buffer>(buffer.Device, barrier->buffer);
                valid = barrier->sType == VkStructureType.VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2 && barrier->pNext == null && target != null && barrier->offset < target.Size
                        && (barrier->size == VkConstants.VK_WHOLE_SIZE || (barrier->size != 0 && barrier->size <= target.Size - barrier->offset));
            }
            if (valid && buffer.ImageBarriers2.Length < source->imageMemoryBarrierCount)
                buffer.ImageBarriers2 = new VkImageMemoryBarrier2[Math.Max(source->imageMemoryBarrierCount, buffer.ImageBarriers2.Length * 2)];
            for (uint i = 0; valid && i < source->imageMemoryBarrierCount; i++)
            {
                VkImageMemoryBarrier2 barrier = source->pImageMemoryBarriers[i];
                Image image = ChildOf<Image>(buffer.Device, barrier.image);
                valid = barrier.sType == VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2 && barrier.pNext == null && image != null && InRange(image, barrier.subresourceRange);
                barrier.oldLayout = HostLayout(barrier.oldLayout);
                barrier.newLayout = HostLayout(barrier.newLayout);
                buffer.ImageBarriers2[i] = barrier;
            }
            if (!valid)
            {
                Refuse(buffer, nameof(vkCmdPipelineBarrier2));
                return;
            }
            try
            {
                VkDependencyInfo dependency = *source;
                dependency.pNext = null;
                fixed (VkImageMemoryBarrier2* images = buffer.ImageBarriers2)
                {
                    dependency.pImageMemoryBarriers = dependency.imageMemoryBarrierCount != 0 ? images : null;
                    buffer.Backend.PipelineBarrier2(&dependency);
                }
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdPipelineBarrier2), e);
            }
        }

        public static void vkCmdClearColorImage(nint commandBuffer, ulong image, VkImageLayout imageLayout, VkClearColorValue* pColor, uint rangeCount, VkImageSubresourceRange* pRanges)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdClearColorImage));
            if (buffer == null)
                return;
            Image target = ChildOf<Image>(buffer.Device, image);
            bool valid = target != null && pColor != null && rangeCount != 0 && pRanges != null && !buffer.Rendering;
            for (uint i = 0; valid && i < rangeCount; i++)
                valid = pRanges[i].aspectMask == ColorAspect && InRange(target, pRanges[i]);
            if (!valid)
            {
                Refuse(buffer, nameof(vkCmdClearColorImage));
                return;
            }
            try
            {
                buffer.Backend.ClearColorImage(target.Backend, HostLayout(imageLayout), pColor, new ReadOnlySpan<VkImageSubresourceRange>(pRanges, (int)rangeCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdClearColorImage), e);
            }
        }

        public static void vkCmdCopyBufferToImage(nint commandBuffer, ulong srcBuffer, ulong dstImage, VkImageLayout dstImageLayout, uint regionCount, VkBufferImageCopy* pRegions)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdCopyBufferToImage));
            if (buffer == null)
                return;
            Buffer source = ChildOf<Buffer>(buffer.Device, srcBuffer);
            Image destination = ChildOf<Image>(buffer.Device, dstImage);
            bool valid = source != null && destination != null && regionCount != 0 && pRegions != null && !buffer.Rendering;
            for (uint i = 0; valid && i < regionCount; i++)
                valid = InBuffer(source, destination, pRegions[i]);
            if (!valid)
            {
                Refuse(buffer, nameof(vkCmdCopyBufferToImage));
                return;
            }
            try
            {
                buffer.Backend.CopyBufferToImage(source.Backend, destination.Backend, HostLayout(dstImageLayout), new ReadOnlySpan<VkBufferImageCopy>(pRegions, (int)regionCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdCopyBufferToImage), e);
            }
        }

        public static void vkCmdCopyImageToBuffer(nint commandBuffer, ulong srcImage, VkImageLayout srcImageLayout, ulong dstBuffer, uint regionCount, VkBufferImageCopy* pRegions)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdCopyImageToBuffer));
            if (buffer == null)
                return;
            Image source = ChildOf<Image>(buffer.Device, srcImage);
            Buffer destination = ChildOf<Buffer>(buffer.Device, dstBuffer);
            bool valid = source != null && destination != null && regionCount != 0 && pRegions != null && !buffer.Rendering;
            for (uint i = 0; valid && i < regionCount; i++)
                valid = InBuffer(destination, source, pRegions[i]);
            if (!valid)
            {
                Refuse(buffer, nameof(vkCmdCopyImageToBuffer));
                return;
            }
            try
            {
                buffer.Backend.CopyImageToBuffer(source.Backend, HostLayout(srcImageLayout), destination.Backend, new ReadOnlySpan<VkBufferImageCopy>(pRegions, (int)regionCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdCopyImageToBuffer), e);
            }
        }

        public static void vkCmdCopyImage(nint commandBuffer, ulong srcImage, VkImageLayout srcImageLayout, ulong dstImage, VkImageLayout dstImageLayout, uint regionCount, VkImageCopy* pRegions)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdCopyImage));
            if (buffer == null)
                return;
            Image source = ChildOf<Image>(buffer.Device, srcImage);
            Image destination = ChildOf<Image>(buffer.Device, dstImage);
            bool valid = source != null && destination != null && regionCount != 0 && pRegions != null && !buffer.Rendering
                         && TexelBytes(source.Format) != 0 && TexelBytes(source.Format) == TexelBytes(destination.Format);
            for (uint i = 0; valid && i < regionCount; i++)
            {
                VkImageCopy* region = &pRegions[i];
                valid = region->srcSubresource.layerCount == region->dstSubresource.layerCount
                        && InImage(source, region->srcSubresource, region->srcOffset, region->extent)
                        && InImage(destination, region->dstSubresource, region->dstOffset, region->extent);
            }
            if (!valid)
            {
                Refuse(buffer, nameof(vkCmdCopyImage));
                return;
            }
            try
            {
                buffer.Backend.CopyImage(source.Backend, HostLayout(srcImageLayout), destination.Backend, HostLayout(dstImageLayout), new ReadOnlySpan<VkImageCopy>(pRegions, (int)regionCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdCopyImage), e);
            }
        }
    }
}

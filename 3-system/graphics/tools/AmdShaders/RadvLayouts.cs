using System;
using System.Collections.Generic;
using System.Linq;
using OsNet.Drivers.Amd.Shaders;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Tools.AmdShaders;

/// <summary>An image's address and the descriptors RADV writes for a view of it (null where not asked for).</summary>
internal sealed record RadvImage(ulong Address, uint[] Sampled, uint[] Storage, uint[] Combined);

/// <summary>
/// RADV's descriptor set layouts, asked of RADV through VK_EXT_descriptor_buffer on a device of their own (so the
/// device that compiles has no extension it does not need): each binding's offset, the descriptor sizes, where a
/// combined image sampler keeps its sampler, and an immutable sampler's descriptor words; and the descriptors RADV
/// writes for buffers, images and samplers, the backend's oracle (<c>amd-shaders descriptors</c>).
/// </summary>
/// <remarks>
/// RADV places bindings in two passes by alignment, not simply in binding order (<c>radv_CreateDescriptorSetLayout()</c>),
/// and a combined image sampler's sampler sits at the end of its 64 bytes, so the layout is taken from RADV rather
/// than recomputed. <c>vkGetDescriptorSetLayoutBindingOffsetEXT</c> returns <c>radv_descriptor_set_layout</c>'s own
/// offsets, which the descriptor-buffer flag the layouts are made with does not change.
/// </remarks>
internal sealed unsafe class RadvLayouts : IDisposable
{
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkPhysicalDeviceDescriptorBufferPropertiesEXT _sizes;
    private readonly uint _combinedSamplerOffset;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly VkPhysicalDeviceMemoryProperties _memory;

    public RadvLayouts(VkInstance instance, VkInstanceApi instanceApi, VkPhysicalDevice physical, uint family)
    {
        _instanceApi = instanceApi;
        _physical = physical;
        VkPhysicalDeviceMemoryProperties memory;
        instanceApi.vkGetPhysicalDeviceMemoryProperties(physical, &memory);
        _memory = memory;
        var sizes = new VkPhysicalDeviceDescriptorBufferPropertiesEXT { sType = VkStructureType.PhysicalDeviceDescriptorBufferPropertiesEXT };
        var properties = new VkPhysicalDeviceProperties2 { pNext = &sizes };
        instanceApi.vkGetPhysicalDeviceProperties2(physical, &properties);
        _sizes = sizes;

        float priority = 1;
        var queue = new VkDeviceQueueCreateInfo { queueFamilyIndex = family, queueCount = 1, pQueuePriorities = &priority };
        var feature = new VkPhysicalDeviceDescriptorBufferFeaturesEXT { descriptorBuffer = true };
        var bda = new VkPhysicalDeviceBufferDeviceAddressFeatures { pNext = &feature, bufferDeviceAddress = true };
        using var extensions = new VkStringArray(["VK_EXT_descriptor_buffer"]);
        var info = new VkDeviceCreateInfo
        {
            pNext = &bda,
            queueCreateInfoCount = 1,
            pQueueCreateInfos = &queue,
            enabledExtensionCount = extensions.Length,
            ppEnabledExtensionNames = extensions,
        };
        VkDevice device;
        Check(instanceApi.vkCreateDevice(physical, &info, null, &device), "vkCreateDevice (descriptor buffer)");
        _device = device;
        _api = GetApi(instance, device);

        // Where a combined image sampler's sampler words go: find a sampler's own descriptor inside a combined one.
        VkSampler sampler = Sampler(new SamplerDescription { MagFilter = (uint)VkFilter.Linear, MaxLod = 7, BorderColor = (uint)VkBorderColor.FloatOpaqueWhite });
        try
        {
            uint[] alone = Descriptor(VkDescriptorType.Sampler, sampler, (int)_sizes.samplerDescriptorSize);
            uint[] combined = Descriptor(VkDescriptorType.CombinedImageSampler, sampler, (int)_sizes.combinedImageSamplerDescriptorSize);
            int[] found = Enumerable.Range(0, combined.Length - alone.Length + 1).Where(i => combined.AsSpan(i, alone.Length).SequenceEqual(alone)).ToArray();
            if (alone.All(w => w == 0) || found.Length != 1)
                throw new InvalidOperationException($"a sampler's descriptor is found {found.Length} times in a combined image sampler's");
            _combinedSamplerOffset = (uint)found[0] * 4;
            if (_combinedSamplerOffset < _sizes.sampledImageDescriptorSize)
                throw new InvalidOperationException($"a combined image sampler's sampler at byte {_combinedSamplerOffset} overlaps its image");
        }
        finally
        {
            _api.vkDestroySampler(sampler, null);
        }
    }

    public DescriptorSetLayout Layout(DescriptorSetLayoutDescription set)
    {
        var samplers = new List<VkSampler>();
        try
        {
            int count = set.Bindings.Count;
            var bindings = new VkDescriptorSetLayoutBinding[Math.Max(count, 1)];
            var immutable = new VkSampler[Math.Max(set.Bindings.Sum(b => b.ImmutableSamplers.Count), 1)];
            int next = 0;
            fixed (VkSampler* immutables = immutable)
            {
                for (int i = 0; i < count; i++)
                {
                    DescriptorBindingDescription b = set.Bindings[i];
                    VkSampler* first = null;
                    if (b.ImmutableSamplers.Count != 0)
                    {
                        first = immutables + next;
                        foreach (SamplerDescription s in b.ImmutableSamplers)
                        {
                            immutable[next] = Sampler(s);
                            samplers.Add(immutable[next++]);
                        }
                    }
                    bindings[i] = new VkDescriptorSetLayoutBinding
                    {
                        binding = b.Binding,
                        descriptorType = (VkDescriptorType)b.Type,
                        descriptorCount = b.Count,
                        stageFlags = (VkShaderStageFlags)b.Stages,
                        pImmutableSamplers = first,
                    };
                }
                VkDescriptorSetLayout layout;
                fixed (VkDescriptorSetLayoutBinding* list = bindings)
                {
                    var info = new VkDescriptorSetLayoutCreateInfo
                    {
                        flags = (VkDescriptorSetLayoutCreateFlags)set.Flags | VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT,
                        bindingCount = (uint)count,
                        pBindings = list,
                    };
                    Check(_api.vkCreateDescriptorSetLayout(&info, null, &layout), "vkCreateDescriptorSetLayout (descriptor buffer)");
                }
                try
                {
                    ulong size;
                    _api.vkGetDescriptorSetLayoutSizeEXT(layout, &size);
                    var result = new List<DescriptorBindingLayout>();
                    int samplerIndex = 0;
                    foreach (DescriptorBindingDescription b in set.Bindings.OrderBy(b => b.Binding))
                    {
                        ulong offset;
                        _api.vkGetDescriptorSetLayoutBindingOffsetEXT(layout, b.Binding, &offset);
                        var type = (VkDescriptorType)b.Type;
                        (uint stride, uint image, uint sampler) = type switch
                        {
                            VkDescriptorType.StorageBuffer or VkDescriptorType.UniformBuffer => ((uint)_sizes.storageBufferDescriptorSize, DescriptorBindingLayout.None, DescriptorBindingLayout.None),
                            VkDescriptorType.StorageImage => ((uint)_sizes.storageImageDescriptorSize, 0u, DescriptorBindingLayout.None),
                            VkDescriptorType.SampledImage => ((uint)_sizes.sampledImageDescriptorSize, 0u, DescriptorBindingLayout.None),
                            VkDescriptorType.Sampler => ((uint)_sizes.samplerDescriptorSize, DescriptorBindingLayout.None, 0u),
                            VkDescriptorType.CombinedImageSampler => ((uint)_sizes.combinedImageSamplerDescriptorSize, 0u, _combinedSamplerOffset),
                            _ => throw new InvalidOperationException($"descriptor type {type}, which the conversion does not lay out"),
                        };
                        if (_sizes.uniformBufferDescriptorSize != _sizes.storageBufferDescriptorSize)
                            throw new InvalidOperationException("uniform and storage buffer descriptors of different sizes");
                        uint[] words = [];
                        if (b.ImmutableSamplers.Count != 0)
                        {
                            words = b.ImmutableSamplers.SelectMany((_, k) =>
                                Descriptor(VkDescriptorType.Sampler, immutable[samplerIndex + k], (int)_sizes.samplerDescriptorSize)).ToArray();
                            samplerIndex += b.ImmutableSamplers.Count;
                        }
                        result.Add(new DescriptorBindingLayout
                        {
                            Binding = b.Binding, Type = b.Type, Count = b.Count, Offset = (uint)offset, Stride = stride, ImageOffset = image,
                            SamplerOffset = sampler, ImmutableSamplerWords = words,
                        });
                    }
                    return new DescriptorSetLayout((uint)size, result);
                }
                finally
                {
                    _api.vkDestroyDescriptorSetLayout(layout, null);
                }
            }
        }
        finally
        {
            foreach (VkSampler s in samplers)
                _api.vkDestroySampler(s, null);
        }
    }

    /// <summary>The storage-buffer descriptor RADV writes for <paramref name="range"/> bytes at <paramref name="address"/>.</summary>
    public uint[] StorageBuffer(ulong address, ulong range)
    {
        var words = new uint[_sizes.storageBufferDescriptorSize / 4];
        var buffer = new VkDescriptorAddressInfoEXT { address = address, range = range };
        var info = new VkDescriptorGetInfoEXT { type = VkDescriptorType.StorageBuffer };
        info.data.pStorageBuffer = &buffer;
        fixed (uint* output = words)
            _api.vkGetDescriptorEXT(&info, (nuint)(words.Length * 4), output);
        return words;
    }

    /// <summary>The sampler descriptor RADV writes for <paramref name="description"/>.</summary>
    public uint[] SamplerWords(SamplerDescription description)
    {
        VkSampler sampler = Sampler(description);
        try
        {
            return Descriptor(VkDescriptorType.Sampler, sampler, (int)_sizes.samplerDescriptorSize);
        }
        finally
        {
            _api.vkDestroySampler(sampler, null);
        }
    }

    /// <summary>
    /// A 2D image RADV lays out itself, bound at offset 0 of memory a buffer also covers from offset 0, so the image's
    /// address is the buffer's device address; and the descriptors RADV writes for one view of it: sampled, storage when
    /// <paramref name="usage"/> allows it, and combined with <paramref name="sampler"/> when one is given.
    /// </summary>
    public RadvImage Image(VkFormat format, VkImageTiling tiling, uint width, uint height, uint layers, VkImageUsageFlags usage,
        VkImageViewType viewType, uint baseLayer, uint layerCount, VkComponentMapping components, SamplerDescription sampler)
    {
        var cleanup = new List<Action>();
        try
        {
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D,
                format = format,
                extent = new VkExtent3D(width, height, 1),
                mipLevels = 1,
                arrayLayers = layers,
                samples = VkSampleCountFlags.Count1,
                tiling = tiling,
                usage = usage,
                sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined,
            };
            VkImage image;
            Check(_api.vkCreateImage(&info, null, &image), "vkCreateImage");
            { var kept = image; cleanup.Add(() => _api.vkDestroyImage(kept, null)); }
            VkMemoryRequirements imageNeeds;
            _api.vkGetImageMemoryRequirements(image, &imageNeeds);

            var bufferInfo = new VkBufferCreateInfo { size = imageNeeds.size, usage = VkBufferUsageFlags.ShaderDeviceAddress, sharingMode = VkSharingMode.Exclusive };
            VkBuffer buffer;
            Check(_api.vkCreateBuffer(&bufferInfo, null, &buffer), "vkCreateBuffer");
            { var kept = buffer; cleanup.Add(() => _api.vkDestroyBuffer(kept, null)); }
            VkMemoryRequirements bufferNeeds;
            _api.vkGetBufferMemoryRequirements(buffer, &bufferNeeds);

            uint types = imageNeeds.memoryTypeBits & bufferNeeds.memoryTypeBits;
            int type = -1;
            for (int i = 0; i < _memory.memoryTypeCount && type < 0; i++)
            {
                if ((types & (1u << i)) != 0 && (_memory.memoryTypes[i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0)
                    type = i;
            }
            if (type < 0)
                throw new InvalidOperationException($"no device-local memory type takes both a {format} image and a buffer");
            var flags = new VkMemoryAllocateFlagsInfo { flags = VkMemoryAllocateFlags.DeviceAddress };
            var allocate = new VkMemoryAllocateInfo
            {
                pNext = &flags,
                allocationSize = Math.Max(imageNeeds.size, bufferNeeds.size),
                memoryTypeIndex = (uint)type,
            };
            VkDeviceMemory memory;
            Check(_api.vkAllocateMemory(&allocate, null, &memory), "vkAllocateMemory");
            { var kept = memory; cleanup.Add(() => _api.vkFreeMemory(kept, null)); }
            Check(_api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory");
            Check(_api.vkBindBufferMemory(buffer, memory, 0), "vkBindBufferMemory");
            var addressInfo = new VkBufferDeviceAddressInfo { buffer = buffer };
            ulong address = _api.vkGetBufferDeviceAddress(&addressInfo);

            bool depth = format == VkFormat.D32Sfloat;
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image,
                viewType = viewType,
                format = format,
                components = components,
                subresourceRange = new VkImageSubresourceRange(depth ? VkImageAspectFlags.Depth : VkImageAspectFlags.Color, 0, 1, baseLayer, layerCount),
            };
            VkImageView view;
            Check(_api.vkCreateImageView(&viewInfo, null, &view), "vkCreateImageView");
            { var kept = view; cleanup.Add(() => _api.vkDestroyImageView(kept, null)); }

            var imageInfo = new VkDescriptorImageInfo { imageView = view, imageLayout = VkImageLayout.General };
            uint[] sampled = ImageDescriptor(VkDescriptorType.SampledImage, &imageInfo, (int)_sizes.sampledImageDescriptorSize);
            uint[] storage = (usage & VkImageUsageFlags.Storage) != 0
                ? ImageDescriptor(VkDescriptorType.StorageImage, &imageInfo, (int)_sizes.storageImageDescriptorSize)
                : null;
            uint[] combined = null;
            if (sampler != null)
            {
                VkSampler handle = Sampler(sampler);
                cleanup.Add(() => _api.vkDestroySampler(handle, null));
                imageInfo.sampler = handle;
                combined = ImageDescriptor(VkDescriptorType.CombinedImageSampler, &imageInfo, (int)_sizes.combinedImageSamplerDescriptorSize);
            }
            return new RadvImage(address, sampled, storage, combined);
        }
        finally
        {
            for (int i = cleanup.Count - 1; i >= 0; i--)
                cleanup[i]();
        }
    }

    /// <summary>Whether RADV offers storage-image use of <paramref name="format"/> with <paramref name="tiling"/>.</summary>
    public bool StorageImageSupported(VkFormat format, VkImageTiling tiling)
    {
        VkFormatProperties properties;
        _instanceApi.vkGetPhysicalDeviceFormatProperties(_physical, format, &properties);
        VkFormatFeatureFlags features = tiling == VkImageTiling.Linear ? properties.linearTilingFeatures : properties.optimalTilingFeatures;
        return (features & VkFormatFeatureFlags.StorageImage) != 0;
    }

    private uint[] ImageDescriptor(VkDescriptorType type, VkDescriptorImageInfo* image, int bytes)
    {
        var words = new uint[bytes / 4];
        var info = new VkDescriptorGetInfoEXT { type = type };
        if (type == VkDescriptorType.SampledImage)
            info.data.pSampledImage = image;
        else if (type == VkDescriptorType.StorageImage)
            info.data.pStorageImage = image;
        else
            info.data.pCombinedImageSampler = image;
        fixed (uint* output = words)
            _api.vkGetDescriptorEXT(&info, (nuint)bytes, output);
        return words;
    }

    private uint[] Descriptor(VkDescriptorType type, VkSampler sampler, int bytes)
    {
        var words = new uint[bytes / 4];
        var image = new VkDescriptorImageInfo { sampler = sampler };
        var info = new VkDescriptorGetInfoEXT { type = type };
        if (type == VkDescriptorType.Sampler)
            info.data.pSampler = &sampler;
        else
            info.data.pCombinedImageSampler = &image;
        fixed (uint* output = words)
            _api.vkGetDescriptorEXT(&info, (nuint)bytes, output);
        return words;
    }

    private VkSampler Sampler(SamplerDescription s)
    {
        VkSamplerCreateInfo info = RadvSession.SamplerInfo(s);
        VkSampler sampler;
        Check(_api.vkCreateSampler(&info, null, &sampler), "vkCreateSampler");
        return sampler;
    }

    private static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"{what} failed: {result}");
    }

    public void Dispose() => _api.vkDestroyDevice();
}

using System;
using System.Collections.Generic;
using System.Linq;
using OsNet.Drivers.Amd.Shaders;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// RADV's descriptor set layouts, asked of RADV through VK_EXT_descriptor_buffer on a device of their own (so the
/// device that compiles has no extension it does not need): each binding's offset, the descriptor sizes, where a
/// combined image sampler keeps its sampler, and an immutable sampler's descriptor words.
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

    public RadvLayouts(VkInstance instance, VkInstanceApi instanceApi, VkPhysicalDevice physical, uint family)
    {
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

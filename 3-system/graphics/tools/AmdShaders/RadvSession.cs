using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using OsNet.Drivers.Amd.Shaders;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Tools.AmdShaders;

/// <summary>One shader binary as VK_KHR_pipeline_binary returns it: RADV's key and its serialized shader.</summary>
internal sealed record RadvBlob(byte[] Key, byte[] Data);

/// <summary>A pipeline executable's statistics (VK_KHR_pipeline_executable_properties), by RADV's names.</summary>
internal sealed record RadvExecutable(uint Stages, string Name, uint SubgroupSize, IReadOnlyDictionary<string, ulong> Statistics);

/// <summary>What RADV made of one pipeline: its shader binaries and statistics.</summary>
internal sealed record RadvPipeline(IReadOnlyList<RadvBlob> Blobs, IReadOnlyList<RadvExecutable> Executables);

/// <summary>
/// RADV on Mesa's amdgpu drm-shim, driven through Vulkan: compiles a <see cref="PipelineDescription"/> and records the
/// command stream RADV emits to bind and use it, which RADV_DEBUG=dumpibs prints at submission (<see cref="IbDump"/>).
/// Runs in the worker process that the drm-shim is preloaded into (Program's capture).
/// </summary>
internal sealed unsafe partial class RadvSession : IDisposable
{
    /// <summary>The capture's push constants: dword i holds this plus i, so the user SGPRs that carry them are recognised in the stream.</summary>
    public const uint PushMarker = 0x5EED0000;
    /// <summary>The two captures' attachment sizes: registers that differ between them depend on the run, not the pipeline.</summary>
    private static readonly uint[] Extents = [64, 112];
    /// <summary>RADV's maxPushConstantsSize, 256 bytes.</summary>
    private const int MaxPushDwords = 64;

    private readonly VkInstance _instance;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkQueue _graphicsQueue, _computeQueue;
    private readonly uint _graphicsFamily, _computeFamily;
    private readonly VkPhysicalDeviceMemoryProperties _memory;

    public RadvSession(string expectedDriverInfo, string expectedDevice)
    {
        Check(vkInitialize(), "vkInitialize");
        fixed (byte* name = "amd-shaders\0"u8)
        {
            var app = new VkApplicationInfo { pApplicationName = name, apiVersion = VkVersion.Version_1_3 };
            var info = new VkInstanceCreateInfo { pApplicationInfo = &app };
            Check(vkCreateInstance(&info, out _instance), "vkCreateInstance");
        }
        _instanceApi = GetApi(_instance);
        uint count = 0;
        Check(_instanceApi.vkEnumeratePhysicalDevices(&count, null), "vkEnumeratePhysicalDevices");
        if (count != 1)
            throw new InvalidOperationException($"{count} Vulkan devices, not one: the worker must see only RADV on the drm-shim (VK_DRIVER_FILES)");
        VkPhysicalDevice physical;
        Check(_instanceApi.vkEnumeratePhysicalDevices(&count, &physical), "vkEnumeratePhysicalDevices");
        _physical = physical;

        var driver = new VkPhysicalDeviceDriverProperties();
        var properties = new VkPhysicalDeviceProperties2 { pNext = &driver };
        _instanceApi.vkGetPhysicalDeviceProperties2(_physical, &properties);
        string deviceName = Marshal.PtrToStringUTF8((nint)properties.properties.deviceName);
        string driverInfo = Marshal.PtrToStringUTF8((nint)driver.driverInfo);
        if (driver.driverID != VkDriverId.MESARadv || driverInfo != expectedDriverInfo || !deviceName.EndsWith($"(RADV {expectedDevice})", StringComparison.Ordinal))
            throw new InvalidOperationException($"the device is '{deviceName}' on '{driverInfo}', not RADV {expectedDevice} on '{expectedDriverInfo}'");
        DriverInfo = driverInfo;

        VkPhysicalDeviceMemoryProperties memory;
        _instanceApi.vkGetPhysicalDeviceMemoryProperties(_physical, &memory);
        _memory = memory;

        // Graphics pipelines on the graphics queue, compute ones on a compute-only queue (the MEC's, as the backend runs them).
        uint families = 16;
        VkQueueFamilyProperties* list = stackalloc VkQueueFamilyProperties[16];
        _instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(_physical, &families, list);
        _graphicsFamily = _computeFamily = uint.MaxValue;
        for (uint f = 0; f < families; f++)
        {
            VkQueueFlags flags = list[f].queueFlags & (VkQueueFlags.Graphics | VkQueueFlags.Compute);
            if (flags == (VkQueueFlags.Graphics | VkQueueFlags.Compute) && _graphicsFamily == uint.MaxValue)
                _graphicsFamily = f;
            else if (flags == VkQueueFlags.Compute && _computeFamily == uint.MaxValue)
                _computeFamily = f;
        }
        if (_graphicsFamily == uint.MaxValue || _computeFamily == uint.MaxValue)
            throw new InvalidOperationException("no graphics queue family or no compute-only one");

        float priority = 1;
        VkDeviceQueueCreateInfo* queues = stackalloc VkDeviceQueueCreateInfo[2];
        queues[0] = new VkDeviceQueueCreateInfo { queueFamilyIndex = _graphicsFamily, queueCount = 1, pQueuePriorities = &priority };
        queues[1] = new VkDeviceQueueCreateInfo { queueFamilyIndex = _computeFamily, queueCount = 1, pQueuePriorities = &priority };
        var executables = new VkPhysicalDevicePipelineExecutablePropertiesFeaturesKHR { pipelineExecutableInfo = true };
        var binaries = new VkPhysicalDevicePipelineBinaryFeaturesKHR { pNext = &executables, pipelineBinaries = true };
        var maintenance5 = new VkPhysicalDeviceMaintenance5Features { pNext = &binaries, maintenance5 = true };
        var features13 = new VkPhysicalDeviceVulkan13Features { pNext = &maintenance5, dynamicRendering = true, synchronization2 = true };
        using var extensions = new VkStringArray(["VK_KHR_pipeline_binary", "VK_KHR_pipeline_executable_properties", "VK_KHR_maintenance5"]);
        var deviceInfo = new VkDeviceCreateInfo
        {
            pNext = &features13,
            queueCreateInfoCount = 2,
            pQueueCreateInfos = queues,
            enabledExtensionCount = extensions.Length,
            ppEnabledExtensionNames = extensions,
        };
        VkDevice device;
        Check(_instanceApi.vkCreateDevice(_physical, &deviceInfo, null, &device), "vkCreateDevice");
        _device = device;
        _api = GetApi(_instance, _device);
        VkQueue handle;
        _api.vkGetDeviceQueue(_graphicsFamily, 0, &handle);
        _graphicsQueue = handle;
        _api.vkGetDeviceQueue(_computeFamily, 0, &handle);
        _computeQueue = handle;
    }

    public string DriverInfo { get; }

    /// <summary>RADV's descriptor set layouts, from a second device on the same GPU.</summary>
    public RadvLayouts Layouts() => new RadvLayouts(_instance, _instanceApi, _physical, _graphicsFamily);

    /// <summary>
    /// Compiles <paramref name="pipeline"/>, takes its binaries and statistics, and submits a command buffer that binds
    /// it and dispatches or draws once, twice over with other attachments, viewport, scissor and memory;
    /// <paramref name="beforeSubmit"/> runs just before each submission RADV dumps, with the capture's number.
    /// </summary>
    public RadvPipeline Compile(ManifestPipeline pipeline, Action<int> beforeSubmit)
    {
        var cleanup = new List<Action>();
        try
        {
            PipelineDescription description = pipeline.Description;
            VkDescriptorSetLayout[] setLayouts = description.SetLayouts.Select(set => SetLayout(set, cleanup)).ToArray();
            VkPipelineLayout layout = PipelineLayout(description, setLayouts, cleanup);
            VkPipeline handle = description.Kind == PipelineKind.Compute
                ? ComputePipeline(pipeline, layout, cleanup)
                : GraphicsPipeline(pipeline, layout, cleanup);
            RadvBlob[] blobs = Binaries(handle);
            RadvExecutable[] executables = Executables(handle);
            for (int variant = 0; variant < Extents.Length; variant++)
                Record(description, handle, layout, setLayouts, Extents[variant], () => beforeSubmit(variant), cleanup);
            return new RadvPipeline(blobs, executables);
        }
        finally
        {
            for (int i = cleanup.Count - 1; i >= 0; i--)
                cleanup[i]();
        }
    }

    private VkDescriptorSetLayout SetLayout(DescriptorSetLayoutDescription set, List<Action> cleanup)
    {
        int count = set.Bindings.Count;
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[Math.Max(count, 1)];
        int samplerCount = set.Bindings.Sum(b => b.ImmutableSamplers.Count);
        VkSampler* samplers = stackalloc VkSampler[Math.Max(samplerCount, 1)];
        int next = 0;
        for (int i = 0; i < count; i++)
        {
            DescriptorBindingDescription b = set.Bindings[i];
            VkSampler* immutable = null;
            if (b.ImmutableSamplers.Count != 0)
            {
                if (b.ImmutableSamplers.Count != b.Count)
                    throw new InvalidOperationException($"binding {b.Binding}: {b.ImmutableSamplers.Count} immutable samplers for {b.Count} descriptors");
                immutable = samplers + next;
                foreach (SamplerDescription s in b.ImmutableSamplers)
                    samplers[next++] = Sampler(s, cleanup);
            }
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = b.Binding,
                descriptorType = (VkDescriptorType)b.Type,
                descriptorCount = b.Count,
                stageFlags = (VkShaderStageFlags)b.Stages,
                pImmutableSamplers = immutable,
            };
        }
        var info = new VkDescriptorSetLayoutCreateInfo { flags = (VkDescriptorSetLayoutCreateFlags)set.Flags, bindingCount = (uint)count, pBindings = bindings };
        VkDescriptorSetLayout layout;
        Check(_api.vkCreateDescriptorSetLayout(&info, null, &layout), "vkCreateDescriptorSetLayout");
        { var kept = layout; cleanup.Add(() => _api.vkDestroyDescriptorSetLayout(kept, null)); }
        return layout;
    }

    private VkSampler Sampler(SamplerDescription s, List<Action> cleanup)
    {
        VkSamplerCreateInfo info = SamplerInfo(s);
        VkSampler sampler;
        Check(_api.vkCreateSampler(&info, null, &sampler), "vkCreateSampler");
        { var kept = sampler; cleanup.Add(() => _api.vkDestroySampler(kept, null)); }
        return sampler;
    }

    internal static VkSamplerCreateInfo SamplerInfo(SamplerDescription s) => new VkSamplerCreateInfo
    {
        flags = (VkSamplerCreateFlags)s.Flags,
        magFilter = (VkFilter)s.MagFilter,
        minFilter = (VkFilter)s.MinFilter,
        mipmapMode = (VkSamplerMipmapMode)s.MipmapMode,
        addressModeU = (VkSamplerAddressMode)s.AddressModeU,
        addressModeV = (VkSamplerAddressMode)s.AddressModeV,
        addressModeW = (VkSamplerAddressMode)s.AddressModeW,
        mipLodBias = s.MipLodBias,
        anisotropyEnable = s.AnisotropyEnable,
        maxAnisotropy = s.MaxAnisotropy,
        compareEnable = s.CompareEnable,
        compareOp = (VkCompareOp)s.CompareOp,
        minLod = s.MinLod,
        maxLod = s.MaxLod,
        borderColor = (VkBorderColor)s.BorderColor,
        unnormalizedCoordinates = s.UnnormalizedCoordinates,
    };

    private VkPipelineLayout PipelineLayout(PipelineDescription description, VkDescriptorSetLayout[] sets, List<Action> cleanup)
    {
        int ranges = description.PushConstantRanges.Count;
        VkPushConstantRange* push = stackalloc VkPushConstantRange[Math.Max(ranges, 1)];
        for (int i = 0; i < ranges; i++)
        {
            PushConstantRangeDescription r = description.PushConstantRanges[i];
            push[i] = new VkPushConstantRange { stageFlags = (VkShaderStageFlags)r.Stages, offset = r.Offset, size = r.Size };
        }
        fixed (VkDescriptorSetLayout* setLayouts = sets)
        {
            var info = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = (uint)sets.Length,
                pSetLayouts = setLayouts,
                pushConstantRangeCount = (uint)ranges,
                pPushConstantRanges = push,
            };
            VkPipelineLayout layout;
            Check(_api.vkCreatePipelineLayout(&info, null, &layout), "vkCreatePipelineLayout");
            { var kept = layout; cleanup.Add(() => _api.vkDestroyPipelineLayout(kept, null)); }
            return layout;
        }
    }

    private VkShaderModule Module(uint[] spirv)
    {
        fixed (uint* code = spirv)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)(spirv.Length * 4), pCode = code };
            VkShaderModule module;
            Check(_api.vkCreateShaderModule(&info, null, &module), "vkCreateShaderModule");
            return module;
        }
    }

    /// <summary>A stage's create-info, its entry point and specialization data allocated for the pipeline's creation.</summary>
    private VkPipelineShaderStageCreateInfo Stage(ManifestPipeline pipeline, ShaderStageDescription stage, List<Action> cleanup)
    {
        VkShaderModule module = Module(pipeline.Spirv[stage.Stage]);
        { var kept = module; cleanup.Add(() => _api.vkDestroyShaderModule(kept, null)); }
        byte* entry = Allocate(Encoding.UTF8.GetBytes(stage.EntryPoint + "\0"), cleanup);
        VkSpecializationInfo* specialization = null;
        if (stage.Specialization.Count != 0)
        {
            byte[] data = stage.Specialization.SelectMany(c => c.Value).ToArray();
            var entries = new VkSpecializationMapEntry[stage.Specialization.Count];
            uint offset = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                SpecializationConstant c = stage.Specialization[i];
                entries[i] = new VkSpecializationMapEntry { constantID = c.ConstantId, offset = offset, size = (nuint)c.Value.Length };
                offset += (uint)c.Value.Length;
            }
            var map = (VkSpecializationMapEntry*)Allocate(MemoryMarshal.AsBytes(entries.AsSpan()).ToArray(), cleanup);
            specialization = (VkSpecializationInfo*)Allocate(new byte[sizeof(VkSpecializationInfo)], cleanup);
            *specialization = new VkSpecializationInfo
            {
                mapEntryCount = (uint)entries.Length,
                pMapEntries = map,
                dataSize = (nuint)data.Length,
                pData = Allocate(data, cleanup),
            };
        }
        return new VkPipelineShaderStageCreateInfo
        {
            stage = (VkShaderStageFlags)stage.Stage,
            module = module,
            pName = entry,
            pSpecializationInfo = specialization,
        };
    }

    private static byte* Allocate(byte[] bytes, List<Action> cleanup)
    {
        byte* memory = (byte*)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));
        bytes.CopyTo(new Span<byte>(memory, bytes.Length));
        cleanup.Add(() => NativeMemory.Free(memory));
        return memory;
    }

    private const VkPipelineCreateFlags2 CaptureFlags = VkPipelineCreateFlags2.CaptureDataKHR | VkPipelineCreateFlags2.CaptureStatisticsKHR;

    private VkPipeline ComputePipeline(ManifestPipeline pipeline, VkPipelineLayout layout, List<Action> cleanup)
    {
        var flags = new VkPipelineCreateFlags2CreateInfo { flags = CaptureFlags };
        var info = new VkComputePipelineCreateInfo
        {
            pNext = &flags,
            stage = Stage(pipeline, pipeline.Description.Stages[0], cleanup),
            layout = layout,
            basePipelineIndex = -1,
        };
        VkPipeline handle;
        Check(_api.vkCreateComputePipelines(VkPipelineCache.Null, 1, &info, null, &handle), "vkCreateComputePipelines");
        { var kept = handle; cleanup.Add(() => _api.vkDestroyPipeline(kept, null)); }
        return handle;
    }

    private VkPipeline GraphicsPipeline(ManifestPipeline pipeline, VkPipelineLayout layout, List<Action> cleanup)
    {
        PipelineDescription description = pipeline.Description;
        GraphicsStateDescription g = description.Graphics;
        VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[description.Stages.Count];
        for (int i = 0; i < description.Stages.Count; i++)
            stages[i] = Stage(pipeline, description.Stages[i], cleanup);

        VkVertexInputBindingDescription* bindings = stackalloc VkVertexInputBindingDescription[Math.Max(g.VertexBindings.Count, 1)];
        for (int i = 0; i < g.VertexBindings.Count; i++)
            bindings[i] = new VkVertexInputBindingDescription { binding = g.VertexBindings[i].Binding, stride = g.VertexBindings[i].Stride, inputRate = (VkVertexInputRate)g.VertexBindings[i].InputRate };
        VkVertexInputAttributeDescription* attributes = stackalloc VkVertexInputAttributeDescription[Math.Max(g.VertexAttributes.Count, 1)];
        for (int i = 0; i < g.VertexAttributes.Count; i++)
        {
            VertexAttributeDescription a = g.VertexAttributes[i];
            attributes[i] = new VkVertexInputAttributeDescription { location = a.Location, binding = a.Binding, format = (VkFormat)a.Format, offset = a.Offset };
        }
        var vertexInput = new VkPipelineVertexInputStateCreateInfo
        {
            vertexBindingDescriptionCount = (uint)g.VertexBindings.Count,
            pVertexBindingDescriptions = bindings,
            vertexAttributeDescriptionCount = (uint)g.VertexAttributes.Count,
            pVertexAttributeDescriptions = attributes,
        };
        var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = (VkPrimitiveTopology)g.Topology, primitiveRestartEnable = g.PrimitiveRestart };
        var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = g.ViewportCount, scissorCount = g.ScissorCount };
        var rasterization = new VkPipelineRasterizationStateCreateInfo
        {
            depthClampEnable = g.DepthClamp,
            rasterizerDiscardEnable = g.RasterizerDiscard,
            polygonMode = (VkPolygonMode)g.PolygonMode,
            cullMode = (VkCullModeFlags)g.CullMode,
            frontFace = (VkFrontFace)g.FrontFace,
            depthBiasEnable = g.DepthBias,
            depthBiasConstantFactor = g.DepthBiasConstant,
            depthBiasClamp = g.DepthBiasClamp,
            depthBiasSlopeFactor = g.DepthBiasSlope,
            lineWidth = g.LineWidth,
        };
        uint sampleMask = g.SampleMask;
        var multisample = new VkPipelineMultisampleStateCreateInfo
        {
            rasterizationSamples = (VkSampleCountFlags)g.Samples,
            sampleShadingEnable = g.SampleShading,
            minSampleShading = g.MinSampleShading,
            pSampleMask = sampleMask == uint.MaxValue ? null : &sampleMask,
            alphaToCoverageEnable = g.AlphaToCoverage,
            alphaToOneEnable = g.AlphaToOne,
        };
        DepthStencilDescription d = g.DepthStencil;
        var depthStencil = d == null ? default : new VkPipelineDepthStencilStateCreateInfo
        {
            depthTestEnable = d.DepthTest,
            depthWriteEnable = d.DepthWrite,
            depthCompareOp = (VkCompareOp)d.DepthCompareOp,
            depthBoundsTestEnable = d.DepthBoundsTest,
            stencilTestEnable = d.StencilTest,
            front = Stencil(d.Front),
            back = Stencil(d.Back),
            minDepthBounds = d.MinDepthBounds,
            maxDepthBounds = d.MaxDepthBounds,
        };
        VkPipelineColorBlendAttachmentState* blends = stackalloc VkPipelineColorBlendAttachmentState[Math.Max(g.Attachments.Count, 1)];
        for (int i = 0; i < g.Attachments.Count; i++)
        {
            BlendAttachmentDescription a = g.Attachments[i];
            blends[i] = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = a.BlendEnable,
                srcColorBlendFactor = (VkBlendFactor)a.SrcColorFactor,
                dstColorBlendFactor = (VkBlendFactor)a.DstColorFactor,
                colorBlendOp = (VkBlendOp)a.ColorOp,
                srcAlphaBlendFactor = (VkBlendFactor)a.SrcAlphaFactor,
                dstAlphaBlendFactor = (VkBlendFactor)a.DstAlphaFactor,
                alphaBlendOp = (VkBlendOp)a.AlphaOp,
                colorWriteMask = (VkColorComponentFlags)a.WriteMask,
            };
        }
        var blend = new VkPipelineColorBlendStateCreateInfo
        {
            logicOpEnable = g.LogicOpEnable,
            logicOp = (VkLogicOp)g.LogicOp,
            attachmentCount = (uint)g.Attachments.Count,
            pAttachments = blends,
        };
        for (int i = 0; i < 4; i++)
            blend.blendConstants[i] = g.BlendConstants[i];
        VkDynamicState* states = stackalloc VkDynamicState[Math.Max(g.DynamicStates.Count, 1)];
        for (int i = 0; i < g.DynamicStates.Count; i++)
            states[i] = (VkDynamicState)g.DynamicStates[i];
        var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = (uint)g.DynamicStates.Count, pDynamicStates = states };
        VkFormat* colors = stackalloc VkFormat[Math.Max(g.ColorFormats.Count, 1)];
        for (int i = 0; i < g.ColorFormats.Count; i++)
            colors[i] = (VkFormat)g.ColorFormats[i];
        var flags = new VkPipelineCreateFlags2CreateInfo { flags = CaptureFlags };
        var rendering = new VkPipelineRenderingCreateInfo
        {
            pNext = &flags,
            viewMask = g.ViewMask,
            colorAttachmentCount = (uint)g.ColorFormats.Count,
            pColorAttachmentFormats = colors,
            depthAttachmentFormat = (VkFormat)g.DepthFormat,
            stencilAttachmentFormat = (VkFormat)g.StencilFormat,
        };
        var info = new VkGraphicsPipelineCreateInfo
        {
            pNext = &rendering,
            stageCount = (uint)description.Stages.Count,
            pStages = stages,
            pVertexInputState = &vertexInput,
            pInputAssemblyState = &inputAssembly,
            pViewportState = &viewport,
            pRasterizationState = &rasterization,
            pMultisampleState = &multisample,
            pDepthStencilState = d == null ? null : &depthStencil,
            pColorBlendState = &blend,
            pDynamicState = &dynamic,
            layout = layout,
            basePipelineIndex = -1,
        };
        VkPipeline handle;
        Check(_api.vkCreateGraphicsPipelines(VkPipelineCache.Null, 1, &info, null, &handle), "vkCreateGraphicsPipelines");
        { var kept = handle; cleanup.Add(() => _api.vkDestroyPipeline(kept, null)); }
        return handle;
    }

    private static VkStencilOpState Stencil(StencilOpDescription s) => new VkStencilOpState
    {
        failOp = (VkStencilOp)s.FailOp,
        passOp = (VkStencilOp)s.PassOp,
        depthFailOp = (VkStencilOp)s.DepthFailOp,
        compareOp = (VkCompareOp)s.CompareOp,
        compareMask = s.CompareMask,
        writeMask = s.WriteMask,
        reference = s.Reference,
    };

    private RadvBlob[] Binaries(VkPipeline pipeline)
    {
        var create = new VkPipelineBinaryCreateInfoKHR { pipeline = pipeline };
        var handles = new VkPipelineBinaryHandlesInfoKHR();
        Check(_api.vkCreatePipelineBinariesKHR(&create, null, &handles), "vkCreatePipelineBinariesKHR");
        var binaries = new VkPipelineBinaryKHR[handles.pipelineBinaryCount];
        fixed (VkPipelineBinaryKHR* list = binaries)
        {
            handles.pPipelineBinaries = list;
            Check(_api.vkCreatePipelineBinariesKHR(&create, null, &handles), "vkCreatePipelineBinariesKHR");
        }
        var blobs = new RadvBlob[binaries.Length];
        for (int i = 0; i < binaries.Length; i++)
        {
            var info = new VkPipelineBinaryDataInfoKHR { pipelineBinary = binaries[i] };
            var key = new VkPipelineBinaryKeyKHR();
            nuint size = 0;
            Check(_api.vkGetPipelineBinaryDataKHR(&info, &key, &size, null), "vkGetPipelineBinaryDataKHR");
            var data = new byte[size];
            fixed (byte* bytes = data)
                Check(_api.vkGetPipelineBinaryDataKHR(&info, &key, &size, bytes), "vkGetPipelineBinaryDataKHR");
            blobs[i] = new RadvBlob(new ReadOnlySpan<byte>(key.key, (int)key.keySize).ToArray(), data);
            _api.vkDestroyPipelineBinaryKHR(binaries[i], null);
        }
        return blobs;
    }

    private RadvExecutable[] Executables(VkPipeline pipeline)
    {
        var info = new VkPipelineInfoKHR { pipeline = pipeline };
        uint count = 0;
        Check(_api.vkGetPipelineExecutablePropertiesKHR(&info, &count, null), "vkGetPipelineExecutablePropertiesKHR");
        var properties = new VkPipelineExecutablePropertiesKHR[count];
        for (int i = 0; i < count; i++)
            properties[i] = new VkPipelineExecutablePropertiesKHR { sType = VkStructureType.PipelineExecutablePropertiesKHR };
        fixed (VkPipelineExecutablePropertiesKHR* list = properties)
            Check(_api.vkGetPipelineExecutablePropertiesKHR(&info, &count, list), "vkGetPipelineExecutablePropertiesKHR");
        var executables = new RadvExecutable[count];
        for (uint e = 0; e < count; e++)
        {
            var executable = new VkPipelineExecutableInfoKHR { pipeline = pipeline, executableIndex = e };
            uint statistics = 0;
            Check(_api.vkGetPipelineExecutableStatisticsKHR(&executable, &statistics, null), "vkGetPipelineExecutableStatisticsKHR");
            var list = new VkPipelineExecutableStatisticKHR[statistics];
            for (int i = 0; i < statistics; i++)
                list[i] = new VkPipelineExecutableStatisticKHR { sType = VkStructureType.PipelineExecutableStatisticKHR };
            fixed (VkPipelineExecutableStatisticKHR* values = list)
                Check(_api.vkGetPipelineExecutableStatisticsKHR(&executable, &statistics, values), "vkGetPipelineExecutableStatisticsKHR");
            var byName = new Dictionary<string, ulong>();
            foreach (VkPipelineExecutableStatisticKHR s in list)
            {
                string name = Marshal.PtrToStringUTF8((nint)s.name);
                byName[name] = s.format switch
                {
                    VkPipelineExecutableStatisticFormatKHR.Bool32 => (ulong)(s.value.b32 ? 1 : 0),
                    VkPipelineExecutableStatisticFormatKHR.Int64 => (ulong)s.value.i64,
                    VkPipelineExecutableStatisticFormatKHR.Uint64 => s.value.u64,
                    _ => (ulong)s.value.f64,
                };
            }
            VkPipelineExecutablePropertiesKHR p = properties[e];
            executables[e] = new RadvExecutable((uint)p.stages, Marshal.PtrToStringUTF8((nint)p.name), p.subgroupSize, byName);
        }
        return executables;
    }

    /// <summary>
    /// One command buffer that binds the pipeline with every set, the push constants (<see cref="PushMarker"/>) and, for
    /// a graphics pipeline, its attachments, viewport, scissor and vertex buffers, then dispatches (1, 1, 1) or draws
    /// three vertices; submitted and waited for.
    /// </summary>
    private void Record(PipelineDescription description, VkPipeline pipeline, VkPipelineLayout layout, VkDescriptorSetLayout[] setLayouts,
        uint extent, Action beforeSubmit, List<Action> cleanup)
    {
        var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = description.Kind == PipelineKind.Compute ? _computeFamily : _graphicsFamily };
        VkCommandPool pool;
        Check(_api.vkCreateCommandPool(&poolInfo, null, &pool), "vkCreateCommandPool");
        { var kept = pool; cleanup.Add(() => _api.vkDestroyCommandPool(kept, null)); }
        var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        Check(_api.vkAllocateCommandBuffers(&allocate, &commands), "vkAllocateCommandBuffers");

        VkDescriptorSet[] sets = DescriptorSets(description, setLayouts, cleanup);
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Check(_api.vkBeginCommandBuffer(commands, &begin), "vkBeginCommandBuffer");
        VkPipelineBindPoint bindPoint = description.Kind == PipelineKind.Compute ? VkPipelineBindPoint.Compute : VkPipelineBindPoint.Graphics;
        bool graphics = description.Kind == PipelineKind.Graphics;
        if (graphics)
            BeginRendering(commands, description.Graphics, extent, cleanup);
        _api.vkCmdBindPipeline(commands, bindPoint, pipeline);
        if (sets.Length != 0)
        {
            fixed (VkDescriptorSet* list = sets)
                _api.vkCmdBindDescriptorSets(commands, bindPoint, layout, 0, (uint)sets.Length, list, 0, null);
        }
        uint* values = stackalloc uint[MaxPushDwords];
        foreach (PushConstantRangeDescription range in description.PushConstantRanges)
        {
            if (range.Size > MaxPushDwords * 4)
                throw new InvalidOperationException($"{range.Size} bytes of push constants");
            for (uint i = 0; i < (range.Size + 3) / 4; i++)
                values[i] = PushMarker + range.Offset / 4 + i;
            _api.vkCmdPushConstants(commands, layout, (VkShaderStageFlags)range.Stages, range.Offset, range.Size, values);
        }
        if (graphics)
        {
            BindVertexBuffers(commands, description.Graphics, cleanup);
            var viewport = new VkViewport { x = extent / 8, width = extent - extent / 8, height = extent, maxDepth = 1 };
            _api.vkCmdSetViewport(commands, 0, 1, &viewport);
            var scissor = new VkRect2D(0, (int)extent / 4, extent, extent - extent / 4);
            _api.vkCmdSetScissor(commands, 0, 1, &scissor);
            _api.vkCmdDraw(commands, 3, 1, 0, 0);
            _api.vkCmdEndRendering(commands);
        }
        else
        {
            _api.vkCmdDispatch(commands, 1, 1, 1);
        }
        Check(_api.vkEndCommandBuffer(commands), "vkEndCommandBuffer");

        var fenceInfo = new VkFenceCreateInfo();
        VkFence fence;
        Check(_api.vkCreateFence(&fenceInfo, null, &fence), "vkCreateFence");
        { var kept = fence; cleanup.Add(() => _api.vkDestroyFence(kept, null)); }
        var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
        beforeSubmit();
        Check(_api.vkQueueSubmit(description.Kind == PipelineKind.Compute ? _computeQueue : _graphicsQueue, 1, &submit, fence), "vkQueueSubmit");
        Check(_api.vkWaitForFences(1, &fence, true, ulong.MaxValue), "vkWaitForFences");
    }

    private VkDescriptorSet[] DescriptorSets(PipelineDescription description, VkDescriptorSetLayout[] setLayouts, List<Action> cleanup)
    {
        if (setLayouts.Length == 0)
            return [];
        var sizes = description.SetLayouts.SelectMany(s => s.Bindings).GroupBy(b => b.Type)
            .Select(g => new VkDescriptorPoolSize { type = (VkDescriptorType)g.Key, descriptorCount = (uint)g.Sum(b => b.Count) }).ToArray();
        VkDescriptorPool pool;
        fixed (VkDescriptorPoolSize* list = sizes)
        {
            var info = new VkDescriptorPoolCreateInfo { maxSets = (uint)setLayouts.Length, poolSizeCount = (uint)sizes.Length, pPoolSizes = list };
            Check(_api.vkCreateDescriptorPool(&info, null, &pool), "vkCreateDescriptorPool");
        }
        { var kept = pool; cleanup.Add(() => _api.vkDestroyDescriptorPool(kept, null)); }
        var sets = new VkDescriptorSet[setLayouts.Length];
        fixed (VkDescriptorSetLayout* layouts = setLayouts)
        fixed (VkDescriptorSet* output = sets)
        {
            var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = (uint)sets.Length, pSetLayouts = layouts };
            Check(_api.vkAllocateDescriptorSets(&allocate, output), "vkAllocateDescriptorSets");
        }
        return sets;
    }

    private void BeginRendering(VkCommandBuffer commands, GraphicsStateDescription g, uint extent, List<Action> cleanup)
    {
        VkImageView colour = Attachment(commands, extent, (VkFormat)g.ColorFormats[0], VkImageUsageFlags.ColorAttachment, VkImageAspectFlags.Color,
            VkImageLayout.ColorAttachmentOptimal, cleanup);
        var colourAttachment = new VkRenderingAttachmentInfo
        {
            imageView = colour,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var depthAttachment = new VkRenderingAttachmentInfo();
        if (g.DepthFormat != 0)
        {
            depthAttachment = new VkRenderingAttachmentInfo
            {
                imageView = Attachment(commands, extent, (VkFormat)g.DepthFormat, VkImageUsageFlags.DepthStencilAttachment, VkImageAspectFlags.Depth,
                    VkImageLayout.DepthAttachmentOptimal, cleanup),
                imageLayout = VkImageLayout.DepthAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.DontCare,
                storeOp = VkAttachmentStoreOp.Store,
            };
        }
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent, extent),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &colourAttachment,
            pDepthAttachment = g.DepthFormat != 0 ? &depthAttachment : null,
        };
        _api.vkCmdBeginRendering(commands, &rendering);
    }

    /// <summary>An image to render into, with a view, moved from no layout to <paramref name="layout"/>.</summary>
    private VkImageView Attachment(VkCommandBuffer commands, uint extent, VkFormat format, VkImageUsageFlags usage, VkImageAspectFlags aspect, VkImageLayout layout,
        List<Action> cleanup)
    {
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(extent, extent, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        Check(_api.vkCreateImage(&info, null, &image), "vkCreateImage");
        { var kept = image; cleanup.Add(() => _api.vkDestroyImage(kept, null)); }
        VkMemoryRequirements requirements;
        _api.vkGetImageMemoryRequirements(image, &requirements);
        VkDeviceMemory memory = Allocate(requirements, VkMemoryPropertyFlags.DeviceLocal, cleanup);
        Check(_api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory");
        var view = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1),
        };
        VkImageView handle;
        Check(_api.vkCreateImageView(&view, null, &handle), "vkCreateImageView");
        { var kept = handle; cleanup.Add(() => _api.vkDestroyImageView(kept, null)); }
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.None,
            dstStageMask = VkPipelineStageFlags2.AllGraphics,
            dstAccessMask = VkAccessFlags2.MemoryWrite,
            oldLayout = VkImageLayout.Undefined,
            newLayout = layout,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1),
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        return handle;
    }

    private void BindVertexBuffers(VkCommandBuffer commands, GraphicsStateDescription g, List<Action> cleanup)
    {
        foreach (VertexBindingDescription binding in g.VertexBindings)
        {
            var info = new VkBufferCreateInfo { size = 4096, usage = VkBufferUsageFlags.VertexBuffer, sharingMode = VkSharingMode.Exclusive };
            VkBuffer buffer;
            Check(_api.vkCreateBuffer(&info, null, &buffer), "vkCreateBuffer");
            { var kept = buffer; cleanup.Add(() => _api.vkDestroyBuffer(kept, null)); }
            VkMemoryRequirements requirements;
            _api.vkGetBufferMemoryRequirements(buffer, &requirements);
            Check(_api.vkBindBufferMemory(buffer, Allocate(requirements, VkMemoryPropertyFlags.HostVisible, cleanup), 0), "vkBindBufferMemory");
            ulong offset = 0;
            _api.vkCmdBindVertexBuffers(commands, binding.Binding, 1, &buffer, &offset);
        }
    }

    private VkDeviceMemory Allocate(VkMemoryRequirements requirements, VkMemoryPropertyFlags wanted, List<Action> cleanup)
    {
        int type = -1;
        for (int i = 0; i < _memory.memoryTypeCount && type < 0; i++)
        {
            if ((requirements.memoryTypeBits & (1u << i)) != 0 && (_memory.memoryTypes[i].propertyFlags & wanted) == wanted)
                type = i;
        }
        if (type < 0)
            throw new InvalidOperationException($"no memory type with {wanted}");
        var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
        VkDeviceMemory memory;
        Check(_api.vkAllocateMemory(&allocate, null, &memory), "vkAllocateMemory");
        { var kept = memory; cleanup.Add(() => _api.vkFreeMemory(kept, null)); }
        return memory;
    }

    private static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"{what} failed: {result}");
    }

    public void Dispose()
    {
        _api.vkDestroyDevice();
        _instanceApi.vkDestroyInstance();
    }
}

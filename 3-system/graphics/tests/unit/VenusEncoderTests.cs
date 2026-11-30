using System.Text;
using OsNet.Drivers.Virtio;
using OsNet.Vulkan;
using OsNet.Vulkan.Venus;
using static OsNet.Vulkan.Venus.VenusProtocol;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The generated Venus encoder against venus-protocol's own C encoder, the one Mesa's Venus driver is built from: each
/// case encodes the same call as its twin in 3-system/graphics/tools/venus-vectors/vectors.c, and the streams must match byte for byte
/// (<see cref="VenusReferenceStreams"/>).
/// </summary>
public unsafe class VenusEncoderTests
{
    private const uint Reply = 1;
    private readonly byte[] _buffer = new byte[64 * 1024];

    private delegate void Encode(VnEncoder* enc);

    private void Check(string name, Encode encode)
    {
        Array.Fill(_buffer, (byte)0xCD);
        fixed (byte* start = _buffer)
        {
            var enc = new VnEncoder(start, _buffer.Length);
            encode(&enc);
            Assert.False(enc.Overflowed);
            Assert.Equal(VenusReferenceStreams.Hex[name], Convert.ToHexString(_buffer, 0, enc.Length).ToLowerInvariant());
        }
    }

    private static byte* Utf8(string text) => (byte*)System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8(text);

    [Fact]
    public void CreateInstance() => Check("vkCreateInstance", enc =>
    {
        var app = new VkApplicationInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_APPLICATION_INFO,
            pApplicationName = Utf8("vk sample"),
            applicationVersion = 3,
            apiVersion = VkConstants.VK_API_VERSION_1_3,
        };
        byte** extensions = stackalloc byte*[] { Utf8("VK_KHR_a"), Utf8("VK_EXT_bc") };
        var info = new VkInstanceCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
            pApplicationInfo = &app,
            enabledExtensionCount = 2,
            ppEnabledExtensionNames = extensions,
        };
        ulong instance = 0x1001;
        vn_encode_vkCreateInstance(enc, Reply, &info, null, &instance);
    });

    [Fact]
    public void EnumeratePhysicalDevices()
    {
        Check("vkEnumeratePhysicalDevices", enc =>
        {
            uint count = 2;
            ulong* devices = stackalloc ulong[] { 0x2001, 0x2002 };
            vn_encode_vkEnumeratePhysicalDevices(enc, Reply, 0x1001, &count, devices);
        });
        Check("vkEnumeratePhysicalDevices.count", enc =>
        {
            uint count = 2;
            vn_encode_vkEnumeratePhysicalDevices(enc, Reply, 0x1001, &count, null);
        });
    }

    [Fact]
    public void PhysicalDeviceProperties2() => Check("vkGetPhysicalDeviceProperties2", enc =>
    {
        var driver = new VkPhysicalDeviceDriverProperties { sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES };
        var v12 = new VkPhysicalDeviceVulkan12Properties { sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_PROPERTIES, pNext = &driver };
        var properties = new VkPhysicalDeviceProperties2 { sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, pNext = &v12 };
        vn_encode_vkGetPhysicalDeviceProperties2(enc, Reply, 0x2001, &properties);
    });

    [Fact]
    public void PhysicalDeviceMemoryProperties() => Check("vkGetPhysicalDeviceMemoryProperties", enc =>
    {
        VkPhysicalDeviceMemoryProperties properties;
        new Span<byte>(&properties, sizeof(VkPhysicalDeviceMemoryProperties)).Fill(0x5A);
        vn_encode_vkGetPhysicalDeviceMemoryProperties(enc, Reply, 0x2001, &properties);
    });

    [Fact]
    public void CreateDevice() => Check("vkCreateDevice", enc =>
    {
        float* priorities = stackalloc float[] { 1.0f, 0.5f };
        var queue = new VkDeviceQueueCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
            queueCount = 2,
            pQueuePriorities = priorities,
        };
        var v12 = new VkPhysicalDeviceVulkan12Features
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES,
            bufferDeviceAddress = 1,
            timelineSemaphore = 1,
        };
        byte** extensions = stackalloc byte*[] { Utf8("VK_KHR_x") };
        var info = new VkDeviceCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
            pNext = &v12,
            queueCreateInfoCount = 1,
            pQueueCreateInfos = &queue,
            enabledExtensionCount = 1,
            ppEnabledExtensionNames = extensions,
        };
        ulong device = 0x3001;
        vn_encode_vkCreateDevice(enc, Reply, 0x2001, &info, null, &device);
    });

    [Fact]
    public void GetDeviceQueue2() => Check("vkGetDeviceQueue2", enc =>
    {
        var timeline = new VkDeviceQueueTimelineInfoMESA { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_TIMELINE_INFO_MESA, ringIdx = 1 };
        var info = new VkDeviceQueueInfo2 { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_INFO_2, pNext = &timeline, queueIndex = 1 };
        ulong queue = 0x3002;
        vn_encode_vkGetDeviceQueue2(enc, 0, 0x3001, &info, &queue);
    });

    [Fact]
    public void CreateBuffer()
    {
        foreach (VkSharingMode mode in new[] { VkSharingMode.VK_SHARING_MODE_EXCLUSIVE, VkSharingMode.VK_SHARING_MODE_CONCURRENT })
        {
            Check(mode == VkSharingMode.VK_SHARING_MODE_EXCLUSIVE ? "vkCreateBuffer.exclusive" : "vkCreateBuffer.concurrent", enc =>
            {
                uint* families = stackalloc uint[] { 0, 2 };
                var info = new VkBufferCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
                    size = 65536,
                    usage = (uint)(VkBufferUsageFlagBits.VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VkBufferUsageFlagBits.VK_BUFFER_USAGE_TRANSFER_DST_BIT),
                    sharingMode = mode,
                    queueFamilyIndexCount = 2,
                    pQueueFamilyIndices = families,
                };
                ulong buffer = 0x4001;
                vn_encode_vkCreateBuffer(enc, Reply, 0x3001, &info, null, &buffer);
            });
        }
    }

    [Fact]
    public void CreateShaderModule() => Check("vkCreateShaderModule", enc =>
    {
        uint* code = stackalloc uint[] { 0x07230203, 0x00010000, 0x0008000b };
        var info = new VkShaderModuleCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, codeSize = 12, pCode = code };
        ulong module = 0x6001;
        vn_encode_vkCreateShaderModule(enc, Reply, 0x3001, &info, null, &module);
    });

    [Fact]
    public void UpdateDescriptorSets() => Check("vkUpdateDescriptorSets", enc =>
    {
        VkDescriptorBufferInfo* infos = stackalloc VkDescriptorBufferInfo[]
        {
            new VkDescriptorBufferInfo { buffer = 0x4001, offset = 0, range = 256 },
            new VkDescriptorBufferInfo { buffer = 0x4002, offset = 64, range = VkConstants.VK_WHOLE_SIZE },
        };
        var write = new VkWriteDescriptorSet
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
            dstSet = 0x5001,
            dstBinding = 1,
            descriptorCount = 2,
            descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
            pBufferInfo = infos,
        };
        vn_encode_vkUpdateDescriptorSets(enc, 0, 0x3001, 1, &write, 0, null);
    });

    [Fact]
    public void CreateComputePipelines() => Check("vkCreateComputePipelines", enc =>
    {
        var entry = new VkSpecializationMapEntry { constantID = 0, offset = 0, size = 4 };
        byte* data = stackalloc byte[] { 0x11, 0x22, 0x33, 0x44 };
        var specialization = new VkSpecializationInfo { mapEntryCount = 1, pMapEntries = &entry, dataSize = 4, pData = data };
        var info = new VkComputePipelineCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
            stage = new VkPipelineShaderStageCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                stage = VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT,
                module = 0x6001,
                pName = Utf8("main"),
                pSpecializationInfo = &specialization,
            },
            layout = 0x6002,
            basePipelineIndex = -1,
        };
        ulong pipeline = 0x6003;
        vn_encode_vkCreateComputePipelines(enc, Reply, 0x3001, 0, 1, &info, null, &pipeline);
    });

    [Fact]
    public void PipelineBarrier() => Check("vkCmdPipelineBarrier", enc =>
    {
        var memory = new VkMemoryBarrier
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_BARRIER,
            srcAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_SHADER_WRITE_BIT,
            dstAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_HOST_READ_BIT,
        };
        var buffer = new VkBufferMemoryBarrier
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            srcAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_SHADER_WRITE_BIT,
            dstAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_TRANSFER_READ_BIT,
            srcQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED,
            buffer = 0x4001,
            size = VkConstants.VK_WHOLE_SIZE,
        };
        vn_encode_vkCmdPipelineBarrier(enc, 0, 0x7001, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            (uint)(VkPipelineStageFlagBits.VK_PIPELINE_STAGE_HOST_BIT | VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TRANSFER_BIT), 0, 1, &memory, 1, &buffer, 0, null);
    });

    [Fact]
    public void QueueSubmit() => Check("vkQueueSubmit", enc =>
    {
        ulong* buffers = stackalloc ulong[] { 0x7001, 0x7002 };
        var submit = new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, commandBufferCount = 2, pCommandBuffers = buffers };
        vn_encode_vkQueueSubmit(enc, 0, 0x3002, 1, &submit, 0x7003);
    });

    [Fact]
    public void PushConstants() => Check("vkCmdPushConstants", enc =>
    {
        byte* values = stackalloc byte[] { 1, 2, 3, 4, 5, 6 };
        vn_encode_vkCmdPushConstants(enc, 0, 0x7001, 0x6002, (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT, 4, 6, values);
    });

    [Fact]
    public void AllocateCommandBuffers() => Check("vkAllocateCommandBuffers", enc =>
    {
        var info = new VkCommandBufferAllocateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
            commandPool = 0x8001,
            level = VkCommandBufferLevel.VK_COMMAND_BUFFER_LEVEL_PRIMARY,
            commandBufferCount = 2,
        };
        ulong* buffers = stackalloc ulong[] { 0x8002, 0x8003 };
        vn_encode_vkAllocateCommandBuffers(enc, Reply, 0x3001, &info, buffers);
    });

    [Fact]
    public void ExecuteCommandStreams()
    {
        Check("vkExecuteCommandStreamsMESA", enc =>
        {
            var stream = new VkCommandStreamDescriptionMESA { resourceId = 7, offset = 4096, size = 16 };
            vn_encode_vkExecuteCommandStreamsMESA(enc, 0, 1, &stream, null, 0, null, 0);
        });
        byte[] handWritten = new byte[VenusCommands.ExecuteCommandStreamsBytes];
        VenusCommands.WriteExecuteCommandStreams(handWritten, 7, 4096, 16);
        Assert.Equal(VenusReferenceStreams.Hex["vkExecuteCommandStreamsMESA"], Convert.ToHexString(handWritten).ToLowerInvariant());
    }

    [Fact]
    public void SmallCommands()
    {
        Check("vkCmdDispatch", enc => vn_encode_vkCmdDispatch(enc, 0, 0x7001, 8, 4, 1));
        Check("vkCmdUpdateBuffer", enc =>
        {
            byte* data = stackalloc byte[] { 9, 8, 7, 6, 5, 4 };
            vn_encode_vkCmdUpdateBuffer(enc, 0, 0x7001, 0x4001, 16, 6, data);
        });
        Check("vkResetFences", enc =>
        {
            ulong* fences = stackalloc ulong[] { 0x7003, 0x7004 };
            vn_encode_vkResetFences(enc, 0, 0x3001, 2, fences);
        });
        Check("vkBeginCommandBuffer", enc =>
        {
            var info = new VkCommandBufferBeginInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                flags = (uint)VkCommandBufferUsageFlagBits.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT,
            };
            vn_encode_vkBeginCommandBuffer(enc, 0, 0x7001, &info);
        });
        Check("vkAllocateMemory", enc =>
        {
            var info = new VkMemoryAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = 1 << 20, memoryTypeIndex = 2 };
            ulong memory = 0x9001;
            vn_encode_vkAllocateMemory(enc, Reply, 0x3001, &info, null, &memory);
        });
    }

    [Fact]
    public void DescriptorLayouts()
    {
        uint compute = (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT;
        Check("vkCreateDescriptorSetLayout", enc =>
        {
            VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[]
            {
                new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, descriptorCount = 1, stageFlags = compute },
                new VkDescriptorSetLayoutBinding { binding = 1, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, descriptorCount = 2, stageFlags = compute },
            };
            var info = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, bindingCount = 2, pBindings = bindings };
            ulong layout = 0x5002;
            vn_encode_vkCreateDescriptorSetLayout(enc, Reply, 0x3001, &info, null, &layout);
        });
        Check("vkCreatePipelineLayout", enc =>
        {
            ulong setLayout = 0x5002;
            var range = new VkPushConstantRange { stageFlags = compute, offset = 0, size = 16 };
            var info = new VkPipelineLayoutCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                setLayoutCount = 1,
                pSetLayouts = &setLayout,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &range,
            };
            ulong layout = 0x6002;
            vn_encode_vkCreatePipelineLayout(enc, Reply, 0x3001, &info, null, &layout);
        });
        Check("vkCreateDescriptorPool", enc =>
        {
            VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[]
            {
                new VkDescriptorPoolSize { type = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, descriptorCount = 8 },
                new VkDescriptorPoolSize { type = VkDescriptorType.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, descriptorCount = 2 },
            };
            var info = new VkDescriptorPoolCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                flags = (uint)VkDescriptorPoolCreateFlagBits.VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT,
                maxSets = 4,
                poolSizeCount = 2,
                pPoolSizes = sizes,
            };
            ulong pool = 0x5003;
            vn_encode_vkCreateDescriptorPool(enc, Reply, 0x3001, &info, null, &pool);
        });
    }

    private static readonly VkImageSubresourceRange ColourRange = new VkImageSubresourceRange { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT, levelCount = 1, layerCount = 1 };

    [Fact]
    public void Images()
    {
        Check("vkCreateImage", enc =>
        {
            var info = new VkImageCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                imageType = VkImageType.VK_IMAGE_TYPE_2D,
                format = VkFormat.VK_FORMAT_B8G8R8A8_UNORM,
                extent = new VkExtent3D { width = 1280, height = 800, depth = 1 },
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT,
                tiling = VkImageTiling.VK_IMAGE_TILING_LINEAR,
                usage = (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_SRC_BIT),
                sharingMode = VkSharingMode.VK_SHARING_MODE_EXCLUSIVE,
                initialLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED,
            };
            ulong image = 0xa001;
            vn_encode_vkCreateImage(enc, Reply, 0x3001, &info, null, &image);
        });
        Check("vkCreateImageView", enc =>
        {
            var info = new VkImageViewCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                image = 0xa001,
                viewType = VkImageViewType.VK_IMAGE_VIEW_TYPE_2D,
                format = VkFormat.VK_FORMAT_B8G8R8A8_UNORM,
                components = new VkComponentMapping { a = VkComponentSwizzle.VK_COMPONENT_SWIZZLE_ONE },
                subresourceRange = ColourRange,
            };
            ulong view = 0xa002;
            vn_encode_vkCreateImageView(enc, Reply, 0x3001, &info, null, &view);
        });
        Check("vkGetImageMemoryRequirements", enc =>
        {
            VkMemoryRequirements requirements;
            new Span<byte>(&requirements, sizeof(VkMemoryRequirements)).Fill(0x5A);
            vn_encode_vkGetImageMemoryRequirements(enc, Reply, 0x3001, 0xa001, &requirements);
        });
        Check("vkBindImageMemory", enc => vn_encode_vkBindImageMemory(enc, Reply, 0x3001, 0xa001, 0x9001, 4096));
        Check("vkGetImageSubresourceLayout", enc =>
        {
            var subresource = new VkImageSubresource { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT };
            VkSubresourceLayout layout;
            new Span<byte>(&layout, sizeof(VkSubresourceLayout)).Fill(0x5A);
            vn_encode_vkGetImageSubresourceLayout(enc, Reply, 0x3001, 0xa001, &subresource, &layout);
        });
        Check("vkCreateSemaphore", enc =>
        {
            var info = new VkSemaphoreCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
            ulong semaphore = 0xb001;
            vn_encode_vkCreateSemaphore(enc, Reply, 0x3001, &info, null, &semaphore);
        });
    }

    [Fact]
    public void ImageCommands()
    {
        Check("vkCmdPipelineBarrier.image", enc =>
        {
            var barrier = new VkImageMemoryBarrier
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                dstAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                oldLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED,
                newLayout = VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                srcQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED,
                dstQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED,
                image = 0xa001,
                subresourceRange = ColourRange,
            };
            vn_encode_vkCmdPipelineBarrier(enc, 0, 0x7001, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0, null, 0, null, 1, &barrier);
        });
        Check("vkCmdPipelineBarrier2", enc =>
        {
            var image = new VkImageMemoryBarrier2
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                srcStageMask = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,
                srcAccessMask = (ulong)VkAccessFlagBits2.VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,
                dstStageMask = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT,
                oldLayout = VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                newLayout = VkImageLayout.VK_IMAGE_LAYOUT_GENERAL,
                srcQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED,
                dstQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED,
                image = 0xa001,
                subresourceRange = ColourRange,
            };
            var memory = new VkMemoryBarrier2
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_BARRIER_2,
                srcStageMask = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_TRANSFER_BIT,
                srcAccessMask = (ulong)VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_WRITE_BIT,
                dstStageMask = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_HOST_BIT,
                dstAccessMask = (ulong)VkAccessFlagBits2.VK_ACCESS_2_HOST_READ_BIT,
            };
            var dependency = new VkDependencyInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                memoryBarrierCount = 1,
                pMemoryBarriers = &memory,
                imageMemoryBarrierCount = 1,
                pImageMemoryBarriers = &image,
            };
            vn_encode_vkCmdPipelineBarrier2(enc, 0, 0x7001, &dependency);
        });
        Check("vkCmdClearColorImage", enc =>
        {
            VkClearColorValue colour;
            colour.float32[0] = 0.25f;
            colour.float32[1] = 0.5f;
            colour.float32[2] = 0.75f;
            colour.float32[3] = 1;
            VkImageSubresourceRange range = ColourRange;
            vn_encode_vkCmdClearColorImage(enc, 0, 0x7001, 0xa001, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &colour, 1, &range);
        });
        static VkBufferImageCopy Copy() => new VkBufferImageCopy
        {
            bufferOffset = 256,
            imageSubresource = new VkImageSubresourceLayers { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT, layerCount = 1 },
            imageOffset = new VkOffset3D { x = 8, y = 16 },
            imageExtent = new VkExtent3D { width = 64, height = 32, depth = 1 },
        };
        Check("vkCmdCopyImageToBuffer", enc =>
        {
            VkBufferImageCopy copy = Copy();
            vn_encode_vkCmdCopyImageToBuffer(enc, 0, 0x7001, 0xa001, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 0x4001, 1, &copy);
        });
        Check("vkCmdCopyBufferToImage", enc =>
        {
            VkBufferImageCopy copy = Copy();
            vn_encode_vkCmdCopyBufferToImage(enc, 0, 0x7001, 0x4001, 0xa001, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
        });
    }

    [Fact]
    public void Graphics()
    {
        byte* main = Utf8("main");
        Check("vkCreateGraphicsPipelines", enc =>
        {
            VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[]
            {
                new VkPipelineShaderStageCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, stage = VkShaderStageFlagBits.VK_SHADER_STAGE_VERTEX_BIT, module = 0x6001, pName = main },
                new VkPipelineShaderStageCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, stage = VkShaderStageFlagBits.VK_SHADER_STAGE_FRAGMENT_BIT, module = 0x6004, pName = main },
            };
            var binding = new VkVertexInputBindingDescription { binding = 0, stride = 24, inputRate = VkVertexInputRate.VK_VERTEX_INPUT_RATE_VERTEX };
            VkVertexInputAttributeDescription* attributes = stackalloc VkVertexInputAttributeDescription[]
            {
                new VkVertexInputAttributeDescription { location = 0, binding = 0, format = VkFormat.VK_FORMAT_R32G32_SFLOAT, offset = 0 },
                new VkVertexInputAttributeDescription { location = 1, binding = 0, format = VkFormat.VK_FORMAT_R32G32B32A32_SFLOAT, offset = 8 },
            };
            var vertexInput = new VkPipelineVertexInputStateCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
                vertexBindingDescriptionCount = 1,
                pVertexBindingDescriptions = &binding,
                vertexAttributeDescriptionCount = 2,
                pVertexAttributeDescriptions = attributes,
            };
            var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                topology = VkPrimitiveTopology.VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST,
            };
            var viewport = new VkPipelineViewportStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO, viewportCount = 1, scissorCount = 1 };
            var rasterization = new VkPipelineRasterizationStateCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                polygonMode = VkPolygonMode.VK_POLYGON_MODE_FILL,
                cullMode = (uint)VkCullModeFlagBits.VK_CULL_MODE_NONE,
                frontFace = VkFrontFace.VK_FRONT_FACE_COUNTER_CLOCKWISE,
                lineWidth = 1,
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                rasterizationSamples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT,
            };
            var blendAttachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = 0xF };
            var blend = new VkPipelineColorBlendStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, attachmentCount = 1, pAttachments = &blendAttachment };
            VkDynamicState* states = stackalloc VkDynamicState[] { VkDynamicState.VK_DYNAMIC_STATE_VIEWPORT, VkDynamicState.VK_DYNAMIC_STATE_SCISSOR };
            var dynamic = new VkPipelineDynamicStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO, dynamicStateCount = 2, pDynamicStates = states };
            VkFormat format = VkFormat.VK_FORMAT_B8G8R8A8_UNORM;
            var rendering = new VkPipelineRenderingCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO, colorAttachmentCount = 1, pColorAttachmentFormats = &format };
            var info = new VkGraphicsPipelineCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                pNext = &rendering,
                stageCount = 2,
                pStages = stages,
                pVertexInputState = &vertexInput,
                pInputAssemblyState = &inputAssembly,
                pViewportState = &viewport,
                pRasterizationState = &rasterization,
                pMultisampleState = &multisample,
                pColorBlendState = &blend,
                pDynamicState = &dynamic,
                layout = 0x6002,
                basePipelineIndex = -1,
            };
            ulong pipeline = 0x6005;
            vn_encode_vkCreateGraphicsPipelines(enc, Reply, 0x3001, 0, 1, &info, null, &pipeline);
        });
        Check("vkCmdBeginRendering", enc =>
        {
            var colour = new VkRenderingAttachmentInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                imageView = 0xa002,
                imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                loadOp = VkAttachmentLoadOp.VK_ATTACHMENT_LOAD_OP_CLEAR,
                storeOp = VkAttachmentStoreOp.VK_ATTACHMENT_STORE_OP_STORE,
            };
            colour.clearValue.color.float32[0] = 0.1f;
            colour.clearValue.color.float32[1] = 0.2f;
            colour.clearValue.color.float32[2] = 0.3f;
            colour.clearValue.color.float32[3] = 1;
            var info = new VkRenderingInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_INFO,
                renderArea = new VkRect2D { extent = new VkExtent2D { width = 1280, height = 800 } },
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colour,
            };
            vn_encode_vkCmdBeginRendering(enc, 0, 0x7001, &info);
        });
        Check("vkCmdSetViewport", enc =>
        {
            var viewport = new VkViewport { width = 1280, height = 800, maxDepth = 1 };
            vn_encode_vkCmdSetViewport(enc, 0, 0x7001, 0, 1, &viewport);
        });
        Check("vkCmdSetScissor", enc =>
        {
            var scissor = new VkRect2D { extent = new VkExtent2D { width = 1280, height = 800 } };
            vn_encode_vkCmdSetScissor(enc, 0, 0x7001, 0, 1, &scissor);
        });
        Check("vkCmdBindVertexBuffers", enc =>
        {
            ulong* buffers = stackalloc ulong[] { 0x4001, 0x4002 };
            ulong* offsets = stackalloc ulong[] { 0, 96 };
            vn_encode_vkCmdBindVertexBuffers(enc, 0, 0x7001, 0, 2, buffers, offsets);
        });
        Check("vkCmdBindIndexBuffer", enc => vn_encode_vkCmdBindIndexBuffer(enc, 0, 0x7001, 0x4003, 16, VkIndexType.VK_INDEX_TYPE_UINT16));
        Check("vkCmdDraw", enc => vn_encode_vkCmdDraw(enc, 0, 0x7001, 3, 1, 0, 0));
        Check("vkCmdDrawIndexed", enc => vn_encode_vkCmdDrawIndexed(enc, 0, 0x7001, 6, 2, 3, -1, 1));
        Check("vkCmdEndRendering", enc => vn_encode_vkCmdEndRendering(enc, 0, 0x7001));
        Check("vkQueueSubmit.semaphores", enc =>
        {
            ulong wait = 0xb001, signal = 0xb002, buffer = 0x7001;
            uint stage = (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            var submit = new VkSubmitInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO,
                waitSemaphoreCount = 1,
                pWaitSemaphores = &wait,
                pWaitDstStageMask = &stage,
                commandBufferCount = 1,
                pCommandBuffers = &buffer,
                signalSemaphoreCount = 1,
                pSignalSemaphores = &signal,
            };
            vn_encode_vkQueueSubmit(enc, 0, 0x3002, 1, &submit, 0);
        });
    }

    [Fact]
    public void SamplersAndImageDescriptors()
    {
        Check("vkCreateSampler", enc =>
        {
            var info = new VkSamplerCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                magFilter = VkFilter.VK_FILTER_LINEAR,
                minFilter = VkFilter.VK_FILTER_NEAREST,
                mipmapMode = VkSamplerMipmapMode.VK_SAMPLER_MIPMAP_MODE_LINEAR,
                addressModeU = VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_REPEAT,
                addressModeV = VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                addressModeW = VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER,
                mipLodBias = 0.5f,
                anisotropyEnable = 1,
                maxAnisotropy = 4,
                compareOp = VkCompareOp.VK_COMPARE_OP_LESS,
                maxLod = 1000,                                  // VK_LOD_CLAMP_NONE
                borderColor = VkBorderColor.VK_BORDER_COLOR_FLOAT_OPAQUE_WHITE,
            };
            ulong sampler = 0xb001;
            vn_encode_vkCreateSampler(enc, Reply, 0x3001, &info, null, &sampler);
        });
        Check("vkDestroySampler", enc => vn_encode_vkDestroySampler(enc, 0, 0x3001, 0xb001, null));
        Check("vkCreateDescriptorSetLayout.images", enc =>
        {
            ulong* immutable = stackalloc ulong[] { 0xb001, 0xb002 };
            uint fragment = (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_FRAGMENT_BIT;
            VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[]
            {
                new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, descriptorCount = 2, stageFlags = fragment, pImmutableSamplers = immutable },
                new VkDescriptorSetLayoutBinding { binding = 1, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, descriptorCount = 1, stageFlags = fragment },
                new VkDescriptorSetLayoutBinding { binding = 2, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, descriptorCount = 1, stageFlags = (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT },
            };
            var info = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, bindingCount = 3, pBindings = bindings };
            ulong layout = 0x5004;
            vn_encode_vkCreateDescriptorSetLayout(enc, Reply, 0x3001, &info, null, &layout);
        });
        Check("vkUpdateDescriptorSets.images", enc =>
        {
            VkDescriptorImageInfo* images = stackalloc VkDescriptorImageInfo[]
            {
                new VkDescriptorImageInfo { imageView = 0xa002, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL },
                new VkDescriptorImageInfo { sampler = 0xb001, imageView = 0xa003, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_GENERAL },
            };
            var write = new VkWriteDescriptorSet
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                dstSet = 0x5005,
                descriptorCount = 2,
                descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                pImageInfo = images,
            };
            vn_encode_vkUpdateDescriptorSets(enc, 0, 0x3001, 1, &write, 0, null);
        });
    }

    [Fact]
    public void TimestampQueries()
    {
        Check("vkCreateQueryPool", enc =>
        {
            var info = new VkQueryPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, queryType = VkQueryType.VK_QUERY_TYPE_TIMESTAMP, queryCount = 12 };
            ulong pool = 0xc001;
            vn_encode_vkCreateQueryPool(enc, Reply, 0x3001, &info, null, &pool);
        });
        Check("vkDestroyQueryPool", enc => vn_encode_vkDestroyQueryPool(enc, 0, 0x3001, 0xc001, null));
        Check("vkGetQueryPoolResults", enc =>
        {
            ulong* results = stackalloc ulong[6];
            vn_encode_vkGetQueryPoolResults(enc, Reply, 0x3001, 0xc001, 3, 3, 6 * sizeof(ulong), results, 16,
                (uint)(VkQueryResultFlagBits.VK_QUERY_RESULT_64_BIT | VkQueryResultFlagBits.VK_QUERY_RESULT_WITH_AVAILABILITY_BIT));
        });
        Check("vkCmdResetQueryPool", enc => vn_encode_vkCmdResetQueryPool(enc, 0, 0x7001, 0xc001, 3, 3));
        Check("vkCmdWriteTimestamp", enc => vn_encode_vkCmdWriteTimestamp(enc, 0, 0x7001, VkPipelineStageFlagBits.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, 0xc001, 4));
    }

    [Fact]
    public void OverflowStopsTheCommand()
    {
        byte* small = stackalloc byte[16];
        var enc = new VnEncoder(small, 16);
        vn_encode_vkCmdDispatch(&enc, 0, 0x7001, 8, 4, 1);
        Assert.True(enc.Overflowed);
        Assert.True(enc.Length <= 16);
    }
}

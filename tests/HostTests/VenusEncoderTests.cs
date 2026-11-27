using System.Text;
using OsNet.Drivers.Virtio;
using OsNet.Vulkan;
using OsNet.Vulkan.Venus;
using static OsNet.Vulkan.Venus.VenusProtocol;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The generated Venus encoder against venus-protocol's own C encoder, the one Mesa's Venus driver is built from: each
/// case encodes the same call as its twin in tools/venus-vectors/vectors.c, and the streams must match byte for byte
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

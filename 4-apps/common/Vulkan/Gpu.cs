using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>
/// Plain Vulkan through an unmodified binding (Vortice.Vulkan): an instance, the first physical device with a compute
/// (or graphics) queue, a device with one queue, and the few helpers the samples share. Nothing here knows it runs on
/// os.net.
/// </summary>
internal sealed unsafe class Gpu : IDisposable
{
    public readonly VkInstance Instance;
    public readonly VkInstanceApi InstanceApi;
    public readonly VkPhysicalDevice PhysicalDevice;
    public readonly VkDevice Device;
    public readonly VkDeviceApi Api;
    public readonly VkQueue Queue;
    public readonly uint QueueFamily;
    public readonly string Name;
    /// <summary>The instance extensions asked for that the loader offers, and so enabled (a Windows loader has no VK_KHR_display).</summary>
    public readonly string[] InstanceExtensions;

    /// <summary>
    /// Vulkan 1.3's dynamic rendering and synchronization2 are there (enabled on a graphics device); else 1.1's render passes
    /// and barriers stand in (<see cref="Barriers"/>, <see cref="GraphicsPipelines"/>).
    /// </summary>
    public readonly bool Vulkan13;

    /// <summary>The queue's timestamps: how many bits count (0: it has none) and nanoseconds per tick.</summary>
    public readonly uint TimestampValidBits;
    public readonly float TimestampPeriod;

    /// <summary>VK_KHR_present_id and VK_KHR_present_wait were asked for, offered, and enabled with their features.</summary>
    public readonly bool PresentWait;

    /// <summary>VK_KHR_incremental_present was asked for and offered, and so enabled.</summary>
    public readonly bool IncrementalPresent;
    private readonly VkPhysicalDeviceMemoryProperties _memory;

    /// <param name="graphics">A queue that draws too, and on Vulkan 1.3, a device with dynamic rendering and synchronization2 enabled.</param>
    /// <param name="instanceExtensions">Instance extensions to enable (a surface's) where the loader offers them (<see cref="InstanceExtensions"/>).</param>
    /// <param name="deviceExtensions">Device extensions to enable (VK_KHR_swapchain).</param>
    /// <param name="preferredDevice">Part of the name of the device to use when there is one (llvmpipe: lavapipe, for reproducible frames).</param>
    /// <param name="vulkan13">False keeps to Vulkan 1.1 on a newer device: tests of that path.</param>
    public Gpu(string application, bool graphics = false, string[] instanceExtensions = null, string[] deviceExtensions = null, string preferredDevice = null,
        bool vulkan13 = true)
    {
        Check(vkInitialize(), "vkInitialize");
        InstanceExtensions = Offered(instanceExtensions ?? []);
        using (var extensions = new VkStringArray(InstanceExtensions))
        fixed (byte* name = System.Text.Encoding.UTF8.GetBytes(application + "\0"))
        {
            var app = new VkApplicationInfo { pApplicationName = name, applicationVersion = new VkVersion(1, 0, 0), apiVersion = VkVersion.Version_1_3 };
            var info = new VkInstanceCreateInfo { pApplicationInfo = &app, enabledExtensionCount = extensions.Length, ppEnabledExtensionNames = extensions };
            Check(vkCreateInstance(&info, out Instance), "vkCreateInstance");
        }
        InstanceApi = GetApi(Instance);

        uint count = 0;
        Check(InstanceApi.vkEnumeratePhysicalDevices(&count, null), "vkEnumeratePhysicalDevices");
        if (count == 0)
            throw new InvalidOperationException("no Vulkan physical device");
        VkPhysicalDevice* devices = stackalloc VkPhysicalDevice[(int)count];
        Check(InstanceApi.vkEnumeratePhysicalDevices(&count, devices), "vkEnumeratePhysicalDevices");
        PhysicalDevice = Pick(devices, count, graphics ? VkQueueFlags.Graphics | VkQueueFlags.Compute : VkQueueFlags.Compute, preferredDevice, out QueueFamily);

        VkPhysicalDeviceProperties properties;
        InstanceApi.vkGetPhysicalDeviceProperties(PhysicalDevice, &properties);
        Name = Marshal.PtrToStringUTF8((nint)properties.deviceName) ?? "?";
        Vulkan13 = vulkan13 && properties.apiVersion >= VkVersion.Version_1_3;     // both features are required in 1.3
        TimestampPeriod = properties.limits.timestampPeriod;
        VkQueueFamilyProperties* families = stackalloc VkQueueFamilyProperties[16];
        uint familyCount = 16;
        InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, families);
        TimestampValidBits = QueueFamily < familyCount ? families[QueueFamily].timestampValidBits : 0;
        VkPhysicalDeviceMemoryProperties memory;
        InstanceApi.vkGetPhysicalDeviceMemoryProperties(PhysicalDevice, &memory);
        _memory = memory;

        float priority = 1;
        var queue = new VkDeviceQueueCreateInfo { queueFamilyIndex = QueueFamily, queueCount = 1, pQueuePriorities = &priority };
        string[] wantedOnDevice = OfferedByDevice(deviceExtensions ?? []);
        PresentWait = Array.IndexOf(wantedOnDevice, "VK_KHR_present_id") >= 0 && Array.IndexOf(wantedOnDevice, "VK_KHR_present_wait") >= 0;
        if (!PresentWait)
            wantedOnDevice = Array.FindAll(wantedOnDevice, name => name is not ("VK_KHR_present_id" or "VK_KHR_present_wait"));
        var presentWait = new VkPhysicalDevicePresentWaitFeaturesKHR { presentWait = true };
        var presentId = new VkPhysicalDevicePresentIdFeaturesKHR { pNext = &presentWait, presentId = true };
        var features13 = new VkPhysicalDeviceVulkan13Features { pNext = PresentWait ? &presentId : null, dynamicRendering = true, synchronization2 = true };
        IncrementalPresent = Array.IndexOf(wantedOnDevice, "VK_KHR_incremental_present") >= 0;
        using var enabled = new VkStringArray(wantedOnDevice);
        var deviceInfo = new VkDeviceCreateInfo
        {
            pNext = graphics && Vulkan13 ? &features13 : PresentWait ? &presentId : null,
            queueCreateInfoCount = 1,
            pQueueCreateInfos = &queue,
            enabledExtensionCount = enabled.Length,
            ppEnabledExtensionNames = enabled,
        };
        VkDevice device;
        Check(InstanceApi.vkCreateDevice(PhysicalDevice, &deviceInfo, null, &device), "vkCreateDevice");
        Device = device;
        Api = GetApi(Instance, Device);
        VkQueue handle;
        Api.vkGetDeviceQueue(QueueFamily, 0, &handle);
        Queue = handle;
    }

    private static string[] Offered(string[] wanted)
    {
        if (wanted.Length == 0)
            return wanted;
        uint count = 0;
        Check(vkEnumerateInstanceExtensionProperties(&count, null), "vkEnumerateInstanceExtensionProperties");
        var offered = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* list = offered)
            Check(vkEnumerateInstanceExtensionProperties(&count, list), "vkEnumerateInstanceExtensionProperties");
        var names = new HashSet<string>();
        foreach (VkExtensionProperties extension in offered)
            names.Add(Marshal.PtrToStringUTF8((nint)extension.extensionName));
        return Array.FindAll(wanted, names.Contains);
    }

    /// <summary>The device extensions asked for that the physical device offers.</summary>
    private string[] OfferedByDevice(string[] wanted)
    {
        if (wanted.Length == 0)
            return wanted;
        uint count = 0;
        Check(InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, null, &count, null), "vkEnumerateDeviceExtensionProperties");
        var offered = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* list = offered)
            Check(InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, null, &count, list), "vkEnumerateDeviceExtensionProperties");
        var names = new HashSet<string>();
        foreach (VkExtensionProperties extension in offered)
            names.Add(Marshal.PtrToStringUTF8((nint)extension.extensionName));
        return Array.FindAll(wanted, names.Contains);
    }

    /// <summary>The preferred device if there is one, else a discrete GPU, else the first device; its first queue family with <paramref name="needed"/>.</summary>
    private VkPhysicalDevice Pick(VkPhysicalDevice* devices, uint count, VkQueueFlags needed, string preferred, out uint family)
    {
        VkQueueFamilyProperties* list = stackalloc VkQueueFamilyProperties[16];
        for (int pass = preferred != null ? 0 : 1; pass < 3; pass++)
        {
            for (uint i = 0; i < count; i++)
            {
                VkPhysicalDeviceProperties properties;
                InstanceApi.vkGetPhysicalDeviceProperties(devices[i], &properties);
                if (pass == 0 && Marshal.PtrToStringUTF8((nint)properties.deviceName)?.Contains(preferred, StringComparison.OrdinalIgnoreCase) != true)
                    continue;
                if (pass == 1 && properties.deviceType != VkPhysicalDeviceType.DiscreteGpu)
                    continue;
                uint families = 16;
                InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(devices[i], &families, list);
                for (uint f = 0; f < families; f++)
                {
                    if ((list[f].queueFlags & needed) == needed)
                    {
                        family = f;
                        return devices[i];
                    }
                }
            }
        }
        throw new InvalidOperationException("no Vulkan device with a " + needed + " queue");
    }

    public static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new VulkanFailure(what + " failed: " + result, result);
    }

    /// <summary>A memory type the buffer can use with <paramref name="wanted"/> properties, if any.</summary>
    public int MemoryType(uint bits, VkMemoryPropertyFlags wanted)
    {
        for (int i = 0; i < _memory.memoryTypeCount; i++)
        {
            if ((bits & (1u << i)) != 0 && (_memory.memoryTypes[i].propertyFlags & wanted) == wanted)
                return i;
        }
        return -1;
    }

    /// <summary>A storage (or vertex) buffer with its own memory: host-visible and mapped, or device-local.</summary>
    public GpuBuffer CreateBuffer(ulong size, bool hostVisible, VkBufferUsageFlags usage = VkBufferUsageFlags.StorageBuffer)
    {
        var info = new VkBufferCreateInfo
        {
            size = size,
            usage = usage | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst,
            sharingMode = VkSharingMode.Exclusive,
        };
        VkBuffer buffer;
        Check(Api.vkCreateBuffer(&info, null, &buffer), "vkCreateBuffer");
        VkMemoryRequirements requirements;
        Api.vkGetBufferMemoryRequirements(buffer, &requirements);
        // Host-visible memory the CPU reads back is cached if a type offers it: an uncached mapping reads at a fraction of the speed.
        VkMemoryPropertyFlags wanted = hostVisible ? VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent : VkMemoryPropertyFlags.DeviceLocal;
        int type = hostVisible ? MemoryType(requirements.memoryTypeBits, wanted | VkMemoryPropertyFlags.HostCached) : -1;
        if (type < 0)
            type = MemoryType(requirements.memoryTypeBits, wanted);
        if (type < 0)
            throw new InvalidOperationException("no memory type with " + wanted);
        var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
        VkDeviceMemory memory;
        Check(Api.vkAllocateMemory(&allocate, null, &memory), "vkAllocateMemory");
        Check(Api.vkBindBufferMemory(buffer, memory, 0), "vkBindBufferMemory");
        void* mapped = null;
        if (hostVisible)
            Check(Api.vkMapMemory(memory, 0, VK_WHOLE_SIZE, 0, &mapped), "vkMapMemory");
        return new GpuBuffer(this, buffer, memory, size, (byte*)mapped);
    }

    /// <summary>A compute pipeline from SPIR-V with <paramref name="bindings"/> storage buffers in set 0 and push constants.</summary>
    public Kernel CreateKernel(uint[] spirv, int bindings, uint pushConstantBytes, int sets = 1) => new Kernel(this, spirv, bindings, pushConstantBytes, sets);

    /// <summary>A compute pipeline whose push constants are a <typeparamref name="TPush"/>.</summary>
    public Kernel CreateKernel<TPush>(uint[] spirv, int bindings) where TPush : unmanaged => new Kernel(this, spirv, bindings, (uint)sizeof(TPush), 1);

    public CommandRecorder CreateRecorder() => new CommandRecorder(this);

    public void Dispose()
    {
        Api.vkDestroyDevice();
        InstanceApi.vkDestroyInstance();
    }
}

/// <summary>A failed Vulkan call, with its result (VK_ERROR_DEVICE_LOST when the GPU went away).</summary>
internal sealed class VulkanFailure(string message, VkResult result) : Exception(message)
{
    public VkResult Result => result;
}

internal sealed unsafe class GpuBuffer(Gpu gpu, VkBuffer buffer, VkDeviceMemory memory, ulong size, byte* mapped) : IDisposable
{
    public VkBuffer Buffer => buffer;
    public ulong Size => size;
    public byte* Mapped => mapped;

    public Span<T> As<T>() where T : unmanaged => new Span<T>(mapped, (int)(size / (ulong)sizeof(T)));

    public void Dispose()
    {
        gpu.Api.vkDestroyBuffer(buffer, null);
        gpu.Api.vkFreeMemory(memory, null);
    }
}

/// <summary>An optimally tiled 2D image in device-local memory, with a view of its one level and its layers (an array view when <paramref name="layers"/> is not 1).</summary>
internal sealed unsafe class GpuImage : IDisposable
{
    private readonly Gpu _gpu;
    private readonly VkDeviceMemory _memory;

    public GpuImage(Gpu gpu, VkExtent2D extent, VkFormat format, VkImageUsageFlags usage, VkImageAspectFlags aspect, int layers = 1)
    {
        _gpu = gpu;
        Extent = extent;
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(extent.width, extent.height, 1),
            mipLevels = 1,
            arrayLayers = (uint)layers,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        Gpu.Check(gpu.Api.vkCreateImage(&info, null, &image), "vkCreateImage");
        Image = image;
        VkMemoryRequirements requirements;
        gpu.Api.vkGetImageMemoryRequirements(image, &requirements);
        int type = gpu.MemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
        if (type < 0)
            throw new InvalidOperationException("no device-local memory for an image");
        var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
        VkDeviceMemory memory;
        Gpu.Check(gpu.Api.vkAllocateMemory(&allocate, null, &memory), "vkAllocateMemory");
        _memory = memory;
        Gpu.Check(gpu.Api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory");
        var viewInfo = new VkImageViewCreateInfo
        {
            image = image,
            viewType = layers == 1 ? VkImageViewType.Image2D : VkImageViewType.Image2DArray,
            format = format,
            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, (uint)layers),
        };
        VkImageView view;
        Gpu.Check(gpu.Api.vkCreateImageView(&viewInfo, null, &view), "vkCreateImageView");
        View = view;
    }

    public VkImage Image { get; }
    public VkImageView View { get; }
    public VkExtent2D Extent { get; }

    public void Dispose()
    {
        _gpu.Api.vkDestroyImageView(View, null);
        _gpu.Api.vkDestroyImage(Image, null);
        _gpu.Api.vkFreeMemory(_memory, null);
    }
}

/// <summary>A compute pipeline and descriptor sets of storage buffers for it.</summary>
internal sealed unsafe class Kernel : IDisposable
{
    private readonly Gpu _gpu;
    private readonly VkDescriptorSet[] _sets;
    private readonly int _bindings;

    public Kernel(Gpu gpu, uint[] spirv, int bindings, uint pushConstantBytes, int sets)
    {
        _gpu = gpu;
        _bindings = bindings;
        VkDescriptorSetLayoutBinding* layoutBindings = stackalloc VkDescriptorSetLayoutBinding[bindings];
        for (int i = 0; i < bindings; i++)
            layoutBindings[i] = new VkDescriptorSetLayoutBinding { binding = (uint)i, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
        var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = (uint)bindings, pBindings = layoutBindings };
        VkDescriptorSetLayout setLayout;
        Gpu.Check(gpu.Api.vkCreateDescriptorSetLayout(&layoutInfo, null, &setLayout), "vkCreateDescriptorSetLayout");
        SetLayout = setLayout;

        var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Compute, offset = 0, size = pushConstantBytes };
        var pipelineLayoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = pushConstantBytes != 0 ? 1u : 0u, pPushConstantRanges = &range };
        VkPipelineLayout pipelineLayout;
        Gpu.Check(gpu.Api.vkCreatePipelineLayout(&pipelineLayoutInfo, null, &pipelineLayout), "vkCreatePipelineLayout");
        Layout = pipelineLayout;

        VkShaderModule module;
        fixed (uint* code = spirv)
        {
            var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)(spirv.Length * 4), pCode = code };
            Gpu.Check(gpu.Api.vkCreateShaderModule(&moduleInfo, null, &module), "vkCreateShaderModule");
        }
        VkPipeline pipeline;
        fixed (byte* main = "main\0"u8)
        {
            var pipelineInfo = new VkComputePipelineCreateInfo
            {
                stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = main },
                layout = pipelineLayout,
                basePipelineIndex = -1,
            };
            Gpu.Check(gpu.Api.vkCreateComputePipelines(VkPipelineCache.Null, 1, &pipelineInfo, null, &pipeline), "vkCreateComputePipelines");
        }
        Pipeline = pipeline;
        gpu.Api.vkDestroyShaderModule(module, null);

        var poolSize = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = (uint)(bindings * sets) };
        var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = (uint)sets, poolSizeCount = 1, pPoolSizes = &poolSize };
        VkDescriptorPool pool;
        Gpu.Check(gpu.Api.vkCreateDescriptorPool(&poolInfo, null, &pool), "vkCreateDescriptorPool");
        Pool = pool;
        _sets = new VkDescriptorSet[sets];
        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[sets];
        for (int i = 0; i < sets; i++)
            layouts[i] = setLayout;
        var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = (uint)sets, pSetLayouts = layouts };
        fixed (VkDescriptorSet* output = _sets)
            Gpu.Check(gpu.Api.vkAllocateDescriptorSets(&allocate, output), "vkAllocateDescriptorSets");
    }

    public VkDescriptorSetLayout SetLayout { get; }
    public VkPipelineLayout Layout { get; }
    public VkPipeline Pipeline { get; }
    public VkDescriptorPool Pool { get; }

    public VkDescriptorSet Set(int index) => _sets[index];

    /// <summary>Binds the pipeline with set <paramref name="set"/> and dispatches into <paramref name="commands"/>, without a barrier.</summary>
    public void Record(VkCommandBuffer commands, int set, void* pushConstants, uint pushBytes, uint x, uint y = 1, uint z = 1)
    {
        _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, Pipeline);
        VkDescriptorSet descriptorSet = _sets[set];
        _gpu.Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Compute, Layout, 0, 1, &descriptorSet, 0, null);
        if (pushBytes != 0)
            _gpu.Api.vkCmdPushConstants(commands, Layout, VkShaderStageFlags.Compute, 0, pushBytes, pushConstants);
        _gpu.Api.vkCmdDispatch(commands, x, y, z);
    }

    /// <summary>Points set <paramref name="set"/>'s bindings at <paramref name="buffers"/>, in order.</summary>
    public void Bind(int set, params GpuBuffer[] buffers)
    {
        VkDescriptorBufferInfo* infos = stackalloc VkDescriptorBufferInfo[_bindings];
        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[_bindings];
        for (int i = 0; i < _bindings; i++)
        {
            infos[i] = new VkDescriptorBufferInfo { buffer = buffers[i].Buffer, offset = 0, range = VK_WHOLE_SIZE };
            writes[i] = new VkWriteDescriptorSet { dstSet = _sets[set], dstBinding = (uint)i, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &infos[i] };
        }
        _gpu.Api.vkUpdateDescriptorSets((uint)_bindings, writes, 0, null);
    }

    public void Dispose()
    {
        _gpu.Api.vkDestroyDescriptorPool(Pool, null);
        _gpu.Api.vkDestroyPipeline(Pipeline, null);
        _gpu.Api.vkDestroyPipelineLayout(Layout, null);
        _gpu.Api.vkDestroyDescriptorSetLayout(SetLayout, null);
    }
}

/// <summary>One command buffer and a fence: record, submit, wait; reusable without allocating.</summary>
internal sealed unsafe class CommandRecorder : IDisposable
{
    private readonly Gpu _gpu;
    private readonly VkCommandPool _pool;
    private readonly VkFence _fence;

    public CommandRecorder(Gpu gpu)
    {
        _gpu = gpu;
        var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = gpu.QueueFamily };
        VkCommandPool pool;
        Gpu.Check(gpu.Api.vkCreateCommandPool(&poolInfo, null, &pool), "vkCreateCommandPool");
        _pool = pool;
        var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer buffer;
        Gpu.Check(gpu.Api.vkAllocateCommandBuffers(&allocate, &buffer), "vkAllocateCommandBuffers");
        Buffer = buffer;
        var fenceInfo = new VkFenceCreateInfo();
        VkFence fence;
        Gpu.Check(gpu.Api.vkCreateFence(&fenceInfo, null, &fence), "vkCreateFence");
        _fence = fence;
    }

    public VkCommandBuffer Buffer { get; }

    public void Begin()
    {
        var info = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Gpu.Check(_gpu.Api.vkBeginCommandBuffer(Buffer, &info), "vkBeginCommandBuffer");
    }

    /// <summary>Binds <paramref name="kernel"/> with its set <paramref name="set"/> and dispatches; then a barrier makes its writes visible.</summary>
    public void Dispatch(Kernel kernel, int set, void* pushConstants, uint pushBytes, uint x, uint y = 1, uint z = 1)
    {
        kernel.Record(Buffer, set, pushConstants, pushBytes, x, y, z);
        var barrier = new VkMemoryBarrier { srcAccessMask = VkAccessFlags.ShaderWrite, dstAccessMask = VkAccessFlags.ShaderRead | VkAccessFlags.HostRead | VkAccessFlags.TransferRead };
        _gpu.Api.vkCmdPipelineBarrier(Buffer, VkPipelineStageFlags.ComputeShader, VkPipelineStageFlags.ComputeShader | VkPipelineStageFlags.Host | VkPipelineStageFlags.Transfer,
            0, 1, &barrier, 0, null, 0, null);
    }

    /// <summary><see cref="Dispatch(Kernel, int, void*, uint, uint, uint, uint)"/> with <paramref name="pushConstants"/> as the push constants.</summary>
    public void Dispatch<T>(Kernel kernel, int set, in T pushConstants, uint x, uint y = 1, uint z = 1) where T : unmanaged
    {
        fixed (T* push = &pushConstants)
            Dispatch(kernel, set, push, (uint)sizeof(T), x, y, z);
    }

    /// <summary>Copies the first <paramref name="bytes"/> of <paramref name="from"/> into <paramref name="to"/>; then a barrier makes them visible.</summary>
    public void Copy(GpuBuffer from, GpuBuffer to, ulong bytes)
    {
        var region = new VkBufferCopy { size = bytes };
        _gpu.Api.vkCmdCopyBuffer(Buffer, from.Buffer, to.Buffer, 1, &region);
        var barrier = new VkMemoryBarrier { srcAccessMask = VkAccessFlags.TransferWrite, dstAccessMask = VkAccessFlags.HostRead | VkAccessFlags.TransferRead | VkAccessFlags.ShaderRead };
        _gpu.Api.vkCmdPipelineBarrier(Buffer, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Host | VkPipelineStageFlags.Transfer | VkPipelineStageFlags.ComputeShader,
            0, 1, &barrier, 0, null, 0, null);
    }

    public void End() => Gpu.Check(_gpu.Api.vkEndCommandBuffer(Buffer), "vkEndCommandBuffer");

    /// <summary>Submits the recording and waits for the GPU to finish it.</summary>
    public void SubmitAndWait()
    {
        Submit();
        Wait();
    }

    /// <summary>Submits the recording, signalling the recorder's fence.</summary>
    public void Submit()
    {
        VkCommandBuffer buffer = Buffer;
        var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &buffer };
        Gpu.Check(_gpu.Api.vkQueueSubmit(_gpu.Queue, 1, &submit, _fence), "vkQueueSubmit");
    }

    /// <summary>Waits for the last submission and resets the fence.</summary>
    public void Wait()
    {
        VkFence fence = _fence;
        Gpu.Check(_gpu.Api.vkWaitForFences(1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        Gpu.Check(_gpu.Api.vkResetFences(1, &fence), "vkResetFences");
    }

    public void Dispose()
    {
        _gpu.Api.vkDestroyFence(_fence, null);
        _gpu.Api.vkDestroyCommandPool(_pool, null);
    }
}

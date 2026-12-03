using System.Runtime.InteropServices;
using OsNet.Apps;
using OsNet.Devices;
using OsNet.Platform;
using OsNet.Runtime;
using OsNet.Vulkan;
using OsNet.Vulkan.Abi;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;

namespace OsNet.Kernel.HostTests;

/// <summary>The Vulkan front end's own logic over a fake backend: handles, enumeration, validation, ownership (GPU-Plan.md V3).</summary>
[Collection(nameof(VulkanFrontEndTests))]
public unsafe class VulkanFrontEndTests : IDisposable
{
    private readonly FakeBackend _backend = new FakeBackend();

    public VulkanFrontEndTests() => VulkanDriver.Current = new VulkanDriver(_backend);

    public void Dispose() => VulkanDriver.Current = null;

    /// <summary>Owned by the host (app 0), as the scope says: outside os.net the engine cannot be asked whose code calls.</summary>
    private static nint CreateInstance()
    {
        var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
        nint instance;
        if (App.Current != null)
        {
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateInstance(&info, null, &instance));
            return instance;
        }
        using (App.Enter(new FakeApp(0)))
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateInstance(&info, null, &instance));
        return instance;
    }

    private static (nint Instance, nint Physical, nint Device, nint Queue) CreateDevice(VkPhysicalDeviceFeatures* features = null)
    {
        nint instance = CreateInstance();
        uint count = 1;
        nint physical;
        VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical);
        float priority = 1;
        var queue = new VkDeviceQueueCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueCount = 1, pQueuePriorities = &priority };
        var info = new VkDeviceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, queueCreateInfoCount = 1, pQueueCreateInfos = &queue, pEnabledFeatures = features };
        nint device, handle;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDevice(physical, &info, null, &device));
        VulkanAbi.vkGetDeviceQueue(device, 0, 0, &handle);
        return (instance, physical, device, handle);
    }

    [Fact]
    public void HandlesAreCheckedByKindAndGeneration()
    {
        var table = new HandleTable();
        var first = new Instance(0, "a", 0);
        ulong handle = table.Add(first);
        Assert.Same(first, table.Get<Instance>(handle));
        Assert.Null(table.Get<PhysicalDevice>(handle));
        table.Remove(first);
        Assert.Null(table.Get<Instance>(handle));
        var second = new Instance(0, "b", 0);
        ulong reused = table.Add(second);
        Assert.NotEqual(handle, reused);            // same slot, next generation
        Assert.Equal(handle & 0xFFFFFF, reused & 0xFFFFFF);
        Assert.Null(table.Get<Instance>(handle));
        Assert.Null(table.Get<Instance>(0));
        Assert.Null(table.Get<Instance>(0xDEADBEEF));
    }

    [Fact]
    public void WithoutABackendTheLoaderLoadsButHasNoDriver()
    {
        VulkanDriver.Current = new VulkanDriver(null);
        var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
        nint instance;
        Assert.Equal(VkResult.VK_ERROR_INCOMPATIBLE_DRIVER, VulkanAbi.vkCreateInstance(&info, null, &instance));
        uint version;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumerateInstanceVersion(&version));
        Assert.Equal(VkConstants.VK_API_VERSION_1_3, version);
    }

    /// <summary>
    /// Tech-Debt B21: an app started at boot beside a GPU driver that is still starting (<c>Gpu.Amd=queues</c>) gets an
    /// instance once the driver attaches its backend, and the answer "no driver" only once the start ended without one.
    /// </summary>
    [Fact]
    public void AnInstanceWaitsForABackendThatIsStarting()
    {
        var driver = new VulkanDriver(null);
        VulkanDriver.Current = driver;
        IDisposable starting = driver.BackendStarting();
        Assert.True(driver.IsBackendStarting);
        using (var attach = new Timer(_ =>
               {
                   driver.Attach(_backend);
                   starting.Dispose();
               }, null, 200, Timeout.Infinite))
        {
            long started = Environment.TickCount64;
            nint instance = CreateInstance();
            Assert.True(Environment.TickCount64 - started >= 150, "the instance waited for the backend");
            Assert.True(SpinWait.SpinUntil(() => !driver.IsBackendStarting, 5000));
            VulkanAbi.vkDestroyInstance(instance, null);
        }

        var failing = new VulkanDriver(null);
        VulkanDriver.Current = failing;
        IDisposable failed = failing.BackendStarting();
        using var end = new Timer(_ => failed.Dispose(), null, 100, Timeout.Infinite);
        var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
        nint none;
        Assert.Equal(VkResult.VK_ERROR_INCOMPATIBLE_DRIVER, VulkanAbi.vkCreateInstance(&info, null, &none));
        Assert.False(failing.IsBackendStarting);
        Assert.Null(failing.WaitForBackend(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void InstanceRefusesLayersAndExtensions()
    {
        byte* name = (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_wayland_surface");
        var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, enabledExtensionCount = 1, ppEnabledExtensionNames = &name };
        nint instance;
        Assert.Equal(VkResult.VK_ERROR_EXTENSION_NOT_PRESENT, VulkanAbi.vkCreateInstance(&info, null, &instance));
        info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, enabledLayerCount = 1, ppEnabledLayerNames = &name };
        Assert.Equal(VkResult.VK_ERROR_LAYER_NOT_PRESENT, VulkanAbi.vkCreateInstance(&info, null, &instance));
        Assert.Equal(0, VulkanDriver.Current.LiveObjects);
    }

    [Fact]
    public void PhysicalDevicesEnumerateInTwoCallsAndReportAtMostVulkan13()
    {
        nint instance = CreateInstance();
        uint count = 0;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, null));
        Assert.Equal(2u, count);
        nint* devices = stackalloc nint[2];
        count = 1;
        Assert.Equal(VkResult.VK_INCOMPLETE, VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, devices));
        count = 2;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, devices));
        Assert.NotEqual(devices[0], devices[1]);
        VkPhysicalDeviceProperties properties;
        VulkanAbi.vkGetPhysicalDeviceProperties(devices[0], &properties);
        Assert.Equal(VkConstants.VK_API_VERSION_1_3, properties.apiVersion);       // the fake reports 1.4
        uint families = 0;
        VulkanAbi.vkGetPhysicalDeviceQueueFamilyProperties(devices[0], &families, null);
        Assert.Equal(1u, families);
        VulkanAbi.vkDestroyInstance(instance, null);
        Assert.Equal(0, VulkanDriver.Current.LiveObjects);
        Assert.True(_backend.Sessions[0].Disposed);
    }

    [Fact]
    public void ProcAddressesFollowTheirLevel()
    {
        fixed (byte* create = "vkCreateInstance\0"u8, buffer = "vkCreateBuffer\0"u8, physical = "vkEnumeratePhysicalDevices\0"u8, unknown = "vkNoSuchThing\0"u8)
        {
            Assert.NotEqual(0, VulkanLibrary.vkGetInstanceProcAddr(0, create));
            Assert.Equal(0, VulkanLibrary.vkGetInstanceProcAddr(0, buffer));            // instance-level: needs an instance
            (nint instance, _, nint device, _) = CreateDevice();
            Assert.NotEqual(0, VulkanLibrary.vkGetInstanceProcAddr(instance, buffer));
            Assert.Equal(0, VulkanLibrary.vkGetInstanceProcAddr(instance, unknown));
            Assert.NotEqual(0, VulkanLibrary.vkGetDeviceProcAddr(device, buffer));
            Assert.Equal(0, VulkanLibrary.vkGetDeviceProcAddr(device, physical));      // not a device-level command
            Assert.Equal(VulkanLibrary.GetExport("vkCreateInstance"), VulkanLibrary.vkGetInstanceProcAddr(0, create));
        }
    }

    [Fact]
    public void TheLoaderLoadsByItsNames()
    {
        NativeLibraries.Register(VulkanLibrary.Names, VulkanLibrary.GetExport);
        fixed (byte* path = "/usr/lib64/libvulkan.so.1\0"u8, other = "libGL.so.1\0"u8, symbol = "vkGetInstanceProcAddr\0"u8)
        {
            nint library = NativeLibraries.LoadLibrary(path);
            Assert.NotEqual(0, library);
            Assert.Equal(0, NativeLibraries.LoadLibrary(other));
            Assert.Equal(VulkanLibrary.GetExport("vkGetInstanceProcAddr"), NativeLibraries.GetProcAddress(library, symbol));
        }
    }

    [Fact]
    public void DeviceCreationIsValidated()
    {
        nint instance = CreateInstance();
        uint count = 1;
        nint physical;
        VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical);
        float priority = 1;
        var queue = new VkDeviceQueueCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueFamilyIndex = 3, queueCount = 1, pQueuePriorities = &priority };
        var info = new VkDeviceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, queueCreateInfoCount = 1, pQueueCreateInfos = &queue };
        nint device;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateDevice(physical, &info, null, &device));
        queue.queueFamilyIndex = 0;
        queue.queueCount = 5;                       // the family has 4
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateDevice(physical, &info, null, &device));
        queue.queueCount = 2;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDevice(physical, &info, null, &device));
        nint first, second;
        VulkanAbi.vkGetDeviceQueue(device, 0, 0, &first);
        VulkanAbi.vkGetDeviceQueue(device, 0, 1, &second);
        Assert.NotEqual(first, second);
        Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkCreateDevice(0x1234, &info, null, &device));
    }

    [Fact]
    public void OnlyHostVisibleMemoryMapsAndOnlyOnce()
    {
        (_, _, nint device, _) = CreateDevice();
        var info = new VkMemoryAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = 4096, memoryTypeIndex = 0 };
        ulong local, visible;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateMemory(device, &info, null, &local));
        info.memoryTypeIndex = 1;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateMemory(device, &info, null, &visible));
        info.memoryTypeIndex = 9;
        ulong none;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkAllocateMemory(device, &info, null, &none));
        void* pointer;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkMapMemory(device, local, 0, VkConstants.VK_WHOLE_SIZE, 0, &pointer));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkMapMemory(device, visible, 16, VkConstants.VK_WHOLE_SIZE, 0, &pointer));
        Assert.Equal((nint)FakeMemory.Base + 16, (nint)pointer);
        Assert.Equal(VkResult.VK_ERROR_MEMORY_MAP_FAILED, VulkanAbi.vkMapMemory(device, visible, 0, 16, 0, &pointer));
        VulkanAbi.vkUnmapMemory(device, visible);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkMapMemory(device, visible, 0, 4096, 0, &pointer));
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkMapMemory(device, visible, 0, 4097, 0, &pointer));
    }

    [Fact]
    public void DescriptorWritesReachTheBackendWithIgnoredMembersCleared()
    {
        (_, _, nint device, _) = CreateDevice();
        var binding = new VkDescriptorSetLayoutBinding { binding = 1, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, descriptorCount = 1 };
        var layoutInfo = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, bindingCount = 1, pBindings = &binding };
        ulong layout, pool, set, buffer;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorSetLayout(device, &layoutInfo, null, &layout));
        var size = new VkDescriptorPoolSize { type = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, descriptorCount = 1 };
        var poolInfo = new VkDescriptorPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, maxSets = 1, poolSizeCount = 1, pPoolSizes = &size };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorPool(device, &poolInfo, null, &pool));
        var allocate = new VkDescriptorSetAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO, descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &layout };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateDescriptorSets(device, &allocate, &set));
        var bufferInfo = new VkBufferCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, size = 256, usage = 0x20 };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateBuffer(device, &bufferInfo, null, &buffer));

        var info = new VkDescriptorBufferInfo { buffer = buffer, offset = 0, range = VkConstants.VK_WHOLE_SIZE };
        var write = new VkWriteDescriptorSet
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
            dstSet = set,
            dstBinding = 1,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
            pBufferInfo = &info,
            pImageInfo = (VkDescriptorImageInfo*)0xBAD0,         // ignored for a buffer descriptor: may be garbage
            pTexelBufferView = (ulong*)0xBAD1,
        };
        VulkanAbi.vkUpdateDescriptorSets(device, 1, &write, 0, null);
        VkWriteDescriptorSet seen = Assert.Single(_backend.Device.Writes);
        Assert.True(seen.pImageInfo == null && seen.pTexelBufferView == null && seen.pBufferInfo == &info);

        write.dstBinding = 0;                                   // not in the layout: refused, not forwarded
        long invalid = VulkanDriver.Current.InvalidCalls;
        VulkanAbi.vkUpdateDescriptorSets(device, 1, &write, 0, null);
        Assert.Single(_backend.Device.Writes);
        Assert.Equal(invalid + 1, VulkanDriver.Current.InvalidCalls);
        info.range = 512;                                       // beyond the buffer
        write.dstBinding = 1;
        VulkanAbi.vkUpdateDescriptorSets(device, 1, &write, 0, null);
        Assert.Single(_backend.Device.Writes);
    }

    private static VkSamplerCreateInfo LinearSampler() => new VkSamplerCreateInfo
    {
        sType = VkStructureType.VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
        magFilter = VkFilter.VK_FILTER_LINEAR,
        minFilter = VkFilter.VK_FILTER_LINEAR,
        addressModeU = VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
        addressModeV = VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
        addressModeW = VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
        maxLod = 1,
    };

    [Fact]
    public void SamplersAreCheckedAgainstTheDevicesFeaturesAndLimits()
    {
        (_, _, nint device, _) = CreateDevice();
        VkSamplerCreateInfo info = LinearSampler();
        ulong sampler;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSampler(device, &info, null, &sampler));
        Assert.Equal(1, _backend.Device.Samplers);

        info.anisotropyEnable = 1;                              // the feature was not enabled
        info.maxAnisotropy = 4;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateSampler(device, &info, null, &sampler));
        var features = new VkPhysicalDeviceFeatures { samplerAnisotropy = 1 };
        (_, _, nint anisotropic, _) = CreateDevice(&features);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSampler(anisotropic, &info, null, &sampler));
        info.maxAnisotropy = 32;                                // beyond the limit
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateSampler(anisotropic, &info, null, &sampler));

        info = LinearSampler();
        info.unnormalizedCoordinates = 1;                       // needs one filter for both, no mip levels
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateSampler(device, &info, null, &sampler));
        info.maxLod = 0;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSampler(device, &info, null, &sampler));
        info = LinearSampler();
        info.addressModeU = VkSamplerAddressMode.VK_SAMPLER_ADDRESS_MODE_MIRROR_CLAMP_TO_EDGE;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateSampler(device, &info, null, &sampler));
        info = LinearSampler();
        var reduction = new VkBaseStructure { sType = (VkStructureType)1000130001 };       // VkSamplerReductionModeCreateInfo: not forwarded, so refused
        info.pNext = &reduction;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateSampler(device, &info, null, &sampler));
        Assert.Equal(1, _backend.Device.Samplers);
        VulkanAbi.vkDestroySampler(device, sampler, null);
    }

    /// <summary>A set of a combined image sampler (binding 0), a sampled image (1), a sampler (2), a storage image (3) and a combined image sampler with an immutable sampler (4).</summary>
    private static ulong ImageSet(nint device, ulong immutable, out ulong layout)
    {
        uint fragment = (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_FRAGMENT_BIT;
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[]
        {
            new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, descriptorCount = 1, stageFlags = fragment },
            new VkDescriptorSetLayoutBinding { binding = 1, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, descriptorCount = 1, stageFlags = fragment,
                                               pImmutableSamplers = (ulong*)0xBAD0 },               // ignored for an image without a sampler
            new VkDescriptorSetLayoutBinding { binding = 2, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER, descriptorCount = 1, stageFlags = fragment },
            new VkDescriptorSetLayoutBinding { binding = 3, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, descriptorCount = 1, stageFlags = fragment },
            new VkDescriptorSetLayoutBinding { binding = 4, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, descriptorCount = 1, stageFlags = fragment,
                                               pImmutableSamplers = &immutable },
        };
        var layoutInfo = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, bindingCount = 5, pBindings = bindings };
        ulong created, pool, set;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorSetLayout(device, &layoutInfo, null, &created));
        layout = created;
        var size = new VkDescriptorPoolSize { type = VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, descriptorCount = 8 };
        var poolInfo = new VkDescriptorPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, maxSets = 1, poolSizeCount = 1, pPoolSizes = &size };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorPool(device, &poolInfo, null, &pool));
        var allocate = new VkDescriptorSetAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO, descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &created };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateDescriptorSets(device, &allocate, &set));
        return set;
    }

    [Fact]
    public void ImageDescriptorsNeedTheirSamplersViewsUsageAndLayouts()
    {
        (_, _, nint device, _) = CreateDevice();
        VkSamplerCreateInfo samplerInfo = LinearSampler();
        ulong sampler, immutable;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSampler(device, &samplerInfo, null, &sampler));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSampler(device, &samplerInfo, null, &immutable));
        ulong set = ImageSet(device, immutable, out _);
        Assert.True(_backend.Device.LayoutBindings[1].pImmutableSamplers == null);
        Assert.True(_backend.Device.LayoutBindings[4].pImmutableSamplers != null);

        uint sampled = (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_SAMPLED_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_DST_BIT);
        ulong texture = View(device, Image(device, usage: sampled));
        ulong storage = View(device, Image(device, usage: (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_STORAGE_BIT));
        ulong attachment = View(device, Image(device));

        VkImageLayout readOnly = VkImageLayout.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, general = VkImageLayout.VK_IMAGE_LAYOUT_GENERAL;
        VkDescriptorImageInfo* infos = stackalloc VkDescriptorImageInfo[]
        {
            new VkDescriptorImageInfo { sampler = sampler, imageView = texture, imageLayout = readOnly },
            new VkDescriptorImageInfo { sampler = 0xBAD1, imageView = texture, imageLayout = readOnly },        // the sampler is ignored
            new VkDescriptorImageInfo { sampler = sampler, imageView = 0xBAD2, imageLayout = (VkImageLayout)77 },   // the image is ignored
            new VkDescriptorImageInfo { sampler = 0xBAD3, imageView = storage, imageLayout = general },
            new VkDescriptorImageInfo { sampler = 0xBAD4, imageView = texture, imageLayout = readOnly },        // the immutable sampler stands
        };
        VkDescriptorType[] types =
        [
            VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER,
            VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
        ];
        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[5];
        for (int i = 0; i < 5; i++)
        {
            writes[i] = new VkWriteDescriptorSet
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                dstSet = set,
                dstBinding = (uint)i,
                descriptorCount = 1,
                descriptorType = types[i],
                pImageInfo = &infos[i],
                pBufferInfo = (VkDescriptorBufferInfo*)0xBAD5,      // ignored for an image descriptor
            };
        }
        VulkanAbi.vkUpdateDescriptorSets(device, 5, writes, 0, null);
        Assert.Equal(5, _backend.Device.Writes.Count);
        Assert.All(_backend.Device.Writes, w => Assert.True(w.pBufferInfo == null && w.pTexelBufferView == null));
        List<VkDescriptorImageInfo> seen = _backend.Device.ImageInfos;
        Assert.Equal((sampler, texture), (seen[0].sampler, seen[0].imageView));
        Assert.Equal((0ul, texture), (seen[1].sampler, seen[1].imageView));
        Assert.Equal((sampler, 0ul, VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED), (seen[2].sampler, seen[2].imageView, seen[2].imageLayout));
        Assert.Equal((0ul, storage), (seen[3].sampler, seen[3].imageView));
        Assert.Equal((0ul, texture), (seen[4].sampler, seen[4].imageView));

        long invalid = VulkanDriver.Current.InvalidCalls;
        void Refused(int binding, VkDescriptorImageInfo info)
        {
            VkDescriptorImageInfo copy = info;
            VkWriteDescriptorSet write = writes[binding];
            write.pImageInfo = &copy;
            VulkanAbi.vkUpdateDescriptorSets(device, 1, &write, 0, null);
            Assert.Equal(5, _backend.Device.Writes.Count);
            Assert.Equal(++invalid, VulkanDriver.Current.InvalidCalls);
        }
        Refused(0, new VkDescriptorImageInfo { sampler = 0xBAD6, imageView = texture, imageLayout = readOnly });       // no such sampler
        Refused(0, new VkDescriptorImageInfo { sampler = sampler, imageView = attachment, imageLayout = readOnly });   // not a sampled image
        Refused(1, new VkDescriptorImageInfo { imageView = texture, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL });
        Refused(3, new VkDescriptorImageInfo { imageView = storage, imageLayout = readOnly });                         // storage is written: GENERAL
        Refused(3, new VkDescriptorImageInfo { imageView = texture, imageLayout = general });                          // not a storage image
    }

    [Fact]
    public void LayoutsRefuseUnknownImmutableSamplersAndInputAttachments()
    {
        (_, _, nint device, _) = CreateDevice();
        ulong forged = 0xBAD7;
        var binding = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER, descriptorCount = 1, pImmutableSamplers = &forged };
        var info = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, bindingCount = 1, pBindings = &binding };
        ulong layout;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateDescriptorSetLayout(device, &info, null, &layout));
        binding.pImmutableSamplers = null;
        binding.descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateDescriptorSetLayout(device, &info, null, &layout));
        binding.descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorSetLayout(device, &info, null, &layout));
    }

    [Fact]
    public void RecordingStateIsTrackedAndInvalidCallsFailTheRecording()
    {
        (_, _, nint device, nint queue) = CreateDevice();
        var poolInfo = new VkCommandPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
        ulong pool;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateCommandPool(device, &poolInfo, null, &pool));
        var allocate = new VkCommandBufferAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, commandPool = pool, commandBufferCount = 1 };
        nint buffer;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateCommandBuffers(device, &allocate, &buffer));
        var submit = new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, commandBufferCount = 1, pCommandBuffers = (ulong*)&buffer };
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkQueueSubmit(queue, 1, &submit, 0));        // never recorded

        VulkanAbi.vkCmdDispatch(buffer, 1, 1, 1);                                                                  // not recording: ignored
        Assert.Equal(0, _backend.Device.Dispatches);
        var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, flags = 1 };   // one-time submit
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBeginCommandBuffer(buffer, &begin));
        VulkanAbi.vkCmdDispatch(buffer, 4, 1, 1);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(buffer));
        Assert.Equal(1, _backend.Device.Dispatches);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkQueueSubmit(queue, 1, &submit, 0));
        Assert.Equal(1, _backend.Device.Submitted);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkQueueSubmit(queue, 1, &submit, 0));        // one-time: spent

        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkBeginCommandBuffer(buffer, &begin));      // no reset bit on the pool
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkResetCommandPool(device, pool, 0));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBeginCommandBuffer(buffer, &begin));
        VulkanAbi.vkCmdBindPipeline(buffer, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_COMPUTE, 0x777);         // not a pipeline
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(buffer));
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkQueueSubmit(queue, 1, &submit, 0));
    }

    [Fact]
    public void TimestampQueriesAreCheckedAgainstTheirPool()
    {
        (_, _, nint device, _) = CreateDevice();
        var info = new VkQueryPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, queryType = VkQueryType.VK_QUERY_TYPE_OCCLUSION, queryCount = 4 };
        ulong pool;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateQueryPool(device, &info, null, &pool));       // timestamps only
        info.queryType = VkQueryType.VK_QUERY_TYPE_TIMESTAMP;
        info.queryCount = 0;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateQueryPool(device, &info, null, &pool));
        info.queryCount = 4;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateQueryPool(device, &info, null, &pool));

        const uint BottomOfPipe = (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT;
        nint buffer = CommandBuffer(device, out _);
        Begin(buffer);
        VulkanAbi.vkCmdResetQueryPool(buffer, pool, 1, 3);
        VulkanAbi.vkCmdWriteTimestamp(buffer, BottomOfPipe, pool, 3);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(buffer));
        Assert.Contains("reset 1 3", _backend.Device.Calls);
        Assert.Contains($"timestamp {BottomOfPipe} 3", _backend.Device.Calls);

        Begin(buffer);
        VulkanAbi.vkCmdResetQueryPool(buffer, pool, 2, 3);                                                  // past the pool
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(buffer));
        Begin(buffer);
        VulkanAbi.vkCmdWriteTimestamp(buffer, BottomOfPipe, pool, 4);                                       // past the pool
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(buffer));
        Begin(buffer);
        VulkanAbi.vkCmdWriteTimestamp(buffer, BottomOfPipe | 1, pool, 0);                                   // two stages
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(buffer));

        const uint Bits64 = (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_64_BIT;
        const uint Availability = (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_WITH_AVAILABILITY_BIT;
        ulong* results = stackalloc ulong[4];
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetQueryPoolResults(device, pool, 1, 2, 16, results, 8, Bits64));
        Assert.Equal(101ul, results[0]);
        Assert.Equal(102ul, results[1]);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkGetQueryPoolResults(device, pool, 1, 2, 15, results, 8, Bits64));          // too small
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkGetQueryPoolResults(device, pool, 1, 2, 32, results, 8, Bits64 | Availability)); // overlapping
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetQueryPoolResults(device, pool, 1, 2, 32, results, 16, Bits64 | Availability));
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkGetQueryPoolResults(device, pool, 3, 2, 16, results, 8, Bits64));          // past the pool
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkGetQueryPoolResults(device, pool, 0, 1, 8, results, 6, 0));                // stride not whole results
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED,
            VulkanAbi.vkGetQueryPoolResults(device, pool, 0, 1, 8, results, 8, Bits64 | (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_PARTIAL_BIT));  // not for timestamps
        VulkanAbi.vkDestroyQueryPool(device, pool, null);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkGetQueryPoolResults(device, pool, 0, 1, 8, results, 8, Bits64));
    }

    [Fact]
    public void FencesWaitOnTheBackendAndReportLoss()
    {
        (_, _, nint device, _) = CreateDevice();
        var info = new VkFenceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO, flags = 1 };     // signalled
        ulong signalled, unsignalled;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateFence(device, &info, null, &signalled));
        info.flags = 0;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateFence(device, &info, null, &unsignalled));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetFenceStatus(device, signalled));
        Assert.Equal(VkResult.VK_NOT_READY, VulkanAbi.vkGetFenceStatus(device, unsignalled));
        ulong* both = stackalloc ulong[] { signalled, unsignalled };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForFences(device, 2, both, 0, 0));        // any
        Assert.Equal(VkResult.VK_TIMEOUT, VulkanAbi.vkWaitForFences(device, 2, both, 1, 0));        // all
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkResetFences(device, 1, &signalled));
        Assert.Equal(VkResult.VK_NOT_READY, VulkanAbi.vkGetFenceStatus(device, signalled));
        _backend.Sessions[0].Lost = true;
        Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkWaitForFences(device, 2, both, 1, ulong.MaxValue));
        Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkGetFenceStatus(device, signalled));
    }

    [Fact]
    public void StoppingAnAppReleasesItsInstancesAndAbortsTheirSessions()
    {
        nint mine;
        using (App.Enter(new FakeApp(7)))
            mine = CreateInstance();
        nint hosts = CreateInstance();
        VulkanDriver driver = VulkanDriver.Current;
        Assert.Equal(1, driver.CountOwnedBy(7));
        Assert.Equal(1, driver.ReleaseOwnedBy(7));
        Assert.Equal(0, driver.CountOwnedBy(7));
        Assert.True(_backend.Sessions[0].Aborted && _backend.Sessions[0].Disposed);
        Assert.False(_backend.Sessions[1].Disposed);
        uint count = 0;
        Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkEnumeratePhysicalDevices(mine, &count, null));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumeratePhysicalDevices(hosts, &count, null));
        VulkanAbi.vkDestroyInstance(mine, null);                // the app cleaning up after loss: harmless
        VulkanAbi.vkDestroyInstance(hosts, null);
        Assert.Equal(0, driver.LiveObjects);
    }

    private static nint CommandBuffer(nint device, out ulong pool)
    {
        var poolInfo = new VkCommandPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, flags = 2 };     // resettable buffers
        ulong created;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateCommandPool(device, &poolInfo, null, &created));
        pool = created;
        var allocate = new VkCommandBufferAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, commandPool = pool, commandBufferCount = 1 };
        nint buffer;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateCommandBuffers(device, &allocate, &buffer));
        return buffer;
    }

    private static void Begin(nint buffer)
    {
        var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBeginCommandBuffer(buffer, &begin));
    }

    private const uint AttachmentUsage = (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_SRC_BIT);

    /// <summary>A 2D image, bound to device-local memory of its own unless <paramref name="bound"/> is false.</summary>
    private static ulong Image(nint device, uint width = 64, uint height = 32, VkImageTiling tiling = VkImageTiling.VK_IMAGE_TILING_OPTIMAL, uint usage = AttachmentUsage, bool bound = true)
    {
        var info = new VkImageCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            imageType = VkImageType.VK_IMAGE_TYPE_2D,
            format = VkFormat.VK_FORMAT_B8G8R8A8_UNORM,
            extent = new VkExtent3D { width = width, height = height, depth = 1 },
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT,
            tiling = tiling,
            usage = usage,
        };
        ulong image;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImage(device, &info, null, &image));
        if (!bound)
            return image;
        var allocate = new VkMemoryAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = 4096, memoryTypeIndex = 0 };
        ulong memory;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateMemory(device, &allocate, null, &memory));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBindImageMemory(device, image, memory, 0));
        return image;
    }

    private static ulong View(nint device, ulong image)
    {
        var info = new VkImageViewCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
            image = image,
            viewType = VkImageViewType.VK_IMAGE_VIEW_TYPE_2D,
            format = VkFormat.VK_FORMAT_B8G8R8A8_UNORM,
            subresourceRange = new VkImageSubresourceRange { aspectMask = 1, levelCount = 1, layerCount = 1 },
        };
        ulong view;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImageView(device, &info, null, &view));
        return view;
    }

    private static ulong Semaphore(nint device)
    {
        var info = new VkSemaphoreCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
        ulong semaphore;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSemaphore(device, &info, null, &semaphore));
        return semaphore;
    }

    [Fact]
    public void ImagesAreCheckedAndCopiesStayInsideThem()
    {
        (_, _, nint device, _) = CreateDevice();
        ulong image = Image(device);
        var info = new VkImageCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, mipLevels = 1, arrayLayers = 1, samples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT, usage = 1 };
        ulong none;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateImage(device, &info, null, &none));      // no extent

        var view = new VkImageViewCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
            image = image,
            viewType = VkImageViewType.VK_IMAGE_VIEW_TYPE_2D,
            format = VkFormat.VK_FORMAT_B8G8R8A8_UNORM,
            subresourceRange = new VkImageSubresourceRange { aspectMask = 1, baseMipLevel = 1, levelCount = 1, layerCount = 1 },
        };
        ulong created;
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateImageView(device, &view, null, &created));    // one mip level only
        view.subresourceRange.baseMipLevel = 0;
        view.image = Image(device, bound: false);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateImageView(device, &view, null, &created));    // no memory yet
        view.image = image;
        view.subresourceRange.baseMipLevel = 0;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImageView(device, &view, null, &created));

        VkImageSubresource subresource = new VkImageSubresource { aspectMask = 1 };
        VkSubresourceLayout layout = default;
        long invalid = VulkanDriver.Current.InvalidCalls;
        VulkanAbi.vkGetImageSubresourceLayout(device, image, &subresource, &layout);          // optimal: no layout to tell
        Assert.Equal(invalid + 1, VulkanDriver.Current.InvalidCalls);
        VulkanAbi.vkGetImageSubresourceLayout(device, Image(device, tiling: VkImageTiling.VK_IMAGE_TILING_LINEAR), &subresource, &layout);
        Assert.Equal(256ul, layout.rowPitch);

        var bufferInfo = new VkBufferCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, size = 64 * 32 * 4, usage = 2 };
        ulong buffer;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateBuffer(device, &bufferInfo, null, &buffer));
        nint commands = CommandBuffer(device, out _);
        Begin(commands);
        var copy = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers { aspectMask = 1, layerCount = 1 },
            imageExtent = new VkExtent3D { width = 64, height = 32, depth = 1 },
        };
        VulkanAbi.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &copy);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(commands));
        Assert.Contains("copy to buffer", _backend.Device.Calls);

        Begin(commands);
        copy.bufferOffset = 4;                                  // one texel too far: the last row overruns the buffer
        VulkanAbi.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &copy);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(commands));
        Begin(commands);
        copy.bufferOffset = 0;
        copy.imageOffset.x = 1;                                 // past the image's right edge
        VulkanAbi.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &copy);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(commands));
        Assert.Single(_backend.Device.Calls, "copy to buffer");
    }

    [Fact]
    public void PresentLayoutsReachTheHostAsGeneral()
    {
        (_, _, nint device, _) = CreateDevice();
        ulong image = Image(device);
        nint commands = CommandBuffer(device, out _);
        Begin(commands);
        var barrier = new VkImageMemoryBarrier
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
            oldLayout = VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
            newLayout = VkImageLayout.VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
            image = image,
            subresourceRange = new VkImageSubresourceRange { aspectMask = 1, levelCount = 1, layerCount = 1 },
        };
        VulkanAbi.vkCmdPipelineBarrier(commands, 1, 1, 0, 0, null, 0, null, 1, &barrier);
        var barrier2 = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
            newLayout = VkImageLayout.VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
            image = image,
            subresourceRange = new VkImageSubresourceRange { aspectMask = 1, levelCount = VkConstants.VK_REMAINING_MIP_LEVELS, layerCount = VkConstants.VK_REMAINING_ARRAY_LAYERS },
        };
        var dependency = new VkDependencyInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEPENDENCY_INFO, imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier2 };
        VulkanAbi.vkCmdPipelineBarrier2(commands, &dependency);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(commands));
        Assert.Equal([VkImageLayout.VK_IMAGE_LAYOUT_GENERAL, VkImageLayout.VK_IMAGE_LAYOUT_GENERAL], _backend.Device.BarrierLayouts);
    }

    [Fact]
    public void GraphicsPipelinesReachTheBackendWithIgnoredStateCleared()
    {
        (_, _, nint device, _) = CreateDevice();
        var moduleInfo = new VkShaderModuleCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, codeSize = 20 };
        uint* code = stackalloc uint[5] { 0x07230203, 0, 0, 0, 0 };
        moduleInfo.pCode = code;
        ulong module, layout;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateShaderModule(device, &moduleInfo, null, &module));
        var layoutInfo = new VkPipelineLayoutCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreatePipelineLayout(device, &layoutInfo, null, &layout));
        fixed (byte* main = "main\0"u8)
        {
            VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[]
            {
                new VkPipelineShaderStageCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, stage = VkShaderStageFlagBits.VK_SHADER_STAGE_VERTEX_BIT, module = module, pName = main },
                new VkPipelineShaderStageCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, stage = VkShaderStageFlagBits.VK_SHADER_STAGE_FRAGMENT_BIT, module = module, pName = main },
            };
            var input = new VkPipelineVertexInputStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO };
            var assembly = new VkPipelineInputAssemblyStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO };
            var viewport = new VkPipelineViewportStateCreateInfo
            {
                sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                viewportCount = 1,
                pViewports = (VkViewport*)0xBAD0,               // dynamic: may be garbage
                scissorCount = 1,
                pScissors = (VkRect2D*)0xBAD1,
            };
            var raster = new VkPipelineRasterizationStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO, lineWidth = 1 };
            var multisample = new VkPipelineMultisampleStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO, rasterizationSamples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT };
            var attachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = 0xF };
            var blend = new VkPipelineColorBlendStateCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, attachmentCount = 1, pAttachments = &attachment };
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
                pVertexInputState = &input,
                pInputAssemblyState = &assembly,
                pTessellationState = (VkPipelineTessellationStateCreateInfo*)0xBAD2,     // no tessellation stages: ignored
                pViewportState = &viewport,
                pRasterizationState = &raster,
                pMultisampleState = &multisample,
                pDepthStencilState = (VkPipelineDepthStencilStateCreateInfo*)0xBAD3,      // no depth attachment: ignored
                pColorBlendState = &blend,
                pDynamicState = &dynamic,
                layout = layout,
            };
            ulong pipeline;
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateGraphicsPipelines(device, 0, 1, &info, null, &pipeline));
            VkGraphicsPipelineCreateInfo seen = _backend.Device.LastPipeline;
            Assert.True(seen.pTessellationState == null && seen.pDepthStencilState == null && seen.pNext != null);
            Assert.True(_backend.Device.LastViewport.pViewports == null && _backend.Device.LastViewport.pScissors == null);

            info.renderPass = 0x1234;                                                   // render passes are not implemented
            Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateGraphicsPipelines(device, 0, 1, &info, null, &pipeline));
            info.renderPass = 0;
            stages[1].stage = VkShaderStageFlagBits.VK_SHADER_STAGE_VERTEX_BIT;         // twice
            Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkCreateGraphicsPipelines(device, 0, 1, &info, null, &pipeline));
        }
    }

    [Fact]
    public void DrawsNeedRenderingAndAGraphicsPipeline()
    {
        (_, _, nint device, _) = CreateDevice();
        ulong image = Image(device);
        var viewInfo = new VkImageViewCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
            image = image,
            viewType = VkImageViewType.VK_IMAGE_VIEW_TYPE_2D,
            format = VkFormat.VK_FORMAT_B8G8R8A8_UNORM,
            subresourceRange = new VkImageSubresourceRange { aspectMask = 1, levelCount = 1, layerCount = 1 },
        };
        ulong view;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImageView(device, &viewInfo, null, &view));
        nint commands = CommandBuffer(device, out _);
        Begin(commands);
        VulkanAbi.vkCmdDraw(commands, 3, 1, 0, 0);                                   // outside rendering
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(commands));
        Assert.Equal(0, _backend.Device.Draws);

        Begin(commands);
        var colour = new VkRenderingAttachmentInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
            imageView = view,
            imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
            resolveImageView = 0xBAD,                                                // no resolve: ignored
        };
        var rendering = new VkRenderingInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_INFO, layerCount = 1, colorAttachmentCount = 1, pColorAttachments = &colour };
        VulkanAbi.vkCmdBeginRendering(commands, &rendering);
        VulkanAbi.vkCmdDraw(commands, 3, 1, 0, 0);                                   // no pipeline bound
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkEndCommandBuffer(commands));
        Assert.Equal(["begin rendering", "end rendering"], _backend.Device.Calls);  // the host's recording stays well formed
        Assert.Equal(0, _backend.Device.Draws);
    }

    [Fact]
    public void SemaphoreWaitsNeedASignalAndAcquiredOnesAreDropped()
    {
        (_, _, nint device, nint queue) = CreateDevice();
        ulong first = Semaphore(device), second = Semaphore(device);
        uint stage = 0x400;
        var waitFirst = new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, waitSemaphoreCount = 1, pWaitSemaphores = &first, pWaitDstStageMask = &stage };
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkQueueSubmit(queue, 1, &waitFirst, 0));     // nothing signals it: the host would hang

        VkSubmitInfo* batches = stackalloc VkSubmitInfo[]
        {
            new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, signalSemaphoreCount = 1, pSignalSemaphores = &first },
            waitFirst,
        };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkQueueSubmit(queue, 2, batches, 0));                         // signalled earlier in the same call
        Assert.Equal([first], _backend.Device.Batches[^1].Waits);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkQueueSubmit(queue, 1, &waitFirst, 0));     // consumed

        var signalBoth = new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, signalSemaphoreCount = 1, pSignalSemaphores = &second };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkQueueSubmit(queue, 1, &signalBoth, 0));
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkQueueSubmit(queue, 1, &signalBoth, 0));    // still pending: signalling again is invalid
        int submitted = _backend.Device.Batches.Count;
        VkSubmitInfo* refused = stackalloc VkSubmitInfo[] { waitFirst with { pWaitSemaphores = &second }, waitFirst };
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkQueueSubmit(queue, 2, refused, 0));        // the second batch fails: nothing moves
        Assert.Equal(submitted, _backend.Device.Batches.Count);
        var waitSecond = waitFirst with { pWaitSemaphores = &second };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkQueueSubmit(queue, 1, &waitSecond, 0));
    }

    private static nint CreatePresentingInstance()
    {
        byte** names = stackalloc byte*[] { (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_surface"), (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_display") };
        var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, enabledExtensionCount = 2, ppEnabledExtensionNames = names };
        nint instance;
        using (App.Enter(new FakeApp(9)))
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateInstance(&info, null, &instance));
        return instance;
    }

    /// <param name="presentWait">With VK_KHR_present_id and VK_KHR_present_wait, extensions and features.</param>
    private (nint Instance, nint Physical, nint Device, nint Queue, ulong Surface) CreatePresentingDevice(bool presentWait = false)
    {
        nint instance = CreatePresentingInstance();
        uint count = 1;
        nint physical;
        VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical);
        float priority = 1;
        var queue = new VkDeviceQueueCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueCount = 1, pQueuePriorities = &priority };
        byte** extensions = stackalloc byte*[]
        {
            (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_swapchain"), (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_present_id"),
            (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_present_wait"), (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_incremental_present"),
        };
        var waitFeature = new VkPhysicalDevicePresentWaitFeaturesKHR { sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_WAIT_FEATURES_KHR, presentWait = 1 };
        var idFeature = new VkPhysicalDevicePresentIdFeaturesKHR { sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_ID_FEATURES_KHR, pNext = &waitFeature, presentId = 1 };
        var info = new VkDeviceCreateInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
            pNext = presentWait ? &idFeature : null,
            queueCreateInfoCount = 1,
            pQueueCreateInfos = &queue,
            enabledExtensionCount = presentWait ? 4u : 1u,
            ppEnabledExtensionNames = extensions,
        };
        nint device, handle;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDevice(physical, &info, null, &device));
        VulkanAbi.vkGetDeviceQueue(device, 0, 0, &handle);

        VkDisplayPropertiesKHR display;
        count = 1;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceDisplayPropertiesKHR(physical, &count, &display));
        VkDisplayModePropertiesKHR mode;
        count = 1;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetDisplayModePropertiesKHR(physical, display.display, &count, &mode));
        var surfaceInfo = new VkDisplaySurfaceCreateInfoKHR
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_DISPLAY_SURFACE_CREATE_INFO_KHR,
            displayMode = mode.displayMode,
            transform = VkSurfaceTransformFlagBitsKHR.VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR,
            alphaMode = VkDisplayPlaneAlphaFlagBitsKHR.VK_DISPLAY_PLANE_ALPHA_OPAQUE_BIT_KHR,
            imageExtent = mode.parameters.visibleRegion,
        };
        ulong surface;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDisplayPlaneSurfaceKHR(instance, &surfaceInfo, null, &surface));
        return (instance, physical, device, handle, surface);
    }

    private static VkResult CreateSwapchain(nint device, ulong surface, uint width, uint height, ulong old, out ulong swapchain,
        VkPresentModeKHR mode = VkPresentModeKHR.VK_PRESENT_MODE_FIFO_KHR, uint images = 2)
    {
        var info = new VkSwapchainCreateInfoKHR
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR,
            surface = surface,
            minImageCount = images,
            imageFormat = VkFormat.VK_FORMAT_B8G8R8A8_UNORM,
            imageColorSpace = VkColorSpaceKHR.VK_COLOR_SPACE_SRGB_NONLINEAR_KHR,
            imageExtent = new VkExtent2D { width = width, height = height },
            imageArrayLayers = 1,
            imageUsage = (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
            preTransform = VkSurfaceTransformFlagBitsKHR.VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR,
            compositeAlpha = VkCompositeAlphaFlagBitsKHR.VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR,
            presentMode = mode,
            oldSwapchain = old,
        };
        ulong created;
        VkResult result = VulkanAbi.vkCreateSwapchainKHR(device, &info, null, &created);
        swapchain = created;
        return result;
    }

    /// <param name="changed">Rectangles for VK_KHR_incremental_present; null for none.</param>
    private static VkResult Present(nint queue, ulong swapchain, uint index, ulong wait, ulong presentId = 0, VkRectLayerKHR[] changed = null)
    {
        fixed (VkRectLayerKHR* rectangles = changed)
        {
            var region = new VkPresentRegionKHR { rectangleCount = (uint)(changed?.Length ?? 0), pRectangles = rectangles };
            var regions = new VkPresentRegionsKHR { sType = VkStructureType.VK_STRUCTURE_TYPE_PRESENT_REGIONS_KHR, swapchainCount = 1, pRegions = &region };
            var ids = new VkPresentIdKHR { sType = VkStructureType.VK_STRUCTURE_TYPE_PRESENT_ID_KHR, swapchainCount = 1, pPresentIds = &presentId,
                pNext = changed != null ? &regions : null };
            return PresentWith(queue, swapchain, index, wait, presentId != 0 ? &ids : changed != null ? &regions : null);
        }
    }

    private static VkResult PresentWith(nint queue, ulong swapchain, uint index, ulong wait, void* next)
    {
        var info = new VkPresentInfoKHR
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_PRESENT_INFO_KHR,
            pNext = next,
            waitSemaphoreCount = wait != 0 ? 1u : 0u,
            pWaitSemaphores = &wait,
            swapchainCount = 1,
            pSwapchains = &swapchain,
            pImageIndices = &index,
        };
        return VulkanAbi.vkQueuePresentKHR(queue, &info);
    }

    private static void Until(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.ElapsedMilliseconds < 5000, "timed out");
            Thread.Sleep(1);
        }
    }

    [Fact]
    public void TheScreenIsADisplayAndPresentationIsOffered()
    {
        uint count = 0;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumerateInstanceExtensionProperties(null, &count, null));
        Assert.Equal(2u, count);
        nint instance = CreatePresentingInstance();
        nint physical;
        count = 1;
        VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceDisplayPropertiesKHR(physical, &count, null));
        Assert.Equal(0u, count);                                    // no screen to lend

        var screen = new FakeScreen(1280, 800);
        VulkanDriver.Current.Screen = screen;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceDisplayPropertiesKHR(physical, &count, null));
        Assert.Equal(1u, count);
        VkDisplayPropertiesKHR display;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceDisplayPropertiesKHR(physical, &count, &display));
        Assert.Equal(1280u, display.physicalResolution.width);
        Assert.Equal("os.net screen", Marshal.PtrToStringUTF8((nint)display.displayName));
        VkDisplayModePropertiesKHR mode;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetDisplayModePropertiesKHR(physical, display.display, &count, &mode));
        Assert.Equal((1280u, 800u, 60000u), (mode.parameters.visibleRegion.width, mode.parameters.visibleRegion.height, mode.parameters.refreshRate));
        var create = new VkDisplayModeCreateInfoKHR { sType = VkStructureType.VK_STRUCTURE_TYPE_DISPLAY_MODE_CREATE_INFO_KHR, parameters = mode.parameters };
        create.parameters.visibleRegion.width = 640;
        ulong other;
        Assert.Equal(VkResult.VK_ERROR_INITIALIZATION_FAILED, VulkanAbi.vkCreateDisplayModeKHR(physical, display.display, &create, null, &other));     // no mode setting
    }

    [Fact]
    public void ASwapchainShowsItsImagesInPlaceAtThePortsPace()
    {
        var screen = new FakeScreen(1280, 800);
        VulkanDriver.Current.Screen = screen;
        (nint instance, nint physical, nint device, nint queue, ulong surface) = CreatePresentingDevice();
        VkSurfaceCapabilitiesKHR capabilities;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &capabilities));
        Assert.Equal(1280u, capabilities.currentExtent.width);
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out ulong swapchain));
        FakePort port = screen.Lease;
        Assert.NotNull(port);
        uint count = 0;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetSwapchainImagesKHR(device, swapchain, &count, null));
        Assert.Equal(3u, count);

        ulong acquired = Semaphore(device), rendered = Semaphore(device);
        uint index;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, acquired, 0, &index));
        uint stage = 0x400;
        var submit = new VkSubmitInfo
        {
            sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO,
            waitSemaphoreCount = 1,
            pWaitSemaphores = &acquired,
            pWaitDstStageMask = &stage,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &rendered,
        };
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkQueueSubmit(queue, 1, &submit, 0));
        Assert.Empty(_backend.Device.Batches[^1].Waits);              // the image was free: nothing for the host to wait on
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, index, rendered));
        Assert.Equal([rendered], _backend.Device.Batches[^1].Waits);   // the present's own batch consumes the signal
        Until(() => port.Shown.Count == 1);
        Assert.Equal(1280, port.Shown[0].Width);
        Assert.Equal(1280 * 4, port.Shown[0].Stride);

        // Every image can be acquired and presented; the one shown frees the one before it.
        for (int frame = 0; frame < 6; frame++)
        {
            ulong fence = Fence(device);
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, fence, &index));
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetFenceStatus(device, fence));       // signalled at once
            Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, index, 0));
        }
        Until(() => port.Shown.Count == 7);
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, Present(queue, swapchain, index, 0));     // not acquired any more
        Assert.True(port.ShownOffThePool);                                                      // the presenter is the swapchain's own thread (GPU-Perf-Plan.md F1)

        ulong image;
        count = 1;
        VulkanAbi.vkGetSwapchainImagesKHR(device, swapchain, &count, &image);
        long invalid = VulkanDriver.Current.InvalidCalls;
        VulkanAbi.vkDestroyImage(device, image, null);                                          // the swapchain's own
        Assert.Equal(invalid + 1, VulkanDriver.Current.InvalidCalls);

        VulkanAbi.vkDestroySwapchainKHR(device, swapchain, null);
        Assert.False(port.Disposed);                                                            // the surface keeps the lease
        Assert.Equal(1, port.Presents);                                                         // and shows the port's own surface again
        VulkanAbi.vkDestroySurfaceKHR(instance, surface, null);
        Assert.True(port.Disposed);
    }

    [Fact]
    public void PresentWaitsEndWhenAPresentWithTheIdIsShown()
    {
        var screen = new FakeScreen(1280, 800);
        VulkanDriver.Current.Screen = screen;
        (_, nint physical, nint device, nint queue, ulong surface) = CreatePresentingDevice(presentWait: true);
        var waitFeature = new VkPhysicalDevicePresentWaitFeaturesKHR { sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_WAIT_FEATURES_KHR };
        var features = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, pNext = &waitFeature };
        VulkanAbi.vkGetPhysicalDeviceFeatures2(physical, &features);
        Assert.Equal(1u, waitFeature.presentWait);
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out ulong swapchain));

        uint index;
        for (ulong id = 1; id <= 3; id++)
        {
            ulong fence = Fence(device);
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, fence, &index));
            Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, index, 0, id));
        }
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForPresentKHR(device, swapchain, 3, 5_000_000_000));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForPresentKHR(device, swapchain, 2, 0));               // a later one shown covers it
        Assert.Equal(VkResult.VK_TIMEOUT, VulkanAbi.vkWaitForPresentKHR(device, swapchain, 4, 0));

        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &index));
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, Present(queue, swapchain, index, 0, 3));                  // ids must increase
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, index, 0, 7));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForPresentKHR(device, swapchain, 5, 5_000_000_000));
        VulkanAbi.vkDestroySwapchainKHR(device, swapchain, null);
    }

    [Fact]
    public void APresentsDamageReachesThePortAndAMailboxUnitesWhatItReplaced()
    {
        var screen = new FakeScreen(1280, 800);
        VulkanDriver.Current.Screen = screen;
        (_, _, nint device, nint queue, ulong surface) = CreatePresentingDevice(presentWait: true);
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out ulong swapchain));
        FakePort port = screen.Lease;
        VkRectLayerKHR[] Rect(int x, int y, uint width, uint height) => [new VkRectLayerKHR { offset = new VkOffset2D { x = x, y = y }, extent = new VkExtent2D { width = width, height = height } }];

        uint index;
        ulong id = 0;
        void Frame(VkRectLayerKHR[] changed)
        {
            uint image;
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &image));
            Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, image, 0, ++id, changed));
            Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForPresentKHR(device, swapchain, id, 5_000_000_000));
        }
        Frame(Rect(10, 20, 30, 40));
        Frame(Rect(10, 20, 30, 40));
        Frame(Rect(1200, 700, 500, 500));                                                       // clipped to the image
        Frame([]);                                                                              // no rectangles: the whole image
        Assert.Equal([(0, 0, 1280, 800), (10, 20, 30, 40), (1200, 700, 80, 100), (0, 0, 1280, 800)], port.Damage);
        VulkanAbi.vkDestroySwapchainKHR(device, swapchain, null);

        // MAILBOX: a present replaced before it was shown hands its damage on to the one that replaced it (four images: one
        // shown, one held in the show, one queued, one replacing it).
        port.Damage.Clear();
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out swapchain, VkPresentModeKHR.VK_PRESENT_MODE_MAILBOX_KHR, images: 4));
        Frame(Rect(0, 0, 10, 10));
        port.Gate = new TaskCompletionSource();                                                 // the presenter busy with the next show
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &index));
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, index, 0, ++id, Rect(100, 100, 10, 10)));
        Until(() => port.Damage.Count == 2);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &index));
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, index, 0, ++id, Rect(200, 200, 10, 10)));  // queued
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &index));
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, index, 0, ++id, Rect(300, 300, 10, 10)));  // replaces it
        port.Gate.SetResult();
        port.Gate = null;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForPresentKHR(device, swapchain, id, 5_000_000_000));
        Assert.Equal((200, 200, 110, 110), port.Damage[^1]);
        VulkanAbi.vkDestroySwapchainKHR(device, swapchain, null);
    }

    [Fact]
    public void PresentIdsNeedTheirFeature()
    {
        var screen = new FakeScreen(1280, 800);
        VulkanDriver.Current.Screen = screen;
        (_, _, nint device, nint queue, ulong surface) = CreatePresentingDevice();
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out ulong swapchain));
        uint index;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &index));
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, Present(queue, swapchain, index, 0, 1));
        Assert.Equal(VkResult.VK_ERROR_VALIDATION_FAILED, VulkanAbi.vkWaitForPresentKHR(device, swapchain, 1, 0));
        VulkanAbi.vkDestroySwapchainKHR(device, swapchain, null);
    }

    [Fact]
    public void AMailboxShowsTheNewestPresentAndFreesTheOnesItReplaced()
    {
        var screen = new FakeScreen(1280, 800);
        VulkanDriver.Current.Screen = screen;
        (_, nint physical, nint device, nint queue, ulong surface) = CreatePresentingDevice();
        uint modeCount = 0;
        VkPresentModeKHR* modes = stackalloc VkPresentModeKHR[4];
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceSurfacePresentModesKHR(physical, surface, &modeCount, null));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceSurfacePresentModesKHR(physical, surface, &modeCount, modes));
        Assert.Contains(VkPresentModeKHR.VK_PRESENT_MODE_MAILBOX_KHR, new ReadOnlySpan<VkPresentModeKHR>(modes, (int)modeCount).ToArray());
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out ulong swapchain, VkPresentModeKHR.VK_PRESENT_MODE_MAILBOX_KHR));
        FakePort port = screen.Lease;
        port.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        uint first, second, third;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &first));
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, first, 0));
        Until(() => port.Shown.Count == 1);                                 // being shown: the presenter is busy with it
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &second));
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, second, 0));
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, Fence(device), &third));
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, third, 0));   // replaces the second: never blocks the app
        uint again;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, 0, 0, Fence(device), &again));
        Assert.Equal(second, again);                                        // replaced, its rendering done: free again
        Assert.Equal(VkResult.VK_SUCCESS, Present(queue, swapchain, again, 0));  // replaces the third in turn

        port.Gate.SetResult();
        port.Gate = null;
        Until(() => port.Shown.Count == 2);
        Thread.Sleep(20);
        Assert.Equal(2, port.Shown.Count);                                  // the replaced presents were never shown
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, 0, 0, Fence(device), &again));
        VulkanAbi.vkDestroySwapchainKHR(device, swapchain, null);
    }

    private static ulong Fence(nint device)
    {
        var info = new VkFenceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
        ulong fence;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateFence(device, &info, null, &fence));
        return fence;
    }

    [Fact]
    public void ModeChangesMakeTheSwapchainSuboptimalAndItsReplacementRetiresIt()
    {
        var screen = new FakeScreen(1280, 800);
        VulkanDriver.Current.Screen = screen;
        (_, nint physical, nint device, nint queue, ulong surface) = CreatePresentingDevice();
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out ulong first));
        uint index;
        ulong fence = Fence(device);
        screen.Lease.RequestedWidth = 1152;                                                     // the window was resized
        Assert.Equal(VkResult.VK_SUBOPTIMAL_KHR, VulkanAbi.vkAcquireNextImageKHR(device, first, ulong.MaxValue, 0, fence, &index));
        VkSurfaceCapabilitiesKHR capabilities;
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &capabilities));
        Assert.Equal(1152u, capabilities.currentExtent.width);
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1152, 800, first, out ulong second));
        Assert.Equal(VkResult.VK_ERROR_OUT_OF_DATE_KHR, Present(queue, first, index, 0));
        Assert.Equal(1152, screen.Lease.Width);                                                 // the port followed the mode
        VulkanAbi.vkDestroySwapchainKHR(device, first, null);
        ulong other = Fence(device);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, second, ulong.MaxValue, 0, other, &index));
        screen.Lease.Lose();
        Assert.Equal(VkResult.VK_ERROR_SURFACE_LOST_KHR, Present(queue, second, index, 0));
    }

    [Fact]
    public void AScreenInUseIsRefusedAndStoppingTheAppGivesTheScreenBack()
    {
        var screen = new FakeScreen(1280, 800) { InUse = true };
        VulkanDriver.Current.Screen = screen;
        (nint instance, _, nint device, _, ulong surface) = CreatePresentingDevice();
        Assert.Equal(VkResult.VK_ERROR_NATIVE_WINDOW_IN_USE_KHR, CreateSwapchain(device, surface, 1280, 800, 0, out _));
        screen.InUse = false;
        Assert.Equal(VkResult.VK_SUCCESS, CreateSwapchain(device, surface, 1280, 800, 0, out ulong swapchain));
        uint index;
        ulong fence = Fence(device);
        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, fence, &index));
        VulkanDriver driver = VulkanDriver.Current;
        Assert.Equal(1, driver.ReleaseOwnedBy(9));                                             // the app stopped with its swapchain live
        Assert.True(screen.Lease.Disposed);
        Assert.Equal(0, driver.LiveObjects);
        Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, 0, 0, fence, &index));
    }

    private sealed class FakeScreen(int width, int height) : IScreen
    {
        public bool InUse { get; set; }
        public FakePort Lease { get; private set; }
        public (int Width, int Height) Mode => (width, height);
        public int RefreshMillihertz => 60_000;
        public DisplayIdentity Display { get; set; }

        public IScreenLease TryAcquire() => InUse || Lease is { Disposed: false } ? null : Lease = new FakePort(width, height);
    }

    private sealed class FakePort(int width, int height) : IScreenLease
    {
        private readonly uint[] _row = new uint[4096];
        public List<ScanoutBuffer> Shown { get; } = new List<ScanoutBuffer>();
        public int Presents { get; private set; }
        public bool Disposed { get; private set; }
        public int Width { get; private set; } = width;
        public int Height => height;
        public int RequestedWidth { get; set; } = width;
        public int RequestedHeight => height;
        public bool CanScanOut => true;
        public int RefreshMillihertz => 1_000_000;                  // 1 ms between frames: the tests do not wait for 60 Hz
        public long NextRefresh(long timestamp)
        {
            long period = System.Diagnostics.Stopwatch.Frequency / 1000;
            return (timestamp + period - 1) / period * period;
        }
        public bool IsLost { get; private set; }
        public int Errors => 0;
        public event Action ModeRequested { add { } remove { } }

        public uint Pack(uint rgb) => rgb;
        public Span<uint> Row(int y) => _row;
        public void Present(int x, int y, int width, int height) => Presents++;

        public bool ApplyRequestedMode()
        {
            bool changed = Width != RequestedWidth;
            Width = RequestedWidth;
            return changed;
        }

        /// <summary>While set, a show is not taken until the test completes it: the presenter stays busy with it.</summary>
        public TaskCompletionSource Gate { get; set; }

        /// <summary>Whether every show so far came from a thread of its own rather than the thread pool.</summary>
        public bool ShownOffThePool { get; private set; } = true;

        /// <summary>The rectangle each show said changed.</summary>
        public List<(int X, int Y, int Width, int Height)> Damage { get; } = new List<(int, int, int, int)>();

        public void Show(ScanoutBuffer buffer, int x, int y, int width, int height)
        {
            lock (Shown)
            {
                Shown.Add(buffer);
                Damage.Add((x, y, width, height));
            }
            ShownOffThePool &= !Thread.CurrentThread.IsThreadPoolThread;
            Gate?.Task.Wait();
        }

        public void Lose() => IsLost = true;

        public void Dispose()
        {
            Disposed = true;
            IsLost = true;
        }
    }

    private sealed class FakeApp(int id) : IAppEnvironment
    {
        public int Id => id;
        public string Name => "fake";
        public string BaseDirectory => "/";
        public CancellationToken Stopping => CancellationToken.None;
        public IServiceProvider Services => null;
    }

    private sealed class FakeBackend : IGpuBackend
    {
        public List<FakeSession> Sessions { get; } = new List<FakeSession>();
        public FakeDevice Device { get; set; }
        public string Name => "fake";

        public IGpuSession Open(VkInstanceCreateInfo* info, ulong handle, IGpuObjects objects)
        {
            var session = new FakeSession(this);
            Sessions.Add(session);
            return session;
        }
    }

    private sealed class FakeSession(FakeBackend backend) : IGpuSession
    {
        public bool Lost { get; set; }
        public bool Aborted { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsLost => Lost || Aborted;
        public int CountAdapters() => 2;
        public IGpuAdapter[] OpenAdapters(ReadOnlySpan<ulong> handles) => handles.ToArray().Select(_ => (IGpuAdapter)new FakeAdapter(backend, this)).ToArray();
        public void Abort(string reason) => Aborted = true;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeAdapter(FakeBackend backend, FakeSession session) : IGpuAdapter
    {
        public void GetProperties(VkPhysicalDeviceProperties* properties)
            => *properties = new VkPhysicalDeviceProperties
            {
                apiVersion = VkConstants.VK_API_VERSION_1_4,
                limits = new VkPhysicalDeviceLimits { maxSamplerAnisotropy = 16, maxSamplerLodBias = 15 },
            };
        public void GetProperties2(VkPhysicalDeviceProperties2* properties) => GetProperties(&properties->properties);
        public void GetFeatures(VkPhysicalDeviceFeatures* features) => *features = default;
        public void GetFeatures2(VkPhysicalDeviceFeatures2* features) => features->features = default;

        public void GetMemoryProperties(VkPhysicalDeviceMemoryProperties* properties)
        {
            *properties = default;
            properties->memoryTypeCount = 2;
            properties->memoryTypes[0].propertyFlags = (uint)VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT;
            properties->memoryTypes[1].propertyFlags = (uint)(VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
            properties->memoryHeapCount = 1;
        }

        public int GetQueueFamilies(Span<VkQueueFamilyProperties> families)
        {
            if (families.Length > 0)
                families[0] = new VkQueueFamilyProperties { queueCount = 4, queueFlags = (uint)(VkQueueFlagBits.VK_QUEUE_COMPUTE_BIT | VkQueueFlagBits.VK_QUEUE_GRAPHICS_BIT), timestampValidBits = 64 };
            return 1;
        }

        public void GetFormatProperties(VkFormat format, VkFormatProperties* properties)
            => *properties = new VkFormatProperties { linearTilingFeatures = (uint)VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT };

        public VkResult GetImageFormatProperties(VkFormat format, VkImageType type, VkImageTiling tiling, uint usage, uint flags, VkImageFormatProperties* properties)
        {
            *properties = default;
            return VkResult.VK_SUCCESS;
        }
        public int GetExtensions(Span<VkExtensionProperties> extensions) => 0;
        public IGpuDevice CreateDevice(VkDeviceCreateInfo* info, ulong handle) => backend.Device = new FakeDevice(handle, session);
    }

    private sealed class FakeObject(ulong handle) : IGpuObject
    {
        public ulong Handle => handle;
    }

    private sealed unsafe class FakeMemory(ulong handle, ulong scanout = 0) : IGpuMemory
    {
        public static readonly byte* Base = (byte*)NativeMemory.AllocZeroed(8192);
        public ulong Handle => handle;
        public ulong Size => 4096;
        public ulong ScanoutResource => scanout;
        public byte* Map() => Base;
    }

    private sealed class FakeFence(ulong handle, bool signalled, FakeSession session) : IGpuFence
    {
        public bool Signalled { get; set; } = signalled;
        public ulong Handle => handle;
        public GpuWait Status => session.IsLost ? GpuWait.Lost : Signalled ? GpuWait.Signaled : GpuWait.Timeout;
        public bool IsPending => false;
        public GpuWait Wait(ulong timeoutNanoseconds) => Status;
        public ValueTask WaitAsync(CancellationToken cancellationToken = default) => default;
        public void Signal() => Signalled = true;
    }

    private sealed class FakeDevice(ulong handle, FakeSession session) : IGpuDevice, IGpuQueue, IGpuCommandBuffer
    {
        public List<VkWriteDescriptorSet> Writes { get; } = new List<VkWriteDescriptorSet>();
        public int Dispatches { get; private set; }
        public int Submitted { get; private set; }
        public int Draws { get; private set; }
        public List<string> Calls { get; } = new List<string>();
        /// <summary>The semaphores each submitted batch waited on and signalled, as handles.</summary>
        public List<(ulong[] Waits, ulong[] Signals)> Batches { get; } = new List<(ulong[], ulong[])>();
        public VkGraphicsPipelineCreateInfo LastPipeline;
        public VkPipelineViewportStateCreateInfo LastViewport;
        public List<VkImageLayout> BarrierLayouts { get; } = new List<VkImageLayout>();
        public ulong Handle => handle;

        public IGpuQueue OpenQueue(uint family, uint index, uint flags, ulong queue) => this;
        public IGpuMemory AllocateMemory(VkMemoryAllocateInfo* info, bool hostVisible, ulong memory) => new FakeMemory(memory, hostVisible ? memory : 0);
        public IGpuObject CreateBuffer(VkBufferCreateInfo* info, ulong buffer) => new FakeObject(buffer);
        public void GetBufferMemoryRequirements(IGpuObject buffer, VkMemoryRequirements* requirements) => *requirements = new VkMemoryRequirements { size = 256, alignment = 64, memoryTypeBits = 3 };
        public void BindBufferMemory(IGpuObject buffer, IGpuMemory memory, ulong offset) { }
        public IGpuObject CreateDescriptorSetLayout(VkDescriptorSetLayoutCreateInfo* info, ulong layout)
        {
            for (uint i = 0; i < info->bindingCount; i++)
                LayoutBindings.Add(info->pBindings[i]);
            return new FakeObject(layout);
        }
        public IGpuObject CreateDescriptorPool(VkDescriptorPoolCreateInfo* info, ulong pool) => new FakeObject(pool);

        public void AllocateDescriptorSets(VkDescriptorSetAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuObject> sets)
        {
            for (int i = 0; i < handles.Length; i++)
                sets[i] = new FakeObject(handles[i]);
        }

        public void FreeDescriptorSets(IGpuObject pool, ReadOnlySpan<ulong> sets) { }
        public void ResetDescriptorPool(IGpuObject pool) { }
        /// <summary>The image infos of the writes, as the backend saw them during the call.</summary>
        public List<VkDescriptorImageInfo> ImageInfos { get; } = new List<VkDescriptorImageInfo>();
        public List<VkDescriptorSetLayoutBinding> LayoutBindings { get; } = new List<VkDescriptorSetLayoutBinding>();
        public int Samplers { get; private set; }

        public void UpdateDescriptorSets(ReadOnlySpan<VkWriteDescriptorSet> writes, ReadOnlySpan<VkCopyDescriptorSet> copies)
        {
            Writes.AddRange(writes.ToArray());
            foreach (VkWriteDescriptorSet write in writes)
            {
                for (uint i = 0; write.pImageInfo != null && i < write.descriptorCount; i++)
                    ImageInfos.Add(write.pImageInfo[i]);
            }
        }

        public IGpuObject CreateSampler(VkSamplerCreateInfo* info, ulong sampler)
        {
            Samplers++;
            return new FakeObject(sampler);
        }
        public IGpuObject CreatePipelineLayout(VkPipelineLayoutCreateInfo* info, ulong layout) => new FakeObject(layout);
        public IGpuObject CreateShaderModule(VkShaderModuleCreateInfo* info, ulong module) => new FakeObject(module);
        public IGpuObject CreateComputePipeline(VkComputePipelineCreateInfo* info, ulong pipeline) => new FakeObject(pipeline);

        public IGpuObject CreateGraphicsPipeline(VkGraphicsPipelineCreateInfo* info, ulong pipeline)
        {
            LastPipeline = *info;
            if (info->pViewportState != null)
                LastViewport = *info->pViewportState;
            return new FakeObject(pipeline);
        }

        public Dictionary<ulong, uint> ImageWidths { get; } = new Dictionary<ulong, uint>();

        public IGpuObject CreateImage(VkImageCreateInfo* info, ulong image)
        {
            ImageWidths[image] = info->extent.width;
            return new FakeObject(image);
        }
        public void GetImageMemoryRequirements(IGpuObject image, VkMemoryRequirements* requirements) => *requirements = new VkMemoryRequirements { size = 4096, alignment = 256, memoryTypeBits = 3 };
        public void BindImageMemory(IGpuObject image, IGpuMemory memory, ulong offset) { }

        public void GetImageSubresourceLayout(IGpuObject image, VkImageSubresource* subresource, VkSubresourceLayout* layout)
            => *layout = new VkSubresourceLayout { rowPitch = ImageWidths[image.Handle] * 4, size = 4096 };

        public IGpuObject CreateImageView(VkImageViewCreateInfo* info, ulong view) => new FakeObject(view);
        public IGpuObject CreateSemaphore(VkSemaphoreCreateInfo* info, ulong semaphore) => new FakeObject(semaphore);
        public IGpuObject CreateCommandPool(VkCommandPoolCreateInfo* info, ulong pool) => new FakeObject(pool);
        public void ResetCommandPool(IGpuObject pool, uint flags) { }

        public void AllocateCommandBuffers(VkCommandBufferAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuCommandBuffer> buffers)
        {
            for (int i = 0; i < handles.Length; i++)
                buffers[i] = this;
        }

        public void FreeCommandBuffers(IGpuObject pool, ReadOnlySpan<ulong> buffers) { }
        public IGpuFence CreateFence(VkFenceCreateInfo* info, ulong fence) => new FakeFence(fence, info->flags != 0, session);

        public void ResetFences(ReadOnlySpan<ulong> fences)
        {
            foreach (ulong fence in fences)
                ((FakeFence)VulkanDriver.Current.Find(fence)).Signalled = false;
        }

        public void Destroy(IGpuObject obj) { }
        public void WaitIdle() { }
        public void DestroyDevice() { }

        public void Submit(in GpuSubmission submission, IGpuFence fence)
        {
            Submitted += submission.CommandBuffers.Length;
            foreach (GpuBatch batch in submission.Batches)
            {
                Batches.Add((submission.Waits.Slice(batch.FirstWait, batch.WaitCount).ToArray().Select(w => w.Handle).ToArray(),
                    submission.Signals.Slice(batch.FirstSignal, batch.SignalCount).ToArray().Select(w => w.Handle).ToArray()));
            }
            if (fence is FakeFence signalled)
                signalled.Signalled = true;
        }

        public void Begin(VkCommandBufferBeginInfo* info) { }
        public void End() { }
        public void Reset(uint flags) { }
        public void BindPipeline(VkPipelineBindPoint bindPoint, IGpuObject pipeline) { }
        public void BindDescriptorSets(VkPipelineBindPoint bindPoint, IGpuObject layout, uint firstSet, ReadOnlySpan<IGpuObject> sets, ReadOnlySpan<uint> dynamicOffsets) { }
        public void PushConstants(IGpuObject layout, uint stages, uint offset, ReadOnlySpan<byte> values) { }
        public void Dispatch(uint x, uint y, uint z) => Dispatches++;
        public void PipelineBarrier(uint sourceStages, uint destinationStages, uint dependencyFlags, ReadOnlySpan<VkMemoryBarrier> memory,
            ReadOnlySpan<VkBufferMemoryBarrier> buffers, ReadOnlySpan<VkImageMemoryBarrier> images)
        {
            foreach (VkImageMemoryBarrier barrier in images)
                BarrierLayouts.Add(barrier.newLayout);
        }

        public void PipelineBarrier2(VkDependencyInfo* dependency)
        {
            for (uint i = 0; i < dependency->imageMemoryBarrierCount; i++)
                BarrierLayouts.Add(dependency->pImageMemoryBarriers[i].newLayout);
        }

        public void CopyBuffer(IGpuObject source, IGpuObject destination, ReadOnlySpan<VkBufferCopy> regions) { }
        public void FillBuffer(IGpuObject destination, ulong offset, ulong size, uint data) { }
        public void UpdateBuffer(IGpuObject destination, ulong offset, ReadOnlySpan<byte> data) { }
        public void ClearColorImage(IGpuObject image, VkImageLayout layout, VkClearColorValue* color, ReadOnlySpan<VkImageSubresourceRange> ranges) => Calls.Add("clear");
        public void CopyBufferToImage(IGpuObject source, IGpuObject destination, VkImageLayout layout, ReadOnlySpan<VkBufferImageCopy> regions) => Calls.Add("copy to image");
        public void CopyImageToBuffer(IGpuObject source, VkImageLayout layout, IGpuObject destination, ReadOnlySpan<VkBufferImageCopy> regions) => Calls.Add("copy to buffer");
        public void CopyImage(IGpuObject source, VkImageLayout sourceLayout, IGpuObject destination, VkImageLayout destinationLayout, ReadOnlySpan<VkImageCopy> regions) => Calls.Add("copy image");
        public void BeginRendering(VkRenderingInfo* info) => Calls.Add("begin rendering");
        public void EndRendering() => Calls.Add("end rendering");
        public void SetViewports(uint first, ReadOnlySpan<VkViewport> viewports) { }
        public void SetScissors(uint first, ReadOnlySpan<VkRect2D> scissors) { }
        public void BindVertexBuffers(uint firstBinding, ReadOnlySpan<IGpuObject> buffers, ReadOnlySpan<ulong> offsets) { }
        public void BindIndexBuffer(IGpuObject buffer, ulong offset, VkIndexType type) { }
        public void Draw(uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance) => Draws++;
        public void DrawIndexed(uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance) => Draws++;

        public IGpuObject CreateQueryPool(VkQueryPoolCreateInfo* info, ulong pool)
        {
            Calls.Add($"query pool {info->queryCount}");
            return new FakeObject(pool);
        }

        /// <summary>Each query's result is its index plus 100, all available.</summary>
        public VkResult GetQueryPoolResults(IGpuObject pool, uint firstQuery, uint queryCount, nuint dataSize, void* data, ulong stride, uint flags)
        {
            Calls.Add($"results {firstQuery} {queryCount} {dataSize} {stride} {flags}");
            for (uint i = 0; i < queryCount; i++)
                *(ulong*)((byte*)data + i * stride) = firstQuery + i + 100;
            return VkResult.VK_SUCCESS;
        }

        public void ResetQueryPool(IGpuObject pool, uint firstQuery, uint queryCount) => Calls.Add($"reset {firstQuery} {queryCount}");
        public void WriteTimestamp(uint stage, IGpuObject pool, uint query) => Calls.Add($"timestamp {stage} {query}");
    }
}

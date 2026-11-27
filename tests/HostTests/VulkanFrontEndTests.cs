using System.Runtime.InteropServices;
using OsNet.Apps;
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

    private static (nint Instance, nint Physical, nint Device, nint Queue) CreateDevice()
    {
        nint instance = CreateInstance();
        uint count = 1;
        nint physical;
        VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical);
        float priority = 1;
        var queue = new VkDeviceQueueCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueCount = 1, pQueuePriorities = &priority };
        var info = new VkDeviceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, queueCreateInfoCount = 1, pQueueCreateInfos = &queue };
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

    [Fact]
    public void InstanceRefusesLayersAndExtensions()
    {
        byte* name = (byte*)Marshal.StringToCoTaskMemUTF8("VK_KHR_surface");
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
        public void GetProperties(VkPhysicalDeviceProperties* properties) => *properties = new VkPhysicalDeviceProperties { apiVersion = VkConstants.VK_API_VERSION_1_4 };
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
                families[0] = new VkQueueFamilyProperties { queueCount = 4, queueFlags = (uint)VkQueueFlagBits.VK_QUEUE_COMPUTE_BIT };
            return 1;
        }

        public void GetFormatProperties(VkFormat format, VkFormatProperties* properties) => *properties = default;
        public int GetExtensions(Span<VkExtensionProperties> extensions) => 0;
        public IGpuDevice CreateDevice(VkDeviceCreateInfo* info, ulong handle) => backend.Device = new FakeDevice(handle, session);
    }

    private sealed class FakeObject(ulong handle) : IGpuObject
    {
        public ulong Handle => handle;
    }

    private sealed unsafe class FakeMemory(ulong handle) : IGpuMemory
    {
        public static readonly byte* Base = (byte*)NativeMemory.AllocZeroed(8192);
        public ulong Handle => handle;
        public ulong Size => 4096;
        public byte* Map() => Base;
    }

    private sealed class FakeFence(ulong handle, bool signalled, FakeSession session) : IGpuFence
    {
        public bool Signalled { get; set; } = signalled;
        public ulong Handle => handle;
        public GpuWait Status => session.IsLost ? GpuWait.Lost : Signalled ? GpuWait.Signaled : GpuWait.Timeout;
        public bool IsPending => false;
        public GpuWait Wait(ulong timeoutNanoseconds) => Status;
    }

    private sealed class FakeDevice(ulong handle, FakeSession session) : IGpuDevice, IGpuQueue, IGpuCommandBuffer
    {
        public List<VkWriteDescriptorSet> Writes { get; } = new List<VkWriteDescriptorSet>();
        public int Dispatches { get; private set; }
        public int Submitted { get; private set; }
        public ulong Handle => handle;

        public IGpuQueue OpenQueue(uint family, uint index, uint flags, ulong queue) => this;
        public IGpuMemory AllocateMemory(VkMemoryAllocateInfo* info, bool hostVisible, ulong memory) => new FakeMemory(memory);
        public IGpuObject CreateBuffer(VkBufferCreateInfo* info, ulong buffer) => new FakeObject(buffer);
        public void GetBufferMemoryRequirements(IGpuObject buffer, VkMemoryRequirements* requirements) => *requirements = new VkMemoryRequirements { size = 256, alignment = 64, memoryTypeBits = 3 };
        public void BindBufferMemory(IGpuObject buffer, IGpuMemory memory, ulong offset) { }
        public IGpuObject CreateDescriptorSetLayout(VkDescriptorSetLayoutCreateInfo* info, ulong layout) => new FakeObject(layout);
        public IGpuObject CreateDescriptorPool(VkDescriptorPoolCreateInfo* info, ulong pool) => new FakeObject(pool);

        public void AllocateDescriptorSets(VkDescriptorSetAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuObject> sets)
        {
            for (int i = 0; i < handles.Length; i++)
                sets[i] = new FakeObject(handles[i]);
        }

        public void FreeDescriptorSets(IGpuObject pool, ReadOnlySpan<ulong> sets) { }
        public void ResetDescriptorPool(IGpuObject pool) { }
        public void UpdateDescriptorSets(ReadOnlySpan<VkWriteDescriptorSet> writes, ReadOnlySpan<VkCopyDescriptorSet> copies) => Writes.AddRange(writes.ToArray());
        public IGpuObject CreatePipelineLayout(VkPipelineLayoutCreateInfo* info, ulong layout) => new FakeObject(layout);
        public IGpuObject CreateShaderModule(VkShaderModuleCreateInfo* info, ulong module) => new FakeObject(module);
        public IGpuObject CreateComputePipeline(VkComputePipelineCreateInfo* info, ulong pipeline) => new FakeObject(pipeline);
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

        public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers, IGpuFence fence) => Submitted += commandBuffers.Length;

        public void Begin(VkCommandBufferBeginInfo* info) { }
        public void End() { }
        public void Reset(uint flags) { }
        public void BindPipeline(VkPipelineBindPoint bindPoint, IGpuObject pipeline) { }
        public void BindDescriptorSets(VkPipelineBindPoint bindPoint, IGpuObject layout, uint firstSet, ReadOnlySpan<IGpuObject> sets, ReadOnlySpan<uint> dynamicOffsets) { }
        public void PushConstants(IGpuObject layout, uint stages, uint offset, ReadOnlySpan<byte> values) { }
        public void Dispatch(uint x, uint y, uint z) => Dispatches++;
        public void PipelineBarrier(uint sourceStages, uint destinationStages, uint dependencyFlags, ReadOnlySpan<VkMemoryBarrier> memory, ReadOnlySpan<VkBufferMemoryBarrier> buffers) { }
        public void CopyBuffer(IGpuObject source, IGpuObject destination, ReadOnlySpan<VkBufferCopy> regions) { }
        public void FillBuffer(IGpuObject destination, ulong offset, ulong size, uint data) { }
        public void UpdateBuffer(IGpuObject destination, ulong offset, ReadOnlySpan<byte> data) { }
    }
}

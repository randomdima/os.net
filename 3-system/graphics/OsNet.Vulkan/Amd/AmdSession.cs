using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// One VkInstance on the AMD backend: its devices and, through them, every block of GPU memory its app holds. Disposing
    /// it is an app's teardown (GPU-Plan.md §4.4): the work it left in flight is drained, or the queue reset, and only then
    /// does its memory go back to the heaps.
    /// </summary>
    internal sealed class AmdSession(AmdBackend backend, IGpuObjects objects) : IGpuSession
    {
        private readonly List<AmdDevice> _devices = [];
        private string _lost;
        private int _disposed;

        public AmdBackend Backend => backend;
        public IGpuObjects Objects => objects;

        public bool IsLost => Volatile.Read(ref _lost) != null;

        public string LostReason => Volatile.Read(ref _lost);

        public int CountAdapters() => 1;

        public IGpuAdapter[] OpenAdapters(ReadOnlySpan<ulong> handles)
        {
            var adapters = new IGpuAdapter[handles.Length];
            for (int i = 0; i < adapters.Length; i++)
                adapters[i] = new AmdAdapter(this);
            return adapters;
        }

        public void Abort(string reason) => Lose(reason);

        /// <summary>Every later call fails with device loss, and fence waits wake within their poll.</summary>
        public void Lose(string reason) => Interlocked.CompareExchange(ref _lost, reason, null);

        internal void Add(AmdDevice device)
        {
            lock (_devices)
                _devices.Add(device);
        }

        internal void Remove(AmdDevice device)
        {
            lock (_devices)
                _devices.Remove(device);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Lose("its instance was released");
            AmdDevice[] devices;
            lock (_devices)
                devices = _devices.ToArray();
            foreach (AmdDevice device in devices)
                device.Teardown();
            backend.Closed(this);
        }
    }

    /// <summary>
    /// The 780M as Vulkan sees it on the AMD backend: one compute queue family, two memory types (§9's decision), compute
    /// limits as RADV reports them for GFX11 where they matter to the census's code, and nothing of graphics yet.
    /// </summary>
    internal sealed unsafe class AmdAdapter(AmdSession session) : IGpuAdapter
    {
        private const uint MemoryDeviceLocal = (uint)(VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT
                                                      | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT
                                                      | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);

        private const uint MemoryHostCached = (uint)(VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT
                                                     | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT
                                                     | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_CACHED_BIT);

        /// <summary>The memory type of the carve-out (device-local, write-combining for the CPU).</summary>
        public const uint DeviceLocalType = 0;

        /// <summary>The memory type of the pinned block (host-cached, snooped by the GPU).</summary>
        public const uint HostCachedType = 1;

        /// <summary>GFX11's CP timestamps count at 100 MHz (RADV: <c>timestampPeriod</c> = 1e6 / <c>clock_crystal_freq</c> in kHz).</summary>
        public const float TimestampPeriodNanoseconds = 10;

        public void GetProperties(VkPhysicalDeviceProperties* properties)
        {
            *properties = default;
            properties->apiVersion = VkConstants.VK_API_VERSION_1_3;
            properties->vendorID = 0x1002;
            properties->deviceID = session.Backend.Options.DeviceId;
            properties->deviceType = VkPhysicalDeviceType.VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU;
            AmdBackend.CopyName(session.Backend.Options.DeviceName, properties->deviceName, 256);
            ref VkPhysicalDeviceLimits l = ref properties->limits;
            // radv_get_physical_device_properties(): the limits the compute path meets.
            l.maxComputeSharedMemorySize = 65536;
            l.maxComputeWorkGroupCount[0] = l.maxComputeWorkGroupCount[1] = l.maxComputeWorkGroupCount[2] = 65535;
            l.maxComputeWorkGroupInvocations = 1024;
            l.maxComputeWorkGroupSize[0] = l.maxComputeWorkGroupSize[1] = l.maxComputeWorkGroupSize[2] = 1024;
            l.maxPushConstantsSize = 256;
            l.maxBoundDescriptorSets = 32;
            l.maxStorageBufferRange = uint.MaxValue;
            l.maxUniformBufferRange = uint.MaxValue;
            l.maxPerStageDescriptorStorageBuffers = 1 << 20;
            l.maxDescriptorSetStorageBuffers = 1 << 20;
            l.maxMemoryAllocationCount = uint.MaxValue;
            l.bufferImageGranularity = 1;
            l.minStorageBufferOffsetAlignment = 4;
            l.minUniformBufferOffsetAlignment = 4;
            l.nonCoherentAtomSize = 64;
            l.timestampComputeAndGraphics = 1;
            l.timestampPeriod = TimestampPeriodNanoseconds;
            l.maxSamplerAnisotropy = 16;
            l.maxSamplerLodBias = 15.996f;
        }

        public void GetProperties2(VkPhysicalDeviceProperties2* properties) => GetProperties(&properties->properties);

        /// <summary>No optional feature: R9's pipelines need none.</summary>
        public void GetFeatures(VkPhysicalDeviceFeatures* features) => *features = default;

        public void GetFeatures2(VkPhysicalDeviceFeatures2* features) => features->features = default;

        public void GetMemoryProperties(VkPhysicalDeviceMemoryProperties* properties)
        {
            *properties = default;
            properties->memoryHeapCount = 2;
            properties->memoryHeaps[0] = new VkMemoryHeap { size = session.Backend.DeviceLocalBytes, flags = (uint)VkMemoryHeapFlagBits.VK_MEMORY_HEAP_DEVICE_LOCAL_BIT };
            properties->memoryHeaps[1] = new VkMemoryHeap { size = session.Backend.HostBytes };
            properties->memoryTypeCount = 2;
            properties->memoryTypes[(int)DeviceLocalType] = new VkMemoryType { propertyFlags = MemoryDeviceLocal, heapIndex = 0 };
            properties->memoryTypes[(int)HostCachedType] = new VkMemoryType { propertyFlags = MemoryHostCached, heapIndex = 1 };
        }

        public int GetQueueFamilies(Span<VkQueueFamilyProperties> families)
        {
            if (families.Length > 0)
            {
                families[0] = new VkQueueFamilyProperties
                {
                    queueFlags = (uint)(VkQueueFlagBits.VK_QUEUE_COMPUTE_BIT | VkQueueFlagBits.VK_QUEUE_TRANSFER_BIT),
                    queueCount = 1,
                    timestampValidBits = 64,
                    minImageTransferGranularity = new VkExtent3D { width = 1, height = 1, depth = 1 },
                };
            }
            return 1;
        }

        /// <summary>No format has features: images are R10's.</summary>
        public void GetFormatProperties(VkFormat format, VkFormatProperties* properties) => *properties = default;

        public VkResult GetImageFormatProperties(VkFormat format, VkImageType type, VkImageTiling tiling, uint usage, uint flags, VkImageFormatProperties* properties)
        {
            *properties = default;
            return VkResult.VK_ERROR_FORMAT_NOT_SUPPORTED;
        }

        public int GetExtensions(Span<VkExtensionProperties> extensions) => 0;

        public IGpuDevice CreateDevice(VkDeviceCreateInfo* info, ulong handle)
        {
            if (session.IsLost)
                throw VulkanException.DeviceLost("amd: " + session.LostReason);
            var device = new AmdDevice(session, handle);
            session.Add(device);
            return device;
        }
    }
}

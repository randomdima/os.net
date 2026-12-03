using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// One VkInstance on the AMD backend: its devices and, through them, every block of GPU memory its app holds. Disposing
    /// it is an app's teardown (GPU-Plan.md §4.4): the work it left in flight is drained, or the queue reset, and only then
    /// does its memory go back to the heaps.
    /// </summary>
    internal sealed class AmdSession(AmdBackend backend, IGpuObjects objects, GpuMemoryAccount account) : IGpuSession
    {
        private readonly List<AmdDevice> _devices = [];
        private string _lost;
        private int _disposed;

        public AmdBackend Backend => backend;
        public IGpuObjects Objects => objects;

        /// <summary>The app's account, which every block its devices allocate is charged to.</summary>
        public GpuMemoryAccount Account => account;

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

        /// <summary>The app whose instance this is, as hangs and faults name it (GPU-Device-Plan.md R13a): the calling app's scope when it was opened.</summary>
        public string App { get; } = OsNet.Runtime.App.Current is { } app ? $"app {app.Name} ({app.Id})" : "an app outside any scope";

        /// <summary>Whether a device of this instance has a submission the GPU has not finished.</summary>
        internal bool HasWorkInFlight
        {
            get
            {
                lock (_devices)
                {
                    foreach (AmdDevice device in _devices)
                    {
                        if (device.Busy)
                            return true;
                    }
                }
                return false;
            }
        }

        public override string ToString() => App;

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
    /// The 780M as Vulkan sees it on the AMD backend: a compute queue family and a graphics one, two memory types (§9's
    /// decision), the census's formats (GPU-Shader-Census.md §2) and limits as RADV reports them for GFX11 where they
    /// matter to the census's code.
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

        /// <summary>
        /// The queue families: 0 the compute queue (compute and transfer), 1 the graphics ring (graphics, compute, transfer).
        /// RADV lists graphics first; compute first keeps R9's compute-only apps, which take the first family with compute, on
        /// the compute queue they were checked on.
        /// </summary>
        public const uint ComputeFamily = 0, GraphicsFamily = 1;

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
            // radv_get_physical_device_properties(): what the census's graphics meets.
            l.maxImageDimension1D = l.maxImageDimension2D = 16384;
            l.maxImageArrayLayers = 8192;
            l.maxFramebufferWidth = l.maxFramebufferHeight = 16384;
            l.maxFramebufferLayers = 1024;
            l.maxColorAttachments = 8;
            l.maxViewports = 1;
            l.maxViewportDimensions[0] = l.maxViewportDimensions[1] = 16384;
            l.viewportBoundsRange[0] = -32768;
            l.viewportBoundsRange[1] = 32767;
            l.maxVertexInputAttributes = 32;
            l.maxVertexInputBindings = 32;
            l.maxVertexInputAttributeOffset = 4095;
            l.maxVertexInputBindingStride = 2048;
            l.maxVertexOutputComponents = 128;
            l.maxFragmentInputComponents = 128;
            l.maxFragmentOutputAttachments = 8;
            l.maxDrawIndexedIndexValue = uint.MaxValue;
            l.maxPerStageDescriptorSamplers = l.maxPerStageDescriptorSampledImages = l.maxPerStageDescriptorStorageImages = 1 << 20;
            l.maxDescriptorSetSamplers = l.maxDescriptorSetSampledImages = l.maxDescriptorSetStorageImages = 1 << 20;
            l.framebufferColorSampleCounts = l.framebufferDepthSampleCounts = l.framebufferNoAttachmentsSampleCounts = (uint)VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT;
            l.sampledImageColorSampleCounts = l.sampledImageDepthSampleCounts = l.storageImageSampleCounts = (uint)VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT;
            l.maxSamplerLodBias = 15.996f;
            l.minMemoryMapAlignment = 4096;
            l.optimalBufferCopyOffsetAlignment = 1;
            l.optimalBufferCopyRowPitchAlignment = 1;
            l.subPixelPrecisionBits = 8;
            l.subTexelPrecisionBits = 8;
            l.mipmapPrecisionBits = 8;
            l.pointSizeGranularity = 1.0f / 8;
            l.lineWidthGranularity = 1.0f / 8;
            l.lineWidthRange[0] = l.lineWidthRange[1] = 1;
            l.pointSizeRange[0] = l.pointSizeRange[1] = 1;
            l.discreteQueuePriorities = 2;
            l.maxClipDistances = 8;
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
            for (int i = 0; i < Math.Min(families.Length, 2); i++)
            {
                families[i] = new VkQueueFamilyProperties
                {
                    queueFlags = (uint)(VkQueueFlagBits.VK_QUEUE_COMPUTE_BIT | VkQueueFlagBits.VK_QUEUE_TRANSFER_BIT
                                        | (i == GraphicsFamily ? VkQueueFlagBits.VK_QUEUE_GRAPHICS_BIT : 0)),
                    queueCount = 1,
                    timestampValidBits = 64,
                    minImageTransferGranularity = new VkExtent3D { width = 1, height = 1, depth = 1 },
                };
            }
            return 2;
        }

        private const uint SampledFeatures = (uint)(VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT
                                                    | VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_TRANSFER_SRC_BIT | VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_TRANSFER_DST_BIT);
        private const uint ColorFeatures = (uint)(VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT | VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BLEND_BIT);
        private const uint StorageFeatures = (uint)VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT;
        private const uint DepthFeatures = (uint)VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT;
        private const uint VertexFeatures = (uint)VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_VERTEX_BUFFER_BIT;

        /// <summary>
        /// The census's formats only (<see cref="ImageFormats"/>): colour formats sampled, rendered and blended into, copied,
        /// stored by shaders (RGBA, not BGRA, as RADV); D32 as a depth attachment, optimal tiling only (the DB has no linear
        /// mode); the float vertex formats.
        /// </summary>
        public void GetFormatProperties(VkFormat format, VkFormatProperties* properties)
        {
            *properties = default;
            switch (format)
            {
                case VkFormat.VK_FORMAT_B8G8R8A8_UNORM or VkFormat.VK_FORMAT_B8G8R8A8_SRGB:
                    properties->optimalTilingFeatures = properties->linearTilingFeatures = SampledFeatures | ColorFeatures;
                    break;
                case VkFormat.VK_FORMAT_R8G8B8A8_UNORM:
                    properties->optimalTilingFeatures = properties->linearTilingFeatures = SampledFeatures | ColorFeatures | StorageFeatures;
                    break;
                case VkFormat.VK_FORMAT_R8G8B8A8_SRGB or VkFormat.VK_FORMAT_R8_UNORM:
                    properties->optimalTilingFeatures = properties->linearTilingFeatures = SampledFeatures | ColorFeatures;
                    break;
                case VkFormat.VK_FORMAT_D32_SFLOAT:
                    properties->optimalTilingFeatures = DepthFeatures | (uint)VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT;
                    break;
                case VkFormat.VK_FORMAT_R32G32_SFLOAT or VkFormat.VK_FORMAT_R32G32B32_SFLOAT or VkFormat.VK_FORMAT_R32G32B32A32_SFLOAT:
                    properties->bufferFeatures = VertexFeatures;
                    break;
            }
        }

        public VkResult GetImageFormatProperties(VkFormat format, VkImageType type, VkImageTiling tiling, uint usage, uint flags, VkImageFormatProperties* properties)
        {
            *properties = default;
            VkFormatProperties features;
            GetFormatProperties(format, &features);
            uint have = tiling == VkImageTiling.VK_IMAGE_TILING_LINEAR ? features.linearTilingFeatures : features.optimalTilingFeatures;
            if (type != VkImageType.VK_IMAGE_TYPE_2D || have == 0 || flags != 0)
                return VkResult.VK_ERROR_FORMAT_NOT_SUPPORTED;
            *properties = new VkImageFormatProperties
            {
                maxExtent = new VkExtent3D { width = 16384, height = 16384, depth = 1 },
                maxMipLevels = 1,
                maxArrayLayers = 8192,
                sampleCounts = (uint)VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT,
                maxResourceSize = 1UL << 31,
            };
            return VkResult.VK_SUCCESS;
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

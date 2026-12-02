using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.FrontEnd
{
    /// <summary>A Vulkan object of the front end: its handle, the instance it belongs to, and its backend object.</summary>
    internal abstract class VkObject
    {
        protected VkObject(Instance instance) => Instance = instance ?? (Instance)this;

        public ulong Handle { get; set; }
        public abstract ObjectKind Kind { get; }

        /// <summary>The instance whose app owns it; everything goes with the instance.</summary>
        public Instance Instance { get; }
    }

    /// <summary>A VkInstance: one app's session with a backend, and every object made through it.</summary>
    internal sealed class Instance(int owner, string applicationName, uint apiVersion) : VkObject(null)
    {
        public override ObjectKind Kind => ObjectKind.Instance;

        /// <summary>The app that made it (OS-Plan.md D31): stopping the app releases it. 0 for the host's own.</summary>
        public int Owner { get; } = owner;
        public string ApplicationName { get; } = applicationName;
        public uint ApiVersion { get; } = apiVersion;

        /// <summary>VK_KHR_surface and VK_KHR_display were enabled: the screen can be presented to.</summary>
        public bool Presentation { get; set; }
        public IGpuSession Session { get; set; }

        /// <summary>The backend its session is from: a detached backend releases its instances (<see cref="VulkanDriver.Detach"/>).</summary>
        public IGpuBackend Backend { get; init; }

        public PhysicalDevice[] PhysicalDevices { get; set; } = [];

        /// <summary>Guards <see cref="Objects"/> and the object lists of its children.</summary>
        public Lock Lock { get; } = new Lock();

        /// <summary>Its live children, released with it.</summary>
        public HashSet<VkObject> Objects { get; } = new HashSet<VkObject>();

        private int _released;

        public bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>Lost when its session is: every later call fails with device loss.</summary>
        public bool IsLost => IsReleased || (Session?.IsLost ?? false);

        public bool MarkReleased() => Interlocked.Exchange(ref _released, 1) == 0;
    }

    internal sealed class PhysicalDevice(Instance instance) : VkObject(instance)
    {
        public override ObjectKind Kind => ObjectKind.PhysicalDevice;
        public IGpuAdapter Adapter { get; set; }
        public VkPhysicalDeviceMemoryProperties Memory;
        public VkQueueFamilyProperties[] QueueFamilies { get; set; } = [];

        /// <summary>The Vulkan version the front end implements on it: the device's, at most 1.3 (GPU-Plan.md §4.6).</summary>
        public uint ApiVersion { get; set; }

        /// <summary>Its display, made when first asked for while there is a screen to lend.</summary>
        public Display Display { get; set; }

        /// <summary>The surface formats its swapchains offer, asked of the backend once.</summary>
        public VkSurfaceFormatKHR[] SurfaceFormats { get; set; }

        /// <summary>The sampler limits its samplers are checked against.</summary>
        public float MaxSamplerAnisotropy { get; set; }
        public float MaxSamplerLodBias { get; set; }
    }

    internal sealed class Device(Instance instance, PhysicalDevice physicalDevice) : VkObject(instance)
    {
        public override ObjectKind Kind => ObjectKind.Device;
        public PhysicalDevice PhysicalDevice { get; } = physicalDevice;
        public IGpuDevice Backend { get; set; }
        public List<Queue> Queues { get; } = new List<Queue>();

        /// <summary>VK_KHR_swapchain was enabled.</summary>
        public bool Swapchains { get; set; }

        /// <summary>VK_KHR_present_id and its feature were enabled: presents may carry ids.</summary>
        public bool PresentIds { get; set; }

        /// <summary>VK_KHR_present_wait and its feature were enabled: vkWaitForPresentKHR may be called.</summary>
        public bool PresentWait { get; set; }

        /// <summary>VK_KHR_incremental_present was enabled: presents may say what changed.</summary>
        public bool IncrementalPresent { get; set; }

        /// <summary>The samplerAnisotropy feature was enabled.</summary>
        public bool SamplerAnisotropy { get; set; }
    }

    internal sealed class Queue(Device device, uint family, uint index) : VkObject(device.Instance)
    {
        public override ObjectKind Kind => ObjectKind.Queue;
        public Device Device { get; } = device;
        public uint Family { get; } = family;
        public uint Index { get; } = index;
        public IGpuQueue Backend { get; set; }

        /// <summary>Scratch for a submission's arrays; queues are externally synchronised (Vulkan's rule).</summary>
        public IGpuCommandBuffer[] Buffers = new IGpuCommandBuffer[16];
        /// <summary>The front end's command buffers behind <see cref="Buffers"/>, for what a submission changes in them.</summary>
        public CommandBuffer[] Submitted = new CommandBuffer[16];
        public GpuBatch[] Batches = new GpuBatch[4];
        public IGpuObject[] Waits = new IGpuObject[8];
        public uint[] WaitStages = new uint[8];
        public IGpuObject[] Signals = new IGpuObject[8];
        public Semaphore[] Touched = new Semaphore[16];
        public SemaphoreState[] Before = new SemaphoreState[16];
    }

    /// <summary>An object of a device whose backend object is all it needs.</summary>
    internal abstract class DeviceChild(Device device) : VkObject(device.Instance)
    {
        public Device Device { get; } = device;
        public IGpuObject Backend { get; set; }

        /// <summary>The swapchain that made it (its images, their memory and fences): the app may not destroy or bind it.</summary>
        public Swapchain Owner { get; init; }
    }

    internal sealed class DeviceMemory(Device device, ulong size, uint typeIndex, bool hostVisible) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.DeviceMemory;
        public ulong Size { get; } = size;
        public uint TypeIndex { get; } = typeIndex;
        public bool HostVisible { get; } = hostVisible;
        public IGpuMemory Memory => (IGpuMemory)Backend;
        public bool Mapped { get; set; }
    }

    internal sealed class Buffer(Device device, ulong size, uint usage) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.Buffer;
        public ulong Size { get; } = size;
        public uint Usage { get; } = usage;
        public DeviceMemory Memory { get; set; }
    }

    internal sealed class DescriptorSetLayout(Device device, VkDescriptorType[] types, uint[] counts, bool[] immutableSamplers) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.DescriptorSetLayout;

        /// <summary>By binding number; a binding not in the layout has count 0.</summary>
        public VkDescriptorType[] Types { get; } = types;
        public uint[] Counts { get; } = counts;

        /// <summary>By binding number: the layout fixes the binding's samplers, so writes leave them alone.</summary>
        public bool[] ImmutableSamplers { get; } = immutableSamplers;
    }

    internal sealed class DescriptorPool(Device device, uint flags) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.DescriptorPool;
        public uint Flags { get; } = flags;
        public List<DescriptorSet> Sets { get; } = new List<DescriptorSet>();
    }

    internal sealed class DescriptorSet(DescriptorPool pool, DescriptorSetLayout layout) : DeviceChild(pool.Device)
    {
        public override ObjectKind Kind => ObjectKind.DescriptorSet;
        public DescriptorPool Pool { get; } = pool;
        public DescriptorSetLayout Layout { get; } = layout;
    }

    internal sealed class PipelineLayout(Device device, uint setCount, uint pushConstantBytes) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.PipelineLayout;
        public uint SetCount { get; } = setCount;
        public uint PushConstantBytes { get; } = pushConstantBytes;
    }

    internal sealed class ShaderModule(Device device) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.ShaderModule;
    }

    internal sealed class Pipeline(Device device, VkPipelineBindPoint bindPoint) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.Pipeline;
        public VkPipelineBindPoint BindPoint { get; } = bindPoint;
    }

    internal sealed class Image(Device device, in VkImageCreateInfo info) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.Image;
        public VkImageType Type { get; } = info.imageType;
        public VkFormat Format { get; } = info.format;
        public VkExtent3D Extent { get; } = info.extent;
        public uint MipLevels { get; } = info.mipLevels;
        public uint ArrayLayers { get; } = info.arrayLayers;
        public uint Usage { get; } = info.usage;
        public VkImageTiling Tiling { get; } = info.tiling;
        public DeviceMemory Memory { get; set; }

        /// <summary>The size of mip level <paramref name="level"/>.</summary>
        public VkExtent3D Level(uint level) => new VkExtent3D
        {
            width = Math.Max(1, Extent.width >> (int)level),
            height = Math.Max(1, Extent.height >> (int)level),
            depth = Math.Max(1, Extent.depth >> (int)level),
        };
    }

    internal sealed class ImageView(Device device, Image image) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.ImageView;
        public Image Image { get; } = image;
    }

    internal sealed class Sampler(Device device) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.Sampler;
    }

    /// <summary>What the front end knows of a binary semaphore's payload, so no wait reaches the host without a signal before it.</summary>
    internal enum SemaphoreState
    {
        Unsignaled,

        /// <summary>A submitted batch signals it in the host.</summary>
        Pending,

        /// <summary>An image acquisition signalled it; the image was free already, so the host semaphore was never touched.</summary>
        Acquired,
    }

    internal sealed class Semaphore(Device device) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.Semaphore;
        public SemaphoreState State { get; set; }
    }

    internal sealed class CommandPool(Device device, uint flags, uint family) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.CommandPool;
        public uint Flags { get; } = flags;
        public uint Family { get; } = family;
        public List<CommandBuffer> Buffers { get; } = new List<CommandBuffer>();
    }

    /// <summary>Vulkan's command buffer lifecycle, as far as the front end tracks it (pending is the backend's).</summary>
    internal enum CommandBufferState
    {
        Initial,
        Recording,
        Executable,
        Invalid,
    }

    internal sealed class CommandBuffer(CommandPool pool, VkCommandBufferLevel level) : VkObject(pool.Instance)
    {
        public override ObjectKind Kind => ObjectKind.CommandBuffer;
        public CommandPool Pool { get; } = pool;
        public Device Device => Pool.Device;
        public VkCommandBufferLevel Level { get; } = level;
        public IGpuCommandBuffer Backend { get; set; }
        public CommandBufferState State { get; set; }
        public bool OneTimeSubmit { get; set; }

        /// <summary>A recording call was invalid: the recording is refused at vkEndCommandBuffer.</summary>
        public bool RecordingFailed { get; set; }

        /// <summary>Inside vkCmdBeginRendering .. vkCmdEndRendering.</summary>
        public bool Rendering { get; set; }

        /// <summary>A graphics pipeline is bound: draws without one would reach the host with no state.</summary>
        public bool GraphicsBound { get; set; }

        /// <summary>Scratch for a call's arrays; command buffers are externally synchronised (Vulkan's rule).</summary>
        public IGpuObject[] Sets = new IGpuObject[8];
        public VkImageMemoryBarrier[] ImageBarriers = new VkImageMemoryBarrier[4];
        public VkImageMemoryBarrier2[] ImageBarriers2 = new VkImageMemoryBarrier2[4];
    }

    /// <summary>A pool of timestamp queries (the only kind offered).</summary>
    internal sealed class QueryPool(Device device, uint count) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.QueryPool;
        public uint Count { get; } = count;
    }

    internal sealed class Fence(Device device) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.Fence;
        public IGpuFence Signal => (IGpuFence)Backend;
    }
}

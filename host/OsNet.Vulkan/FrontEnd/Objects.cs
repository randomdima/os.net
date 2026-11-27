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
        public IGpuSession Session { get; set; }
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
    }

    internal sealed class Device(Instance instance, PhysicalDevice physicalDevice) : VkObject(instance)
    {
        public override ObjectKind Kind => ObjectKind.Device;
        public PhysicalDevice PhysicalDevice { get; } = physicalDevice;
        public IGpuDevice Backend { get; set; }
        public List<Queue> Queues { get; } = new List<Queue>();
    }

    internal sealed class Queue(Device device, uint family, uint index) : VkObject(device.Instance)
    {
        public override ObjectKind Kind => ObjectKind.Queue;
        public Device Device { get; } = device;
        public uint Family { get; } = family;
        public uint Index { get; } = index;
        public IGpuQueue Backend { get; set; }

        /// <summary>Scratch for flattening a submission's command buffers; queues are externally synchronised (Vulkan's rule).</summary>
        public IGpuCommandBuffer[] Scratch = new IGpuCommandBuffer[16];
    }

    /// <summary>An object of a device whose backend object is all it needs.</summary>
    internal abstract class DeviceChild(Device device) : VkObject(device.Instance)
    {
        public Device Device { get; } = device;
        public IGpuObject Backend { get; set; }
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

    internal sealed class DescriptorSetLayout(Device device, VkDescriptorType[] types, uint[] counts) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.DescriptorSetLayout;

        /// <summary>By binding number; a binding not in the layout has count 0.</summary>
        public VkDescriptorType[] Types { get; } = types;
        public uint[] Counts { get; } = counts;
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

        /// <summary>Scratch for a call's descriptor sets; command buffers are externally synchronised (Vulkan's rule).</summary>
        public IGpuObject[] Sets = new IGpuObject[8];
    }

    internal sealed class Fence(Device device) : DeviceChild(device)
    {
        public override ObjectKind Kind => ObjectKind.Fence;
        public IGpuFence Signal => (IGpuFence)Backend;
    }
}

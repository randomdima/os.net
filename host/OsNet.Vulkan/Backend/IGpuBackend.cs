using System;

namespace OsNet.Vulkan.Backend
{
    /// <summary>
    /// A GPU stack below the Vulkan front end (GPU-Plan.md §4.0): Venus over virtio-gpu now, the managed AMD driver later.
    /// The front end owns the API: handles, lifetimes, ownership, validation; a backend gets validated calls on objects it
    /// made, and reports failures as <see cref="VulkanException"/>.
    /// </summary>
    /// <remarks>
    /// Shaped by what a native backend controls: memory types and heaps, allocations it maps, command recording into its
    /// own command buffers, submission on queues signalled through fences, pipelines from SPIR-V. A forwarding backend
    /// (Venus) implements it by sending the same calls on. Every object is created with the front end's handle for it,
    /// which a backend may use as its own name for the object (Venus does: its object ids are the handles, so structures
    /// that name objects pass through unchanged).
    /// </remarks>
    public interface IGpuBackend
    {
        string Name { get; }

        /// <summary>
        /// A session for one VkInstance (<paramref name="info"/> without layers or extensions): every object made through
        /// it belongs to it and goes when it is disposed. Structures that name objects carry the front end's handles;
        /// <paramref name="objects"/> finds the backend object behind one.
        /// </summary>
        /// <exception cref="VulkanException">No session can be opened (VK_ERROR_INITIALIZATION_FAILED, VK_ERROR_INCOMPATIBLE_DRIVER).</exception>
        unsafe IGpuSession Open(VkInstanceCreateInfo* info, ulong handle, IGpuObjects objects);
    }

    /// <summary>The front end's objects as a backend sees them.</summary>
    public interface IGpuObjects
    {
        /// <summary>The backend object behind <paramref name="handle"/>, or null.</summary>
        IGpuObject Find(ulong handle);
    }

    /// <summary>One VkInstance's connection to the GPU stack.</summary>
    public interface IGpuSession : IDisposable
    {
        /// <summary>The session can no longer reach the GPU (its channel failed or hung): every later call fails with device loss.</summary>
        bool IsLost { get; }

        /// <summary>The physical devices the session sees.</summary>
        int CountAdapters();

        /// <summary>Opens the first <paramref name="handles"/>.Length physical devices, named by those handles.</summary>
        IGpuAdapter[] OpenAdapters(ReadOnlySpan<ulong> handles);

        /// <summary>Marks the session lost and wakes everything waiting on it (its app is stopping, or the front end judged the device lost).</summary>
        void Abort(string reason);
    }

    /// <summary>A physical device: what it is, what it offers, and devices made on it.</summary>
    public unsafe interface IGpuAdapter
    {
        void GetProperties(VkPhysicalDeviceProperties* properties);

        /// <summary>Fills <paramref name="properties"/> and the structures in its chain that the backend knows; leaves others as they are.</summary>
        void GetProperties2(VkPhysicalDeviceProperties2* properties);

        void GetFeatures(VkPhysicalDeviceFeatures* features);

        void GetFeatures2(VkPhysicalDeviceFeatures2* features);

        void GetMemoryProperties(VkPhysicalDeviceMemoryProperties* properties);

        /// <summary>Its queue families; <paramref name="families"/> may be shorter than the count returned.</summary>
        int GetQueueFamilies(Span<VkQueueFamilyProperties> families);

        void GetFormatProperties(VkFormat format, VkFormatProperties* properties);

        /// <summary>The device extensions it offers; <paramref name="extensions"/> may be shorter than the count returned.</summary>
        int GetExtensions(Span<VkExtensionProperties> extensions);

        /// <summary>A device with the queues <paramref name="info"/> asks for; the front end validated it.</summary>
        IGpuDevice CreateDevice(VkDeviceCreateInfo* info, ulong handle);
    }

    /// <summary>A backend object the front end keeps beside its handle.</summary>
    public interface IGpuObject
    {
        ulong Handle { get; }
    }

    /// <summary>A logical device: everything below is made on one.</summary>
    public unsafe interface IGpuDevice : IGpuObject
    {
        IGpuQueue OpenQueue(uint family, uint index, uint flags, ulong handle);

        IGpuMemory AllocateMemory(VkMemoryAllocateInfo* info, bool hostVisible, ulong handle);
        IGpuObject CreateBuffer(VkBufferCreateInfo* info, ulong handle);
        void GetBufferMemoryRequirements(IGpuObject buffer, VkMemoryRequirements* requirements);
        void BindBufferMemory(IGpuObject buffer, IGpuMemory memory, ulong offset);

        IGpuObject CreateDescriptorSetLayout(VkDescriptorSetLayoutCreateInfo* info, ulong handle);
        IGpuObject CreateDescriptorPool(VkDescriptorPoolCreateInfo* info, ulong handle);
        /// <summary>One set per layout in <paramref name="info"/>, named by <paramref name="handles"/>.</summary>
        void AllocateDescriptorSets(VkDescriptorSetAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuObject> sets);
        void FreeDescriptorSets(IGpuObject pool, ReadOnlySpan<ulong> sets);
        void ResetDescriptorPool(IGpuObject pool);
        /// <summary>Writes whose members the descriptor type ignores are null (the front end clears them).</summary>
        void UpdateDescriptorSets(ReadOnlySpan<VkWriteDescriptorSet> writes, ReadOnlySpan<VkCopyDescriptorSet> copies);

        IGpuObject CreatePipelineLayout(VkPipelineLayoutCreateInfo* info, ulong handle);
        /// <summary>From SPIR-V words the front end checked for the magic number and whole words.</summary>
        IGpuObject CreateShaderModule(VkShaderModuleCreateInfo* info, ulong handle);
        IGpuObject CreateComputePipeline(VkComputePipelineCreateInfo* info, ulong handle);

        IGpuObject CreateCommandPool(VkCommandPoolCreateInfo* info, ulong handle);
        void ResetCommandPool(IGpuObject pool, uint flags);
        /// <summary>Command buffers of <paramref name="info"/>'s pool and level, named by <paramref name="handles"/>.</summary>
        void AllocateCommandBuffers(VkCommandBufferAllocateInfo* info, ReadOnlySpan<ulong> handles, Span<IGpuCommandBuffer> buffers);
        void FreeCommandBuffers(IGpuObject pool, ReadOnlySpan<ulong> buffers);

        IGpuFence CreateFence(VkFenceCreateInfo* info, ulong handle);
        /// <summary>Unsignals fences whose work completed (the front end checked none is pending).</summary>
        void ResetFences(ReadOnlySpan<ulong> fences);

        /// <summary>Destroys an object made on this device (not a queue, command buffer or descriptor set: those go with their parent).</summary>
        void Destroy(IGpuObject obj);

        void WaitIdle();

        /// <summary>Destroys the device and what is left on it.</summary>
        void DestroyDevice();
    }

    /// <summary>Device memory: mappable when its type is host-visible.</summary>
    public unsafe interface IGpuMemory : IGpuObject
    {
        ulong Size { get; }

        /// <summary>The whole allocation as the CPU sees it, until freed.</summary>
        byte* Map();
    }

    /// <summary>A queue: submissions run in order and signal a fence when done.</summary>
    public interface IGpuQueue : IGpuObject
    {
        /// <summary>Runs <paramref name="commandBuffers"/> (executable, recorded on this device) in order, then signals <paramref name="fence"/> if any.</summary>
        void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers, IGpuFence fence);

        void WaitIdle();
    }

    /// <summary>A command buffer the backend records into; the front end tracks its state and checks every argument.</summary>
    public unsafe interface IGpuCommandBuffer : IGpuObject
    {
        void Begin(VkCommandBufferBeginInfo* info);
        void End();
        void Reset(uint flags);
        void BindPipeline(VkPipelineBindPoint bindPoint, IGpuObject pipeline);
        void BindDescriptorSets(VkPipelineBindPoint bindPoint, IGpuObject layout, uint firstSet, ReadOnlySpan<IGpuObject> sets, ReadOnlySpan<uint> dynamicOffsets);
        void PushConstants(IGpuObject layout, uint stages, uint offset, ReadOnlySpan<byte> values);
        void Dispatch(uint x, uint y, uint z);
        void PipelineBarrier(uint sourceStages, uint destinationStages, uint dependencyFlags, ReadOnlySpan<VkMemoryBarrier> memory, ReadOnlySpan<VkBufferMemoryBarrier> buffers);
        void CopyBuffer(IGpuObject source, IGpuObject destination, ReadOnlySpan<VkBufferCopy> regions);
        void FillBuffer(IGpuObject destination, ulong offset, ulong size, uint data);
        void UpdateBuffer(IGpuObject destination, ulong offset, ReadOnlySpan<byte> data);
    }

    /// <summary>What waiting for a fence found.</summary>
    public enum GpuWait
    {
        Signaled,
        Timeout,
        Lost,
    }

    /// <summary>A fence: signalled by the submission it was given to, once its work is done.</summary>
    public interface IGpuFence : IGpuObject
    {
        /// <summary>Whether its signal happened; <see cref="GpuWait.Lost"/> if the device was lost first.</summary>
        GpuWait Status { get; }

        /// <summary>Submitted and not signalled yet: resetting it now is invalid.</summary>
        bool IsPending { get; }

        /// <summary>Waits up to <paramref name="timeoutNanoseconds"/> (<see cref="ulong.MaxValue"/>: forever) for its signal. Allocates nothing.</summary>
        GpuWait Wait(ulong timeoutNanoseconds);
    }
}

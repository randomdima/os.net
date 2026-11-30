using System;
using System.Diagnostics;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;
using Buffer = OsNet.Vulkan.FrontEnd.Buffer;

namespace OsNet.Vulkan.Abi
{
    public static unsafe partial class VulkanAbi
    {
        /// <summary>The device a call names, if it is live and its instance is not lost.</summary>
        private static Device DeviceOf(nint handle)
        {
            Device device = Driver?.Get<Device>((ulong)handle);
            return device != null && !device.Instance.IsLost ? device : null;
        }

        /// <summary>A child of <paramref name="device"/> by handle; null for VK_NULL_HANDLE, an unknown handle, or another device's object.</summary>
        private static T ChildOf<T>(Device device, ulong handle) where T : DeviceChild
        {
            T child = Driver.Get<T>(handle);
            return child != null && child.Device == device ? child : null;
        }

        private static void Destroy(Device device, DeviceChild child)
        {
            try
            {
                device.Backend.Destroy(child.Backend);
            }
            finally
            {
                Driver.Remove(child);
            }
        }

        public static VkResult vkCreateDevice(nint physicalDevice, VkDeviceCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, nint* pDevice)
        {
            try
            {
                PhysicalDevice physical = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
                if (physical == null || physical.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pDevice == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                if (!Offered(pCreateInfo->enabledExtensionCount, pCreateInfo->ppEnabledExtensionNames, DeviceExtensions))
                    return VkResult.VK_ERROR_EXTENSION_NOT_PRESENT;
                VkQueueFamilyProperties[] families = physical.QueueFamilies;
                uint seen = 0;
                for (uint i = 0; i < pCreateInfo->queueCreateInfoCount; i++)
                {
                    VkDeviceQueueCreateInfo* queue = &pCreateInfo->pQueueCreateInfos[i];
                    if (queue->sType != VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO || queue->queueFamilyIndex >= families.Length
                        || queue->queueCount == 0 || queue->queueCount > families[queue->queueFamilyIndex].queueCount || queue->pQueuePriorities == null
                        || queue->queueFamilyIndex >= 32 || (seen & (1u << (int)queue->queueFamilyIndex)) != 0)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    seen |= 1u << (int)queue->queueFamilyIndex;
                }
                VulkanDriver driver = Driver;
                var device = new Device(physical.Instance, physical)
                {
                    Swapchains = Enabled(pCreateInfo->enabledExtensionCount, pCreateInfo->ppEnabledExtensionNames, "VK_KHR_swapchain"u8),
                    SamplerAnisotropy = EnabledFeatures(pCreateInfo).samplerAnisotropy != 0,
                };
                device.PresentIds = device.Swapchains && Enabled(pCreateInfo->enabledExtensionCount, pCreateInfo->ppEnabledExtensionNames, "VK_KHR_present_id"u8)
                                    && FeatureEnabled(pCreateInfo, VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_ID_FEATURES_KHR);
                device.IncrementalPresent = device.Swapchains && Enabled(pCreateInfo->enabledExtensionCount, pCreateInfo->ppEnabledExtensionNames, "VK_KHR_incremental_present"u8);
                device.PresentWait = device.PresentIds && Enabled(pCreateInfo->enabledExtensionCount, pCreateInfo->ppEnabledExtensionNames, "VK_KHR_present_wait"u8)
                                     && FeatureEnabled(pCreateInfo, VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_WAIT_FEATURES_KHR);
                driver.Add(device);
                try
                {
                    VkDeviceCreateInfo info = *pCreateInfo;
                    info.enabledLayerCount = 0;         // deprecated device layers
                    info.ppEnabledLayerNames = null;
                    info.enabledExtensionCount = 0;     // VK_KHR_swapchain is the front end's
                    info.ppEnabledExtensionNames = null;
                    device.Backend = physical.Adapter.CreateDevice(&info, device.Handle);
                    for (uint i = 0; i < info.queueCreateInfoCount; i++)
                    {
                        VkDeviceQueueCreateInfo* create = &info.pQueueCreateInfos[i];
                        for (uint index = 0; index < create->queueCount; index++)
                        {
                            var queue = new Queue(device, create->queueFamilyIndex, index);
                            driver.Add(queue);
                            device.Queues.Add(queue);
                            queue.Backend = device.Backend.OpenQueue(create->queueFamilyIndex, index, create->flags, queue.Handle);
                        }
                    }
                }
                catch
                {
                    foreach (Queue queue in device.Queues)
                        driver.Remove(queue);
                    driver.Remove(device);
                    throw;
                }
                *pDevice = (nint)device.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>The core features <paramref name="info"/> enables, from pEnabledFeatures or a VkPhysicalDeviceFeatures2 in its chain.</summary>
        private static VkPhysicalDeviceFeatures EnabledFeatures(VkDeviceCreateInfo* info)
        {
            if (info->pEnabledFeatures != null)
                return *info->pEnabledFeatures;
            for (var next = (VkBaseStructure*)info->pNext; next != null; next = (VkBaseStructure*)next->pNext)
            {
                if (next->sType == VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2)
                    return ((VkPhysicalDeviceFeatures2*)next)->features;
            }
            return default;
        }

        /// <summary>
        /// Whether the chain enables the front end's own feature whose structure is <paramref name="type"/> (a
        /// VkPhysicalDevicePresentIdFeaturesKHR or VkPhysicalDevicePresentWaitFeaturesKHR: one VkBool32 after the header).
        /// </summary>
        private static bool FeatureEnabled(VkDeviceCreateInfo* info, VkStructureType type)
        {
            for (var next = (VkBaseStructure*)info->pNext; next != null; next = (VkBaseStructure*)next->pNext)
            {
                if (next->sType == type)
                    return ((VkPhysicalDevicePresentWaitFeaturesKHR*)next)->presentWait != 0;
            }
            return false;
        }

        /// <summary>Destroys the device and every object still made on it (the app should have destroyed them).</summary>
        public static void vkDestroyDevice(nint device, VkAllocationCallbacks* pAllocator)
        {
            if (device == 0)
                return;
            VulkanDriver driver = Driver;
            Device target = driver?.Get<Device>((ulong)device);
            if (target == null)
            {
                driver?.UnknownDestroyed();
                return;
            }
            Instance instance = target.Instance;
            VkObject[] children;
            lock (instance.Lock)
            {
                children = new VkObject[instance.Objects.Count];
                instance.Objects.CopyTo(children);
            }
            foreach (VkObject child in children)
            {
                if (child is Swapchain swapchain && swapchain.Device == target)
                    DestroySwapchain(target, swapchain);
            }
            foreach (VkObject child in children)
            {
                if (child is DeviceChild { Device: var owner } && owner == target || child is Queue { Device: var queueOwner } && queueOwner == target
                    || child is CommandBuffer buffer && buffer.Device == target)
                    driver.Remove(child);
            }
            try
            {
                if (!instance.IsLost)
                    target.Backend.DestroyDevice();
            }
            catch (Exception e)
            {
                Ignored(nameof(vkDestroyDevice), e);
            }
            driver.Remove(target);
        }

        public static void vkGetDeviceQueue(nint device, uint queueFamilyIndex, uint queueIndex, nint* pQueue)
        {
            Device target = DeviceOf(device);
            if (target == null || pQueue == null)
                return;
            foreach (Queue queue in target.Queues)
            {
                if (queue.Family == queueFamilyIndex && queue.Index == queueIndex)
                {
                    *pQueue = (nint)queue.Handle;
                    return;
                }
            }
            Driver.Invalid("vkGetDeviceQueue of a queue the device was not created with");
        }

        public static void vkGetDeviceQueue2(nint device, VkDeviceQueueInfo2* pQueueInfo, nint* pQueue)
        {
            if (pQueueInfo != null && pQueueInfo->sType == VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_INFO_2)
                vkGetDeviceQueue(device, pQueueInfo->queueFamilyIndex, pQueueInfo->queueIndex, pQueue);
        }

        public static VkResult vkDeviceWaitIdle(nint device)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                foreach (Queue queue in target.Queues)
                    queue.Backend.WaitIdle();
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkQueueWaitIdle(nint queue)
        {
            try
            {
                Queue target = Driver?.Get<Queue>((ulong)queue);
                if (target == null || target.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                target.Backend.WaitIdle();
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>
        /// Runs the batches in order, then signals the fence. Binary semaphores are tracked: a wait needs a signal
        /// submitted before it (else the host's queue would wait forever), and a wait on a semaphore an image acquisition
        /// signalled is dropped, since that image was free already. Allocates nothing once the queue's scratch has grown.
        /// </summary>
        public static VkResult vkQueueSubmit(nint queue, uint submitCount, VkSubmitInfo* pSubmits, ulong fence)
        {
            try
            {
                Queue target = Driver?.Get<Queue>((ulong)queue);
                if (target == null || target.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                Device device = target.Device;
                Fence signal = null;
                if (fence != 0 && (signal = ChildOf<Fence>(device, fence)) == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                if (submitCount != 0 && pSubmits == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                int buffers = 0, waits = 0, signals = 0;
                for (uint i = 0; i < submitCount; i++)
                {
                    VkSubmitInfo* submit = &pSubmits[i];
                    if (submit->sType != VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO || (submit->commandBufferCount != 0 && submit->pCommandBuffers == null)
                        || (submit->waitSemaphoreCount != 0 && (submit->pWaitSemaphores == null || submit->pWaitDstStageMask == null))
                        || (submit->signalSemaphoreCount != 0 && submit->pSignalSemaphores == null))
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    buffers += (int)submit->commandBufferCount;
                    waits += (int)submit->waitSemaphoreCount;
                    signals += (int)submit->signalSemaphoreCount;
                }
                Grow(ref target.Batches, (int)submitCount);
                Grow(ref target.Buffers, buffers);
                Grow(ref target.Submitted, buffers);
                Grow(ref target.Waits, waits);
                Grow(ref target.WaitStages, waits);
                Grow(ref target.Signals, signals);
                Grow(ref target.Touched, waits + signals);
                Grow(ref target.Before, waits + signals);
                var batch = new SubmissionBuilder(target);
                VkResult result = VkResult.VK_SUCCESS;
                for (uint i = 0; i < submitCount && result == VkResult.VK_SUCCESS; i++)
                {
                    VkSubmitInfo* submit = &pSubmits[i];
                    result = batch.Add(device, submit->waitSemaphoreCount, submit->pWaitSemaphores, submit->pWaitDstStageMask, submit->commandBufferCount,
                        submit->pCommandBuffers, submit->signalSemaphoreCount, submit->pSignalSemaphores);
                }
                if (result != VkResult.VK_SUCCESS)
                {
                    batch.Undo();
                    return result;
                }
                try
                {
                    target.Backend.Submit(batch.Submission, signal?.Signal);
                    batch.Submitted();
                }
                finally
                {
                    batch.Clear();
                }
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        private static void Grow<T>(ref T[] array, int count)
        {
            if (array.Length < count)
                array = new T[Math.Max(count, array.Length * 2)];
        }

        /// <summary>
        /// Builds a submission in a queue's scratch arrays, moving each semaphore's state as the host will see it; a
        /// refused batch undoes the moves, so nothing changes for a refused call.
        /// </summary>
        private ref struct SubmissionBuilder(Queue queue)
        {
            private int _batches, _buffers, _waits, _signals, _touched;

            public readonly GpuSubmission Submission => new GpuSubmission(new ReadOnlySpan<GpuBatch>(queue.Batches, 0, _batches),
                new ReadOnlySpan<IGpuCommandBuffer>(queue.Buffers, 0, _buffers), new ReadOnlySpan<IGpuObject>(queue.Waits, 0, _waits),
                new ReadOnlySpan<uint>(queue.WaitStages, 0, _waits), new ReadOnlySpan<IGpuObject>(queue.Signals, 0, _signals));

            public VkResult Add(Device device, uint waitCount, ulong* waits, uint* stages, uint bufferCount, ulong* buffers, uint signalCount, ulong* signals)
            {
                int firstWait = _waits, firstBuffer = _buffers, firstSignal = _signals;
                for (uint i = 0; i < waitCount; i++)
                {
                    Semaphore semaphore = ChildOf<Semaphore>(device, waits[i]);
                    if (semaphore == null || semaphore.State == SemaphoreState.Unsignaled)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    Touch(semaphore);
                    bool host = semaphore.State == SemaphoreState.Pending;
                    semaphore.State = SemaphoreState.Unsignaled;
                    if (!host)
                        continue;
                    queue.WaitStages[_waits] = stages[i];
                    queue.Waits[_waits++] = semaphore.Backend;
                }
                for (uint i = 0; i < bufferCount; i++)
                {
                    CommandBuffer buffer = Driver.Get<CommandBuffer>(buffers[i]);
                    if (buffer == null || buffer.Device != device || buffer.State != CommandBufferState.Executable
                        || buffer.Level != VkCommandBufferLevel.VK_COMMAND_BUFFER_LEVEL_PRIMARY || buffer.Pool.Family != queue.Family)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    queue.Submitted[_buffers] = buffer;
                    queue.Buffers[_buffers++] = buffer.Backend;
                }
                for (uint i = 0; i < signalCount; i++)
                {
                    Semaphore semaphore = ChildOf<Semaphore>(device, signals[i]);
                    if (semaphore == null || semaphore.State != SemaphoreState.Unsignaled)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    Touch(semaphore);
                    semaphore.State = SemaphoreState.Pending;
                    queue.Signals[_signals++] = semaphore.Backend;
                }
                queue.Batches[_batches++] = new GpuBatch(firstWait, _waits - firstWait, firstBuffer, _buffers - firstBuffer, firstSignal, _signals - firstSignal);
                return VkResult.VK_SUCCESS;
            }

            private void Touch(Semaphore semaphore)
            {
                queue.Touched[_touched] = semaphore;
                queue.Before[_touched++] = semaphore.State;
            }

            public void Undo()
            {
                for (int i = _touched - 1; i >= 0; i--)
                    queue.Touched[i].State = queue.Before[i];
                Clear();
            }

            /// <summary>After the backend took the submission: one-time command buffers are spent.</summary>
            public readonly void Submitted()
            {
                for (int i = 0; i < _buffers; i++)
                {
                    if (queue.Submitted[i].OneTimeSubmit)
                        queue.Submitted[i].State = CommandBufferState.Invalid;
                }
            }

            public void Clear()
            {
                Array.Clear(queue.Buffers, 0, _buffers);
                Array.Clear(queue.Submitted, 0, _buffers);
                Array.Clear(queue.Waits, 0, _waits);
                Array.Clear(queue.Signals, 0, _signals);
                Array.Clear(queue.Touched, 0, _touched);
            }
        }

        // ---- memory and buffers ----

        public static VkResult vkAllocateMemory(nint device, VkMemoryAllocateInfo* pAllocateInfo, VkAllocationCallbacks* pAllocator, ulong* pMemory)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pAllocateInfo == null || pMemory == null || pAllocateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO
                    || pAllocateInfo->allocationSize == 0 || pAllocateInfo->memoryTypeIndex >= target.PhysicalDevice.Memory.memoryTypeCount)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                uint flags = target.PhysicalDevice.Memory.memoryTypes[(int)pAllocateInfo->memoryTypeIndex].propertyFlags;
                bool hostVisible = (flags & (uint)VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
                var memory = new DeviceMemory(target, pAllocateInfo->allocationSize, pAllocateInfo->memoryTypeIndex, hostVisible);
                Driver.Add(memory);
                try
                {
                    VkMemoryAllocateInfo info = *pAllocateInfo;
                    info.pNext = null;                  // dedicated, export and flags infos: none in V3
                    memory.Backend = target.Backend.AllocateMemory(&info, hostVisible, memory.Handle);
                }
                catch
                {
                    Driver.Remove(memory);
                    throw;
                }
                *pMemory = memory.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkFreeMemory(nint device, ulong memory, VkAllocationCallbacks* pAllocator)
        {
            if (memory == 0)
                return;
            Device target = DeviceOf(device);
            DeviceMemory allocation = target != null ? ChildOf<DeviceMemory>(target, memory) : null;
            if (allocation == null)
            {
                Driver?.UnknownDestroyed();
                return;
            }
            if (allocation.Owner != null)
            {
                Driver.Invalid("vkFreeMemory of a swapchain's memory");
                return;
            }
            try
            {
                Destroy(target, allocation);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkFreeMemory), e);
            }
        }

        public static VkResult vkMapMemory(nint device, ulong memory, ulong offset, ulong size, uint flags, void** ppData)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                DeviceMemory allocation = ChildOf<DeviceMemory>(target, memory);
                if (allocation == null || ppData == null || !allocation.HostVisible || offset >= allocation.Size
                    || (size != VkConstants.VK_WHOLE_SIZE && (size == 0 || size > allocation.Size - offset)))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                if (allocation.Mapped)
                    return VkResult.VK_ERROR_MEMORY_MAP_FAILED;
                *ppData = allocation.Memory.Map() + offset;
                allocation.Mapped = true;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>The mapping stays until the memory is freed; unmapping only lets the memory be mapped again.</summary>
        public static void vkUnmapMemory(nint device, ulong memory)
        {
            Device target = DeviceOf(device);
            DeviceMemory allocation = target != null ? ChildOf<DeviceMemory>(target, memory) : null;
            if (allocation == null || !allocation.Mapped)
            {
                Driver?.Invalid("vkUnmapMemory of memory not mapped");
                return;
            }
            allocation.Mapped = false;
        }

        /// <summary>
        /// Checks the ranges; nothing to do: a host-visible allocation is mapped as the host's own memory, cached the way the
        /// host's mapping asks (GPU-Plan.md V2), so writes are seen without flushing on this side.
        /// </summary>
        public static VkResult vkFlushMappedMemoryRanges(nint device, uint memoryRangeCount, VkMappedMemoryRange* pMemoryRanges)
            => CheckRanges(device, memoryRangeCount, pMemoryRanges);

        public static VkResult vkInvalidateMappedMemoryRanges(nint device, uint memoryRangeCount, VkMappedMemoryRange* pMemoryRanges)
            => CheckRanges(device, memoryRangeCount, pMemoryRanges);

        private static VkResult CheckRanges(nint device, uint count, VkMappedMemoryRange* ranges)
        {
            Device target = DeviceOf(device);
            if (target == null)
                return VkResult.VK_ERROR_DEVICE_LOST;
            for (uint i = 0; i < count; i++)
            {
                DeviceMemory allocation = ChildOf<DeviceMemory>(target, ranges[i].memory);
                if (allocation == null || !allocation.Mapped || ranges[i].offset >= allocation.Size)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
            }
            return VkResult.VK_SUCCESS;
        }

        public static VkResult vkCreateBuffer(nint device, VkBufferCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pBuffer)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pBuffer == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO
                    || pCreateInfo->size == 0 || pCreateInfo->usage == 0 || pCreateInfo->flags != 0
                    || (pCreateInfo->sharingMode == VkSharingMode.VK_SHARING_MODE_CONCURRENT && (pCreateInfo->queueFamilyIndexCount < 2 || pCreateInfo->pQueueFamilyIndices == null)))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var buffer = new Buffer(target, pCreateInfo->size, pCreateInfo->usage);
                Driver.Add(buffer);
                try
                {
                    VkBufferCreateInfo info = *pCreateInfo;
                    info.pNext = null;                  // external memory and device addresses: none in V3
                    buffer.Backend = target.Backend.CreateBuffer(&info, buffer.Handle);
                }
                catch
                {
                    Driver.Remove(buffer);
                    throw;
                }
                *pBuffer = buffer.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyBuffer(nint device, ulong buffer, VkAllocationCallbacks* pAllocator)
            => DestroyChild<Buffer>(device, buffer, nameof(vkDestroyBuffer));

        private static void DestroyChild<T>(nint device, ulong handle, string function) where T : DeviceChild
        {
            if (handle == 0)
                return;
            Device target = Driver?.Get<Device>((ulong)device);
            T child = target != null ? ChildOf<T>(target, handle) : null;
            if (child == null)
            {
                Driver?.UnknownDestroyed();
                return;
            }
            if (child.Owner != null)
            {
                Driver.Invalid(function + " of an object its swapchain owns");
                return;
            }
            if (target.Instance.IsLost)
            {
                Driver.Remove(child);
                return;
            }
            try
            {
                Destroy(target, child);
            }
            catch (Exception e)
            {
                Ignored(function, e);
            }
        }

        public static void vkGetBufferMemoryRequirements(nint device, ulong buffer, VkMemoryRequirements* pMemoryRequirements)
        {
            Device target = DeviceOf(device);
            Buffer child = target != null ? ChildOf<Buffer>(target, buffer) : null;
            if (child == null || pMemoryRequirements == null)
            {
                Driver?.Invalid("vkGetBufferMemoryRequirements of an unknown buffer");
                return;
            }
            try
            {
                target.Backend.GetBufferMemoryRequirements(child.Backend, pMemoryRequirements);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetBufferMemoryRequirements), e);
            }
        }

        public static VkResult vkBindBufferMemory(nint device, ulong buffer, ulong memory, ulong memoryOffset)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                Buffer child = ChildOf<Buffer>(target, buffer);
                DeviceMemory allocation = ChildOf<DeviceMemory>(target, memory);
                if (child == null || allocation == null || child.Memory != null || memoryOffset >= allocation.Size || child.Size > allocation.Size - memoryOffset)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                VkMemoryRequirements requirements;
                target.Backend.GetBufferMemoryRequirements(child.Backend, &requirements);
                if ((requirements.memoryTypeBits & (1u << (int)allocation.TypeIndex)) == 0
                    || (requirements.alignment != 0 && memoryOffset % requirements.alignment != 0) || requirements.size > allocation.Size - memoryOffset)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                target.Backend.BindBufferMemory(child.Backend, allocation.Memory, memoryOffset);
                child.Memory = allocation;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        // ---- fences ----

        public static VkResult vkCreateFence(nint device, VkFenceCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pFence)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pFence == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var fence = new Fence(target);
                Driver.Add(fence);
                try
                {
                    VkFenceCreateInfo info = *pCreateInfo;
                    info.pNext = null;                  // export infos: none in V3
                    fence.Backend = target.Backend.CreateFence(&info, fence.Handle);
                }
                catch
                {
                    Driver.Remove(fence);
                    throw;
                }
                *pFence = fence.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyFence(nint device, ulong fence, VkAllocationCallbacks* pAllocator)
            => DestroyChild<Fence>(device, fence, nameof(vkDestroyFence));

        public static VkResult vkResetFences(nint device, uint fenceCount, ulong* pFences)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (fenceCount == 0 || pFences == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                for (uint i = 0; i < fenceCount; i++)
                {
                    Fence fence = ChildOf<Fence>(target, pFences[i]);
                    if (fence == null || fence.Signal.IsPending)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                }
                target.Backend.ResetFences(new ReadOnlySpan<ulong>(pFences, (int)fenceCount));
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkGetFenceStatus(nint device, ulong fence)
        {
            Device target = DeviceOf(device);
            if (target == null)
                return VkResult.VK_ERROR_DEVICE_LOST;
            Fence child = ChildOf<Fence>(target, fence);
            if (child == null)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            return child.Signal.Status switch
            {
                GpuWait.Signaled => VkResult.VK_SUCCESS,
                GpuWait.Timeout => VkResult.VK_NOT_READY,
                _ => VkResult.VK_ERROR_DEVICE_LOST,
            };
        }

        /// <summary>
        /// Waits on the fences' own completions (for Venus, the queue's ring timeline), never polling the host. Waiting for
        /// any one of several waits on each in turn for a short while. Allocates nothing.
        /// </summary>
        public static VkResult vkWaitForFences(nint device, uint fenceCount, ulong* pFences, uint waitAll, ulong timeout)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (fenceCount == 0 || pFences == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                for (uint i = 0; i < fenceCount; i++)
                {
                    if (ChildOf<Fence>(target, pFences[i]) == null)
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                }
                long start = Stopwatch.GetTimestamp();
                if (waitAll != 0 || fenceCount == 1)
                {
                    for (uint i = 0; i < fenceCount; i++)
                    {
                        VkResult result = WaitOne(target, pFences[i], Remaining(start, timeout));
                        if (result != VkResult.VK_SUCCESS)
                            return result;
                    }
                    return VkResult.VK_SUCCESS;
                }
                const ulong SliceNanoseconds = 1_000_000;
                while (true)
                {
                    for (uint i = 0; i < fenceCount; i++)
                    {
                        GpuWait status = ChildOf<Fence>(target, pFences[i])?.Signal.Status ?? GpuWait.Lost;
                        if (status != GpuWait.Timeout)
                            return status == GpuWait.Signaled ? VkResult.VK_SUCCESS : VkResult.VK_ERROR_DEVICE_LOST;
                    }
                    ulong remaining = Remaining(start, timeout);
                    if (remaining == 0)
                        return VkResult.VK_TIMEOUT;
                    VkResult first = WaitOne(target, pFences[0], Math.Min(remaining, SliceNanoseconds));
                    if (first != VkResult.VK_TIMEOUT)
                        return first;
                }
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        private static VkResult WaitOne(Device device, ulong handle, ulong timeout)
        {
            Fence fence = ChildOf<Fence>(device, handle);
            if (fence == null)
                return VkResult.VK_ERROR_DEVICE_LOST;          // released while waiting
            return fence.Signal.Wait(timeout) switch
            {
                GpuWait.Signaled => VkResult.VK_SUCCESS,
                GpuWait.Timeout => VkResult.VK_TIMEOUT,
                _ => VkResult.VK_ERROR_DEVICE_LOST,
            };
        }

        private static ulong Remaining(long start, ulong timeout)
        {
            if (timeout == ulong.MaxValue)
                return ulong.MaxValue;
            ulong elapsed = (ulong)Stopwatch.GetElapsedTime(start).Ticks * 100;
            return elapsed >= timeout ? 0 : timeout - elapsed;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OsNet.Vulkan.FrontEnd;

namespace OsNet.Vulkan.Abi
{
    /// <summary>
    /// The Vulkan loader os.net's apps see: the library <c>libvulkan.so.1</c> / <c>vulkan-1</c> that bindings load by
    /// name (NativeLibrary through <c>SystemNative_LoadLibrary</c>), its exported entry points, and
    /// <c>vkGetInstanceProcAddr</c> / <c>vkGetDeviceProcAddr</c> answering with the managed entry points of
    /// <see cref="VulkanAbi"/>. There is no ICD layer: the front end is the loader and the driver at once.
    /// </summary>
    public static unsafe class VulkanLibrary
    {
        /// <summary>The names bindings load the Vulkan loader by, on Linux and Windows.</summary>
        public static readonly string[] Names = { "libvulkan.so.1", "libvulkan.so", "vulkan-1", "vulkan-1.dll", "vulkan", "libvulkan" };

        private enum Level
        {
            /// <summary>Callable before an instance exists (vkGetInstanceProcAddr with VK_NULL_HANDLE).</summary>
            Global,
            Instance,
            Device,
        }

        private readonly record struct Entry(nint Address, Level Level);

        private static Dictionary<string, Entry> s_entries;

        /// <summary>An exported symbol of the library: every entry point, as a real loader exports the core API.</summary>
        public static nint GetExport(string name) => Entries().TryGetValue(name, out Entry entry) ? entry.Address : 0;

        /// <summary>vkGetInstanceProcAddr: global commands without an instance, every command with one.</summary>
        public static nint vkGetInstanceProcAddr(nint instance, byte* pName)
        {
            string name = pName != null ? Marshal.PtrToStringUTF8((nint)pName) : null;
            if (name == null || !Entries().TryGetValue(name, out Entry entry))
                return 0;
            if (entry.Level == Level.Global)
                return entry.Address;
            return instance != 0 && VulkanDriver.Current?.Get<Instance>((ulong)instance) != null ? entry.Address : 0;
        }

        /// <summary>vkGetDeviceProcAddr: device-level commands only, as the specification has it.</summary>
        public static nint vkGetDeviceProcAddr(nint device, byte* pName)
        {
            string name = pName != null ? Marshal.PtrToStringUTF8((nint)pName) : null;
            if (name == null || !Entries().TryGetValue(name, out Entry entry) || entry.Level != Level.Device)
                return 0;
            return VulkanDriver.Current?.Get<Device>((ulong)device) != null ? entry.Address : 0;
        }

        private static Dictionary<string, Entry> Entries()
        {
            if (s_entries != null)
                return s_entries;
            var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            void Add(string name, nint address, Level level) => entries.Add(name, new Entry(address, level));

            Add(nameof(vkGetInstanceProcAddr), (nint)(delegate*<nint, byte*, nint>)&vkGetInstanceProcAddr, Level.Global);
            Add(nameof(VulkanAbi.vkEnumerateInstanceVersion), (nint)(delegate*<uint*, VkResult>)&VulkanAbi.vkEnumerateInstanceVersion, Level.Global);
            Add(nameof(VulkanAbi.vkEnumerateInstanceExtensionProperties), (nint)(delegate*<byte*, uint*, VkExtensionProperties*, VkResult>)&VulkanAbi.vkEnumerateInstanceExtensionProperties, Level.Global);
            Add(nameof(VulkanAbi.vkEnumerateInstanceLayerProperties), (nint)(delegate*<uint*, VkLayerProperties*, VkResult>)&VulkanAbi.vkEnumerateInstanceLayerProperties, Level.Global);
            Add(nameof(VulkanAbi.vkCreateInstance), (nint)(delegate*<VkInstanceCreateInfo*, VkAllocationCallbacks*, nint*, VkResult>)&VulkanAbi.vkCreateInstance, Level.Global);

            Add(nameof(VulkanAbi.vkDestroyInstance), (nint)(delegate*<nint, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyInstance, Level.Instance);
            Add(nameof(VulkanAbi.vkEnumeratePhysicalDevices), (nint)(delegate*<nint, uint*, nint*, VkResult>)&VulkanAbi.vkEnumeratePhysicalDevices, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceProperties), (nint)(delegate*<nint, VkPhysicalDeviceProperties*, void>)&VulkanAbi.vkGetPhysicalDeviceProperties, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceProperties2), (nint)(delegate*<nint, VkPhysicalDeviceProperties2*, void>)&VulkanAbi.vkGetPhysicalDeviceProperties2, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceFeatures), (nint)(delegate*<nint, VkPhysicalDeviceFeatures*, void>)&VulkanAbi.vkGetPhysicalDeviceFeatures, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceFeatures2), (nint)(delegate*<nint, VkPhysicalDeviceFeatures2*, void>)&VulkanAbi.vkGetPhysicalDeviceFeatures2, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceMemoryProperties), (nint)(delegate*<nint, VkPhysicalDeviceMemoryProperties*, void>)&VulkanAbi.vkGetPhysicalDeviceMemoryProperties, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceMemoryProperties2), (nint)(delegate*<nint, VkPhysicalDeviceMemoryProperties2*, void>)&VulkanAbi.vkGetPhysicalDeviceMemoryProperties2, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceQueueFamilyProperties), (nint)(delegate*<nint, uint*, VkQueueFamilyProperties*, void>)&VulkanAbi.vkGetPhysicalDeviceQueueFamilyProperties, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceQueueFamilyProperties2), (nint)(delegate*<nint, uint*, VkQueueFamilyProperties2*, void>)&VulkanAbi.vkGetPhysicalDeviceQueueFamilyProperties2, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceFormatProperties), (nint)(delegate*<nint, VkFormat, VkFormatProperties*, void>)&VulkanAbi.vkGetPhysicalDeviceFormatProperties, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceImageFormatProperties), (nint)(delegate*<nint, VkFormat, VkImageType, VkImageTiling, uint, uint, VkImageFormatProperties*, VkResult>)&VulkanAbi.vkGetPhysicalDeviceImageFormatProperties, Level.Instance);
            Add(nameof(VulkanAbi.vkDestroySurfaceKHR), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroySurfaceKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceSurfaceSupportKHR), (nint)(delegate*<nint, uint, ulong, uint*, VkResult>)&VulkanAbi.vkGetPhysicalDeviceSurfaceSupportKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR), (nint)(delegate*<nint, ulong, VkSurfaceCapabilitiesKHR*, VkResult>)&VulkanAbi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceSurfaceFormatsKHR), (nint)(delegate*<nint, ulong, uint*, VkSurfaceFormatKHR*, VkResult>)&VulkanAbi.vkGetPhysicalDeviceSurfaceFormatsKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceSurfacePresentModesKHR), (nint)(delegate*<nint, ulong, uint*, VkPresentModeKHR*, VkResult>)&VulkanAbi.vkGetPhysicalDeviceSurfacePresentModesKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceDisplayPropertiesKHR), (nint)(delegate*<nint, uint*, VkDisplayPropertiesKHR*, VkResult>)&VulkanAbi.vkGetPhysicalDeviceDisplayPropertiesKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetPhysicalDeviceDisplayPlanePropertiesKHR), (nint)(delegate*<nint, uint*, VkDisplayPlanePropertiesKHR*, VkResult>)&VulkanAbi.vkGetPhysicalDeviceDisplayPlanePropertiesKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetDisplayPlaneSupportedDisplaysKHR), (nint)(delegate*<nint, uint, uint*, ulong*, VkResult>)&VulkanAbi.vkGetDisplayPlaneSupportedDisplaysKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetDisplayModePropertiesKHR), (nint)(delegate*<nint, ulong, uint*, VkDisplayModePropertiesKHR*, VkResult>)&VulkanAbi.vkGetDisplayModePropertiesKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkCreateDisplayModeKHR), (nint)(delegate*<nint, ulong, VkDisplayModeCreateInfoKHR*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateDisplayModeKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkGetDisplayPlaneCapabilitiesKHR), (nint)(delegate*<nint, ulong, uint, VkDisplayPlaneCapabilitiesKHR*, VkResult>)&VulkanAbi.vkGetDisplayPlaneCapabilitiesKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkCreateDisplayPlaneSurfaceKHR), (nint)(delegate*<nint, VkDisplaySurfaceCreateInfoKHR*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateDisplayPlaneSurfaceKHR, Level.Instance);
            Add(nameof(VulkanAbi.vkEnumerateDeviceExtensionProperties), (nint)(delegate*<nint, byte*, uint*, VkExtensionProperties*, VkResult>)&VulkanAbi.vkEnumerateDeviceExtensionProperties, Level.Instance);
            Add(nameof(VulkanAbi.vkEnumerateDeviceLayerProperties), (nint)(delegate*<nint, uint*, VkLayerProperties*, VkResult>)&VulkanAbi.vkEnumerateDeviceLayerProperties, Level.Instance);
            Add(nameof(VulkanAbi.vkCreateDevice), (nint)(delegate*<nint, VkDeviceCreateInfo*, VkAllocationCallbacks*, nint*, VkResult>)&VulkanAbi.vkCreateDevice, Level.Instance);

            Add(nameof(vkGetDeviceProcAddr), (nint)(delegate*<nint, byte*, nint>)&vkGetDeviceProcAddr, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyDevice), (nint)(delegate*<nint, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyDevice, Level.Device);
            Add(nameof(VulkanAbi.vkGetDeviceQueue), (nint)(delegate*<nint, uint, uint, nint*, void>)&VulkanAbi.vkGetDeviceQueue, Level.Device);
            Add(nameof(VulkanAbi.vkGetDeviceQueue2), (nint)(delegate*<nint, VkDeviceQueueInfo2*, nint*, void>)&VulkanAbi.vkGetDeviceQueue2, Level.Device);
            Add(nameof(VulkanAbi.vkDeviceWaitIdle), (nint)(delegate*<nint, VkResult>)&VulkanAbi.vkDeviceWaitIdle, Level.Device);
            Add(nameof(VulkanAbi.vkQueueWaitIdle), (nint)(delegate*<nint, VkResult>)&VulkanAbi.vkQueueWaitIdle, Level.Device);
            Add(nameof(VulkanAbi.vkQueueSubmit), (nint)(delegate*<nint, uint, VkSubmitInfo*, ulong, VkResult>)&VulkanAbi.vkQueueSubmit, Level.Device);
            Add(nameof(VulkanAbi.vkAllocateMemory), (nint)(delegate*<nint, VkMemoryAllocateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkAllocateMemory, Level.Device);
            Add(nameof(VulkanAbi.vkFreeMemory), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkFreeMemory, Level.Device);
            Add(nameof(VulkanAbi.vkMapMemory), (nint)(delegate*<nint, ulong, ulong, ulong, uint, void**, VkResult>)&VulkanAbi.vkMapMemory, Level.Device);
            Add(nameof(VulkanAbi.vkUnmapMemory), (nint)(delegate*<nint, ulong, void>)&VulkanAbi.vkUnmapMemory, Level.Device);
            Add(nameof(VulkanAbi.vkFlushMappedMemoryRanges), (nint)(delegate*<nint, uint, VkMappedMemoryRange*, VkResult>)&VulkanAbi.vkFlushMappedMemoryRanges, Level.Device);
            Add(nameof(VulkanAbi.vkInvalidateMappedMemoryRanges), (nint)(delegate*<nint, uint, VkMappedMemoryRange*, VkResult>)&VulkanAbi.vkInvalidateMappedMemoryRanges, Level.Device);
            Add(nameof(VulkanAbi.vkCreateBuffer), (nint)(delegate*<nint, VkBufferCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyBuffer), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkGetBufferMemoryRequirements), (nint)(delegate*<nint, ulong, VkMemoryRequirements*, void>)&VulkanAbi.vkGetBufferMemoryRequirements, Level.Device);
            Add(nameof(VulkanAbi.vkBindBufferMemory), (nint)(delegate*<nint, ulong, ulong, ulong, VkResult>)&VulkanAbi.vkBindBufferMemory, Level.Device);
            Add(nameof(VulkanAbi.vkCreateFence), (nint)(delegate*<nint, VkFenceCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateFence, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyFence), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyFence, Level.Device);
            Add(nameof(VulkanAbi.vkResetFences), (nint)(delegate*<nint, uint, ulong*, VkResult>)&VulkanAbi.vkResetFences, Level.Device);
            Add(nameof(VulkanAbi.vkGetFenceStatus), (nint)(delegate*<nint, ulong, VkResult>)&VulkanAbi.vkGetFenceStatus, Level.Device);
            Add(nameof(VulkanAbi.vkWaitForFences), (nint)(delegate*<nint, uint, ulong*, uint, ulong, VkResult>)&VulkanAbi.vkWaitForFences, Level.Device);
            Add(nameof(VulkanAbi.vkCreateDescriptorSetLayout), (nint)(delegate*<nint, VkDescriptorSetLayoutCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateDescriptorSetLayout, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyDescriptorSetLayout), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyDescriptorSetLayout, Level.Device);
            Add(nameof(VulkanAbi.vkCreateDescriptorPool), (nint)(delegate*<nint, VkDescriptorPoolCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateDescriptorPool, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyDescriptorPool), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyDescriptorPool, Level.Device);
            Add(nameof(VulkanAbi.vkResetDescriptorPool), (nint)(delegate*<nint, ulong, uint, VkResult>)&VulkanAbi.vkResetDescriptorPool, Level.Device);
            Add(nameof(VulkanAbi.vkAllocateDescriptorSets), (nint)(delegate*<nint, VkDescriptorSetAllocateInfo*, ulong*, VkResult>)&VulkanAbi.vkAllocateDescriptorSets, Level.Device);
            Add(nameof(VulkanAbi.vkFreeDescriptorSets), (nint)(delegate*<nint, ulong, uint, ulong*, VkResult>)&VulkanAbi.vkFreeDescriptorSets, Level.Device);
            Add(nameof(VulkanAbi.vkUpdateDescriptorSets), (nint)(delegate*<nint, uint, VkWriteDescriptorSet*, uint, VkCopyDescriptorSet*, void>)&VulkanAbi.vkUpdateDescriptorSets, Level.Device);
            Add(nameof(VulkanAbi.vkCreatePipelineLayout), (nint)(delegate*<nint, VkPipelineLayoutCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreatePipelineLayout, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyPipelineLayout), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyPipelineLayout, Level.Device);
            Add(nameof(VulkanAbi.vkCreateShaderModule), (nint)(delegate*<nint, VkShaderModuleCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateShaderModule, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyShaderModule), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyShaderModule, Level.Device);
            Add(nameof(VulkanAbi.vkCreateComputePipelines), (nint)(delegate*<nint, ulong, uint, VkComputePipelineCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateComputePipelines, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyPipeline), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyPipeline, Level.Device);
            Add(nameof(VulkanAbi.vkCreateCommandPool), (nint)(delegate*<nint, VkCommandPoolCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateCommandPool, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyCommandPool), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyCommandPool, Level.Device);
            Add(nameof(VulkanAbi.vkResetCommandPool), (nint)(delegate*<nint, ulong, uint, VkResult>)&VulkanAbi.vkResetCommandPool, Level.Device);
            Add(nameof(VulkanAbi.vkAllocateCommandBuffers), (nint)(delegate*<nint, VkCommandBufferAllocateInfo*, nint*, VkResult>)&VulkanAbi.vkAllocateCommandBuffers, Level.Device);
            Add(nameof(VulkanAbi.vkFreeCommandBuffers), (nint)(delegate*<nint, ulong, uint, nint*, void>)&VulkanAbi.vkFreeCommandBuffers, Level.Device);
            Add(nameof(VulkanAbi.vkBeginCommandBuffer), (nint)(delegate*<nint, VkCommandBufferBeginInfo*, VkResult>)&VulkanAbi.vkBeginCommandBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkEndCommandBuffer), (nint)(delegate*<nint, VkResult>)&VulkanAbi.vkEndCommandBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkResetCommandBuffer), (nint)(delegate*<nint, uint, VkResult>)&VulkanAbi.vkResetCommandBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkCmdBindPipeline), (nint)(delegate*<nint, VkPipelineBindPoint, ulong, void>)&VulkanAbi.vkCmdBindPipeline, Level.Device);
            Add(nameof(VulkanAbi.vkCmdBindDescriptorSets), (nint)(delegate*<nint, VkPipelineBindPoint, ulong, uint, uint, ulong*, uint, uint*, void>)&VulkanAbi.vkCmdBindDescriptorSets, Level.Device);
            Add(nameof(VulkanAbi.vkCmdPushConstants), (nint)(delegate*<nint, ulong, uint, uint, uint, void*, void>)&VulkanAbi.vkCmdPushConstants, Level.Device);
            Add(nameof(VulkanAbi.vkCmdDispatch), (nint)(delegate*<nint, uint, uint, uint, void>)&VulkanAbi.vkCmdDispatch, Level.Device);
            Add(nameof(VulkanAbi.vkCmdPipelineBarrier), (nint)(delegate*<nint, uint, uint, uint, uint, VkMemoryBarrier*, uint, VkBufferMemoryBarrier*, uint, VkImageMemoryBarrier*, void>)&VulkanAbi.vkCmdPipelineBarrier, Level.Device);
            Add(nameof(VulkanAbi.vkCmdCopyBuffer), (nint)(delegate*<nint, ulong, ulong, uint, VkBufferCopy*, void>)&VulkanAbi.vkCmdCopyBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkCmdFillBuffer), (nint)(delegate*<nint, ulong, ulong, ulong, uint, void>)&VulkanAbi.vkCmdFillBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkCmdUpdateBuffer), (nint)(delegate*<nint, ulong, ulong, ulong, void*, void>)&VulkanAbi.vkCmdUpdateBuffer, Level.Device);

            Add(nameof(VulkanAbi.vkCreateSwapchainKHR), (nint)(delegate*<nint, VkSwapchainCreateInfoKHR*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateSwapchainKHR, Level.Device);
            Add(nameof(VulkanAbi.vkDestroySwapchainKHR), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroySwapchainKHR, Level.Device);
            Add(nameof(VulkanAbi.vkGetSwapchainImagesKHR), (nint)(delegate*<nint, ulong, uint*, ulong*, VkResult>)&VulkanAbi.vkGetSwapchainImagesKHR, Level.Device);
            Add(nameof(VulkanAbi.vkAcquireNextImageKHR), (nint)(delegate*<nint, ulong, ulong, ulong, ulong, uint*, VkResult>)&VulkanAbi.vkAcquireNextImageKHR, Level.Device);
            Add(nameof(VulkanAbi.vkWaitForPresentKHR), (nint)(delegate*<nint, ulong, ulong, ulong, VkResult>)&VulkanAbi.vkWaitForPresentKHR, Level.Device);
            Add(nameof(VulkanAbi.vkQueuePresentKHR), (nint)(delegate*<nint, VkPresentInfoKHR*, VkResult>)&VulkanAbi.vkQueuePresentKHR, Level.Device);
            Add(nameof(VulkanAbi.vkCreateSemaphore), (nint)(delegate*<nint, VkSemaphoreCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateSemaphore, Level.Device);
            Add(nameof(VulkanAbi.vkDestroySemaphore), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroySemaphore, Level.Device);
            Add(nameof(VulkanAbi.vkCreateImage), (nint)(delegate*<nint, VkImageCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateImage, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyImage), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyImage, Level.Device);
            Add(nameof(VulkanAbi.vkGetImageMemoryRequirements), (nint)(delegate*<nint, ulong, VkMemoryRequirements*, void>)&VulkanAbi.vkGetImageMemoryRequirements, Level.Device);
            Add(nameof(VulkanAbi.vkBindImageMemory), (nint)(delegate*<nint, ulong, ulong, ulong, VkResult>)&VulkanAbi.vkBindImageMemory, Level.Device);
            Add(nameof(VulkanAbi.vkGetImageSubresourceLayout), (nint)(delegate*<nint, ulong, VkImageSubresource*, VkSubresourceLayout*, void>)&VulkanAbi.vkGetImageSubresourceLayout, Level.Device);
            Add(nameof(VulkanAbi.vkCreateImageView), (nint)(delegate*<nint, VkImageViewCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateImageView, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyImageView), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyImageView, Level.Device);
            Add(nameof(VulkanAbi.vkCreateSampler), (nint)(delegate*<nint, VkSamplerCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateSampler, Level.Device);
            Add(nameof(VulkanAbi.vkDestroySampler), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroySampler, Level.Device);
            Add(nameof(VulkanAbi.vkCreateQueryPool), (nint)(delegate*<nint, VkQueryPoolCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateQueryPool, Level.Device);
            Add(nameof(VulkanAbi.vkDestroyQueryPool), (nint)(delegate*<nint, ulong, VkAllocationCallbacks*, void>)&VulkanAbi.vkDestroyQueryPool, Level.Device);
            Add(nameof(VulkanAbi.vkGetQueryPoolResults), (nint)(delegate*<nint, ulong, uint, uint, nuint, void*, ulong, uint, VkResult>)&VulkanAbi.vkGetQueryPoolResults, Level.Device);
            Add(nameof(VulkanAbi.vkCmdResetQueryPool), (nint)(delegate*<nint, ulong, uint, uint, void>)&VulkanAbi.vkCmdResetQueryPool, Level.Device);
            Add(nameof(VulkanAbi.vkCmdWriteTimestamp), (nint)(delegate*<nint, uint, ulong, uint, void>)&VulkanAbi.vkCmdWriteTimestamp, Level.Device);
            Add(nameof(VulkanAbi.vkCmdPipelineBarrier2), (nint)(delegate*<nint, VkDependencyInfo*, void>)&VulkanAbi.vkCmdPipelineBarrier2, Level.Device);
            Add(nameof(VulkanAbi.vkCmdClearColorImage), (nint)(delegate*<nint, ulong, VkImageLayout, VkClearColorValue*, uint, VkImageSubresourceRange*, void>)&VulkanAbi.vkCmdClearColorImage, Level.Device);
            Add(nameof(VulkanAbi.vkCmdCopyBufferToImage), (nint)(delegate*<nint, ulong, ulong, VkImageLayout, uint, VkBufferImageCopy*, void>)&VulkanAbi.vkCmdCopyBufferToImage, Level.Device);
            Add(nameof(VulkanAbi.vkCmdCopyImageToBuffer), (nint)(delegate*<nint, ulong, VkImageLayout, ulong, uint, VkBufferImageCopy*, void>)&VulkanAbi.vkCmdCopyImageToBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkCmdCopyImage), (nint)(delegate*<nint, ulong, VkImageLayout, ulong, VkImageLayout, uint, VkImageCopy*, void>)&VulkanAbi.vkCmdCopyImage, Level.Device);
            Add(nameof(VulkanAbi.vkCreateGraphicsPipelines), (nint)(delegate*<nint, ulong, uint, VkGraphicsPipelineCreateInfo*, VkAllocationCallbacks*, ulong*, VkResult>)&VulkanAbi.vkCreateGraphicsPipelines, Level.Device);
            Add(nameof(VulkanAbi.vkCmdBeginRendering), (nint)(delegate*<nint, VkRenderingInfo*, void>)&VulkanAbi.vkCmdBeginRendering, Level.Device);
            Add(nameof(VulkanAbi.vkCmdEndRendering), (nint)(delegate*<nint, void>)&VulkanAbi.vkCmdEndRendering, Level.Device);
            Add(nameof(VulkanAbi.vkCmdSetViewport), (nint)(delegate*<nint, uint, uint, VkViewport*, void>)&VulkanAbi.vkCmdSetViewport, Level.Device);
            Add(nameof(VulkanAbi.vkCmdSetScissor), (nint)(delegate*<nint, uint, uint, VkRect2D*, void>)&VulkanAbi.vkCmdSetScissor, Level.Device);
            Add(nameof(VulkanAbi.vkCmdBindVertexBuffers), (nint)(delegate*<nint, uint, uint, ulong*, ulong*, void>)&VulkanAbi.vkCmdBindVertexBuffers, Level.Device);
            Add(nameof(VulkanAbi.vkCmdBindIndexBuffer), (nint)(delegate*<nint, ulong, ulong, VkIndexType, void>)&VulkanAbi.vkCmdBindIndexBuffer, Level.Device);
            Add(nameof(VulkanAbi.vkCmdDraw), (nint)(delegate*<nint, uint, uint, uint, uint, void>)&VulkanAbi.vkCmdDraw, Level.Device);
            Add(nameof(VulkanAbi.vkCmdDrawIndexed), (nint)(delegate*<nint, uint, uint, uint, int, uint, void>)&VulkanAbi.vkCmdDrawIndexed, Level.Device);

            return s_entries = entries;
        }

        /// <summary>Every entry point's name, for tests and diagnostics.</summary>
        public static IReadOnlyCollection<string> EntryPoints => Entries().Keys;
    }
}

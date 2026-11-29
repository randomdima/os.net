using System;

namespace OsNet.Vulkan
{
    /// <summary>A call failed with <see cref="Result"/>; the C entry points return it to the app.</summary>
    public sealed class VulkanException(VkResult result, string message) : Exception(message)
    {
        public VkResult Result => result;

        public static VulkanException DeviceLost(string why) => new VulkanException(VkResult.VK_ERROR_DEVICE_LOST, why);
    }
}

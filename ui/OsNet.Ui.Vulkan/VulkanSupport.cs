using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Ui.Vulkan
{
    /// <summary>A GPU as Vulkan describes it, and whether the renderer can use it.</summary>
    public sealed record VulkanGpu(string Name, VkVersion Api, bool Software, bool Graphics, bool Swapchain, bool DynamicRendering, bool Synchronization2)
    {
        /// <summary>What the renderer needs: Vulkan 1.3's dynamic rendering and synchronization2, a graphics queue, and (to present) a swapchain.</summary>
        public bool Usable(bool present) => Api >= VkVersion.Version_1_3 && Graphics && DynamicRendering && Synchronization2 && (Swapchain || !present);

        public string Version => $"{Api.Major}.{Api.Minor}.{Api.Patch}";

        public bool Vulkan13 => Api >= VkVersion.Version_1_3;
    }

    /// <summary>
    /// What this machine's Vulkan offers the renderer, found without making a device: the loader, its version, the surface's
    /// instance extensions, and the GPUs. A startup check reads it to tell the user what is missing.
    /// </summary>
    public sealed record VulkanSupport(string Loader, VkVersion LoaderVersion, IReadOnlyList<string> MissingExtensions, IReadOnlyList<VulkanGpu> Gpus, string Problem)
    {
        public bool LoaderFound => Loader != null;

        public string LoaderVersionText => $"{LoaderVersion.Major}.{LoaderVersion.Minor}.{LoaderVersion.Patch}";

        public bool LoaderVulkan13 => LoaderVersion >= VkVersion.Version_1_3;

        /// <summary>The loader's file name on this OS: the one Vortice loads.</summary>
        public static string LoaderName => OperatingSystem.IsWindows() ? "vulkan-1.dll" : OperatingSystem.IsAndroid() ? "libvulkan.so" : "libvulkan.so.1";

        /// <summary>
        /// Probes the loader, the extensions <paramref name="surface"/> needs (none for null: off the screen only), and every
        /// GPU. Never throws: a failure is <see cref="Problem"/>.
        /// </summary>
        /// <remarks>Vortice's <c>vkInitialize</c> succeeds for a library that is not there, so the loader is loaded here first.</remarks>
        public static unsafe VulkanSupport Probe(UiSurface surface)
        {
            if (!NativeLibrary.TryLoad(LoaderName, out nint library))
                return new VulkanSupport(null, default, [], [], null);
            NativeLibrary.Free(library);
            try
            {
                if (vkInitialize(LoaderName) != VkResult.Success)
                    return new VulkanSupport(null, default, [], [], null);
                VkVersion version = vkEnumerateInstanceVersion();
                var missing = new List<string>(surface?.InstanceExtensions ?? []);
                uint count = 0;
                vkEnumerateInstanceExtensionProperties(&count, null);
                var extensions = new VkExtensionProperties[count];
                fixed (VkExtensionProperties* list = extensions)
                    vkEnumerateInstanceExtensionProperties(&count, list);
                foreach (VkExtensionProperties extension in extensions)
                    missing.Remove(Text(extension.extensionName));
                return new VulkanSupport(LoaderName, version, missing, FindGpus(), null);
            }
            catch (Exception e)
            {
                return new VulkanSupport(LoaderName, default, [], [], e.Message);
            }
        }

        private static unsafe List<VulkanGpu> FindGpus()
        {
            var gpus = new List<VulkanGpu>();
            var app = new VkApplicationInfo { apiVersion = VkVersion.Version_1_3 };
            var info = new VkInstanceCreateInfo { pApplicationInfo = &app };
            if (vkCreateInstance(&info, out VkInstance instance) != VkResult.Success)
                return gpus;
            VkInstanceApi api = GetApi(instance);
            try
            {
                uint count = 0;
                api.vkEnumeratePhysicalDevices(&count, null);
                var devices = new VkPhysicalDevice[count];
                fixed (VkPhysicalDevice* list = devices)
                    api.vkEnumeratePhysicalDevices(&count, list);
                foreach (VkPhysicalDevice device in devices)
                    gpus.Add(Describe(api, device));
            }
            finally
            {
                api.vkDestroyInstance();
            }
            return gpus;
        }

        private static unsafe VulkanGpu Describe(VkInstanceApi api, VkPhysicalDevice device)
        {
            VkPhysicalDeviceProperties properties;
            api.vkGetPhysicalDeviceProperties(device, &properties);
            bool graphics = false;
            uint families = 0;
            api.vkGetPhysicalDeviceQueueFamilyProperties(device, &families, null);
            var queues = new VkQueueFamilyProperties[families];
            fixed (VkQueueFamilyProperties* list = queues)
                api.vkGetPhysicalDeviceQueueFamilyProperties(device, &families, list);
            foreach (VkQueueFamilyProperties family in queues)
                graphics |= (family.queueFlags & VkQueueFlags.Graphics) != 0;
            bool swapchain = false;
            uint count = 0;
            api.vkEnumerateDeviceExtensionProperties(device, null, &count, null);
            var extensions = new VkExtensionProperties[count];
            fixed (VkExtensionProperties* list = extensions)
                api.vkEnumerateDeviceExtensionProperties(device, null, &count, list);
            foreach (VkExtensionProperties extension in extensions)
                swapchain |= Text(extension.extensionName) == "VK_KHR_swapchain";
            var features13 = new VkPhysicalDeviceVulkan13Features();
            var features = new VkPhysicalDeviceFeatures2 { pNext = &features13 };
            bool v13 = properties.apiVersion >= VkVersion.Version_1_3;
            if (v13)
                api.vkGetPhysicalDeviceFeatures2(device, &features);
            return new VulkanGpu(Text(properties.deviceName), properties.apiVersion, properties.deviceType == VkPhysicalDeviceType.Cpu, graphics, swapchain,
                v13 && features13.dynamicRendering, v13 && features13.synchronization2);
        }

        private static unsafe string Text(byte* chars) => Marshal.PtrToStringUTF8((nint)chars) ?? "";
    }
}

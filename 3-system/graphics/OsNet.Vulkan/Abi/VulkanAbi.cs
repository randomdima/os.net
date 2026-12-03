using System;
using System.Runtime.InteropServices;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;

namespace OsNet.Vulkan.Abi
{
    /// <summary>
    /// The Vulkan C ABI apps call (GPU-Plan.md §3.4): one static method per entry point, with the C signature, reached by
    /// function pointer through <c>vkGetInstanceProcAddr</c> and <c>vkGetDeviceProcAddr</c> (<see cref="VulkanLibrary"/>).
    /// The calling convention is the managed one, which on x86-64 is SysV as the C ABI is, and a call into it needs no
    /// transition (OS-Plan.md D18, D48).
    /// </summary>
    /// <remarks>
    /// <para>Handles are checked before anything else: a stale or forged handle is an invalid call, answered with
    /// VK_ERROR_DEVICE_LOST where the function has a result (an app's handles go stale when its instance is released) and
    /// ignored where it has none. Nothing an app passes reaches the host's objects unchecked; the valid-usage rules beyond
    /// that are the host driver's to enforce (Venus) or the debug build's (GPU-Plan.md §4.0).</para>
    /// <para>No exception leaves an entry point: the C ABI has none.</para>
    /// <para>Allocation callbacks are accepted and not used: the front end's memory is managed.</para>
    /// </remarks>
    public static unsafe partial class VulkanAbi
    {
        /// <summary>The highest version the front end implements (GPU-Plan.md §4.6).</summary>
        public const uint ApiVersion = VkConstants.VK_API_VERSION_1_3;

        /// <summary>
        /// How long <c>vkCreateInstance</c> waits for a GPU driver that is starting (Tech-Debt B21): the AMD driver's whole
        /// bring-up, firmware and queues, takes about a second on the 780M; the rest is margin.
        /// </summary>
        public static readonly TimeSpan BackendStartTimeout = TimeSpan.FromSeconds(60);

        private static VulkanDriver Driver => VulkanDriver.Current;

        private static VkResult Failed(Exception e)
        {
            switch (e)
            {
                case VulkanException vulkan:
                    return vulkan.Result;
                case OutOfMemoryException:
                    return VkResult.VK_ERROR_OUT_OF_HOST_MEMORY;
                default:
                    Console.WriteLine("vulkan: unexpected failure: " + e);
                    return VkResult.VK_ERROR_UNKNOWN;
            }
        }

        private static void Ignored(string function, Exception e)
        {
            if (e is VulkanException { Result: VkResult.VK_ERROR_DEVICE_LOST })
                return;
            Driver?.Invalid(function + ": " + e.Message);
        }

        private static string Utf8(byte* text) => text == null ? null : Marshal.PtrToStringUTF8((nint)text);

        private static bool Equal(byte* text, ReadOnlySpan<byte> name)
        {
            for (int i = 0; i < name.Length; i++)
            {
                if (text[i] != name[i])
                    return false;
            }
            return text[name.Length] == 0;
        }

        /// <summary>Vulkan's two-call enumeration: the count, or up to it filled and VK_INCOMPLETE when it was too small.</summary>
        private static VkResult Enumerate<T>(ReadOnlySpan<T> items, uint* count, T* output) where T : unmanaged
        {
            if (count == null)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            if (output == null)
            {
                *count = (uint)items.Length;
                return VkResult.VK_SUCCESS;
            }
            int written = Math.Min((int)*count, items.Length);
            items[..written].CopyTo(new Span<T>(output, written));
            *count = (uint)written;
            return written < items.Length ? VkResult.VK_INCOMPLETE : VkResult.VK_SUCCESS;
        }

        // ---- global ----

        public static VkResult vkEnumerateInstanceVersion(uint* pApiVersion)
        {
            if (pApiVersion == null)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            *pApiVersion = ApiVersion;
            return VkResult.VK_SUCCESS;
        }

        /// <summary>VK_KHR_surface and VK_KHR_display: presenting to the screen the host lends.</summary>
        public static VkResult vkEnumerateInstanceExtensionProperties(byte* pLayerName, uint* pPropertyCount, VkExtensionProperties* pProperties)
            => pLayerName != null ? VkResult.VK_ERROR_LAYER_NOT_PRESENT : Enumerate<VkExtensionProperties>(InstanceExtensions, pPropertyCount, pProperties);

        /// <summary>No layers: layers are native libraries, which os.net does not load.</summary>
        public static VkResult vkEnumerateInstanceLayerProperties(uint* pPropertyCount, VkLayerProperties* pProperties)
            => Enumerate(ReadOnlySpan<VkLayerProperties>.Empty, pPropertyCount, pProperties);

        public static VkResult vkCreateInstance(VkInstanceCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, nint* pInstance)
        {
            try
            {
                if (pCreateInfo == null || pInstance == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                VulkanDriver driver = Driver;
                IGpuBackend backend = driver?.Backend;
                if (backend == null && driver?.IsBackendStarting == true)
                {
                    Console.WriteLine("vulkan: an instance waits for the GPU's driver, which is starting");
                    backend = driver.WaitForBackend(BackendStartTimeout);
                }
                if (backend == null)
                    return VkResult.VK_ERROR_INCOMPATIBLE_DRIVER;
                if (pCreateInfo->enabledLayerCount != 0)
                    return VkResult.VK_ERROR_LAYER_NOT_PRESENT;
                if (!Offered(pCreateInfo->enabledExtensionCount, pCreateInfo->ppEnabledExtensionNames, InstanceExtensions))
                    return VkResult.VK_ERROR_EXTENSION_NOT_PRESENT;
                VkApplicationInfo* app = pCreateInfo->pApplicationInfo;
                uint requested = app != null && app->apiVersion != 0 ? app->apiVersion : VkConstants.VK_API_VERSION_1_0;
                var instance = new Instance(OsNet.Runtime.App.CurrentId, app != null ? Utf8(app->pApplicationName) : null, requested)
                {
                    Presentation = pCreateInfo->enabledExtensionCount != 0,
                    Backend = backend,
                };
                driver.Add(instance);
                try
                {
                    VkInstanceCreateInfo info = *pCreateInfo;
                    info.pNext = null;                  // debug messengers and validation features: no layers
                    info.flags = 0;
                    info.enabledExtensionCount = 0;     // the window system is the front end's, not the host's
                    info.ppEnabledExtensionNames = null;
                    instance.Session = backend.Open(&info, instance.Handle, driver);
                    OpenPhysicalDevices(driver, instance);
                    driver.Register(instance);
                }
                catch
                {
                    driver.Release(instance, "its creation failed");
                    throw;
                }
                *pInstance = (nint)instance.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        private static void OpenPhysicalDevices(VulkanDriver driver, Instance instance)
        {
            int count = instance.Session.CountAdapters();
            var devices = new PhysicalDevice[count];
            Span<ulong> handles = stackalloc ulong[count];
            for (int i = 0; i < count; i++)
            {
                devices[i] = new PhysicalDevice(instance);
                handles[i] = driver.Add(devices[i]);
            }
            IGpuAdapter[] adapters = instance.Session.OpenAdapters(handles);
            for (int i = 0; i < count; i++)
            {
                PhysicalDevice device = devices[i];
                device.Adapter = adapters[i];
                VkPhysicalDeviceProperties properties;
                device.Adapter.GetProperties(&properties);
                device.ApiVersion = Math.Min(properties.apiVersion, ApiVersion);
                device.MaxSamplerAnisotropy = properties.limits.maxSamplerAnisotropy;
                device.MaxSamplerLodBias = properties.limits.maxSamplerLodBias;
                fixed (VkPhysicalDeviceMemoryProperties* memory = &device.Memory)
                    device.Adapter.GetMemoryProperties(memory);
                var families = new VkQueueFamilyProperties[device.Adapter.GetQueueFamilies(Span<VkQueueFamilyProperties>.Empty)];
                device.Adapter.GetQueueFamilies(families);
                device.QueueFamilies = families;
            }
            instance.PhysicalDevices = devices;
        }

        public static void vkDestroyInstance(nint instance, VkAllocationCallbacks* pAllocator)
        {
            if (instance == 0)
                return;
            VulkanDriver driver = Driver;
            Instance target = driver?.Get<Instance>((ulong)instance);
            if (target == null)
            {
                driver?.UnknownDestroyed();
                return;
            }
            driver.Release(target, "destroyed");
        }

        // ---- physical devices ----

        public static VkResult vkEnumeratePhysicalDevices(nint instance, uint* pPhysicalDeviceCount, nint* pPhysicalDevices)
        {
            Instance target = Driver?.Get<Instance>((ulong)instance);
            if (target == null || target.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            PhysicalDevice[] devices = target.PhysicalDevices;
            Span<nint> handles = stackalloc nint[devices.Length];
            for (int i = 0; i < devices.Length; i++)
                handles[i] = (nint)devices[i].Handle;
            return Enumerate<nint>(handles, pPhysicalDeviceCount, pPhysicalDevices);
        }

        private static PhysicalDevice PhysicalDeviceOf(nint handle, string function)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)handle);
            if (device == null)
                Driver?.Invalid(function + " of an unknown physical device");
            return device;
        }

        public static void vkGetPhysicalDeviceProperties(nint physicalDevice, VkPhysicalDeviceProperties* pProperties)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceProperties));
            if (device == null || pProperties == null)
                return;
            try
            {
                device.Adapter.GetProperties(pProperties);
                pProperties->apiVersion = device.ApiVersion;
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetPhysicalDeviceProperties), e);
            }
        }

        public static void vkGetPhysicalDeviceProperties2(nint physicalDevice, VkPhysicalDeviceProperties2* pProperties)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceProperties2));
            if (device == null || pProperties == null || pProperties->sType != VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2)
                return;
            try
            {
                device.Adapter.GetProperties2(pProperties);
                pProperties->properties.apiVersion = device.ApiVersion;
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetPhysicalDeviceProperties2), e);
            }
        }

        public static void vkGetPhysicalDeviceFeatures(nint physicalDevice, VkPhysicalDeviceFeatures* pFeatures)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceFeatures));
            if (device == null || pFeatures == null)
                return;
            try
            {
                device.Adapter.GetFeatures(pFeatures);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetPhysicalDeviceFeatures), e);
            }
        }

        public static void vkGetPhysicalDeviceFeatures2(nint physicalDevice, VkPhysicalDeviceFeatures2* pFeatures)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceFeatures2));
            if (device == null || pFeatures == null || pFeatures->sType != VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2)
                return;
            try
            {
                device.Adapter.GetFeatures2(pFeatures);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetPhysicalDeviceFeatures2), e);
            }
            // The front end's own features (its window system's): present ids and waits for them.
            for (var next = (VkBaseStructure*)pFeatures->pNext; next != null; next = (VkBaseStructure*)next->pNext)
            {
                if (next->sType == VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_ID_FEATURES_KHR)
                    ((VkPhysicalDevicePresentIdFeaturesKHR*)next)->presentId = 1;
                else if (next->sType == VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_WAIT_FEATURES_KHR)
                    ((VkPhysicalDevicePresentWaitFeaturesKHR*)next)->presentWait = 1;
            }
        }

        public static void vkGetPhysicalDeviceMemoryProperties(nint physicalDevice, VkPhysicalDeviceMemoryProperties* pMemoryProperties)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceMemoryProperties));
            if (device != null && pMemoryProperties != null)
                *pMemoryProperties = device.Memory;
        }

        public static void vkGetPhysicalDeviceMemoryProperties2(nint physicalDevice, VkPhysicalDeviceMemoryProperties2* pMemoryProperties)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceMemoryProperties2));
            if (device != null && pMemoryProperties != null && pMemoryProperties->sType == VkStructureType.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PROPERTIES_2)
                pMemoryProperties->memoryProperties = device.Memory;
        }

        public static void vkGetPhysicalDeviceQueueFamilyProperties(nint physicalDevice, uint* pQueueFamilyPropertyCount, VkQueueFamilyProperties* pQueueFamilyProperties)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceQueueFamilyProperties));
            if (device != null)
                Enumerate<VkQueueFamilyProperties>(device.QueueFamilies, pQueueFamilyPropertyCount, pQueueFamilyProperties);
        }

        public static void vkGetPhysicalDeviceQueueFamilyProperties2(nint physicalDevice, uint* pQueueFamilyPropertyCount, VkQueueFamilyProperties2* pQueueFamilyProperties)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceQueueFamilyProperties2));
            if (device == null || pQueueFamilyPropertyCount == null)
                return;
            VkQueueFamilyProperties[] families = device.QueueFamilies;
            if (pQueueFamilyProperties == null)
            {
                *pQueueFamilyPropertyCount = (uint)families.Length;
                return;
            }
            int written = Math.Min((int)*pQueueFamilyPropertyCount, families.Length);
            for (int i = 0; i < written; i++)
                pQueueFamilyProperties[i].queueFamilyProperties = families[i];
            *pQueueFamilyPropertyCount = (uint)written;
        }

        public static void vkGetPhysicalDeviceFormatProperties(nint physicalDevice, VkFormat format, VkFormatProperties* pFormatProperties)
        {
            PhysicalDevice device = PhysicalDeviceOf(physicalDevice, nameof(vkGetPhysicalDeviceFormatProperties));
            if (device == null || pFormatProperties == null)
                return;
            try
            {
                device.Adapter.GetFormatProperties(format, pFormatProperties);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkGetPhysicalDeviceFormatProperties), e);
            }
        }

        /// <summary>VK_KHR_swapchain, the front end's; the host's extensions are not offered.</summary>
        public static VkResult vkEnumerateDeviceExtensionProperties(nint physicalDevice, byte* pLayerName, uint* pPropertyCount, VkExtensionProperties* pProperties)
        {
            if (Driver?.Get<PhysicalDevice>((ulong)physicalDevice) == null)
                return VkResult.VK_ERROR_DEVICE_LOST;
            return pLayerName != null ? VkResult.VK_ERROR_LAYER_NOT_PRESENT : Enumerate<VkExtensionProperties>(DeviceExtensions, pPropertyCount, pProperties);
        }

        public static VkResult vkEnumerateDeviceLayerProperties(nint physicalDevice, uint* pPropertyCount, VkLayerProperties* pProperties)
            => Enumerate(ReadOnlySpan<VkLayerProperties>.Empty, pPropertyCount, pProperties);
    }
}

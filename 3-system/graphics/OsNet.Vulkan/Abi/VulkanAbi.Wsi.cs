using System;
using System.Collections.Generic;
using System.Text;
using OsNet.Devices;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;

namespace OsNet.Vulkan.Abi
{
    /// <summary>
    /// The window-system integration, in the front end as Mesa's Venus driver keeps it in the guest (Venus forwards no
    /// swapchain): VK_KHR_surface with VK_KHR_display, whose one display is the screen the host lends and whose one
    /// mode is the size that screen asks for, and VK_KHR_swapchain over that screen's presentation port (OS-Plan.md D52).
    /// FIFO only, at the port's refresh rate.
    /// </summary>
    public static unsafe partial class VulkanAbi
    {
        private const uint SurfaceSpecVersion = 25, DisplaySpecVersion = 23, SwapchainSpecVersion = 70, PresentIdSpecVersion = 1, PresentWaitSpecVersion = 1,
            IncrementalPresentSpecVersion = 2;
        private const uint MaxSwapchainImages = 4;
        /// <summary>Three images: one shown, one queued behind it, one being drawn.</summary>
        private const uint DefaultSwapchainImages = 3;
        private const uint MaxSurfaceExtent = 4096;
        private const uint SwapchainUsage = (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_SRC_BIT
            | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_DST_BIT);
        private const uint IdentityTransform = (uint)VkSurfaceTransformFlagBitsKHR.VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR;
        private const uint OpaqueAlpha = (uint)VkCompositeAlphaFlagBitsKHR.VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR;
        private static readonly TimeSpan PresenterStop = TimeSpan.FromSeconds(2);

        /// <summary>The formats a scanout shows in place (B8G8R8X8 in memory), if the device renders to linear images of them.</summary>
        private static readonly VkFormat[] SurfaceFormats = [VkFormat.VK_FORMAT_B8G8R8A8_UNORM, VkFormat.VK_FORMAT_B8G8R8A8_SRGB];

        private static VkExtensionProperties[] s_instanceExtensions;
        private static VkExtensionProperties[] s_deviceExtensions;

        private static VkExtensionProperties Extension(string name, uint version)
        {
            var extension = new VkExtensionProperties { specVersion = version };
            Encoding.ASCII.GetBytes(name, new Span<byte>(extension.extensionName, (int)VkConstants.VK_MAX_EXTENSION_NAME_SIZE));
            return extension;
        }

        internal static VkExtensionProperties[] InstanceExtensions => s_instanceExtensions ??=
            [Extension("VK_KHR_surface", SurfaceSpecVersion), Extension("VK_KHR_display", DisplaySpecVersion)];

        /// <summary>
        /// The swapchain; present ids with waits for them, so an app can render each frame just in time (GPU-Perf-Plan.md
        /// F3); presents that say what changed, so the port copies and flushes only that (F4).
        /// </summary>
        internal static VkExtensionProperties[] DeviceExtensions => s_deviceExtensions ??=
        [
            Extension("VK_KHR_swapchain", SwapchainSpecVersion), Extension("VK_KHR_present_id", PresentIdSpecVersion), Extension("VK_KHR_present_wait", PresentWaitSpecVersion),
            Extension("VK_KHR_incremental_present", IncrementalPresentSpecVersion),
        ];

        /// <summary>Whether <paramref name="name"/> is among the <paramref name="count"/> extension names.</summary>
        private static bool Enabled(uint count, byte** names, ReadOnlySpan<byte> name)
        {
            for (uint i = 0; i < count; i++)
            {
                if (names != null && names[i] != null && Equal(names[i], name))
                    return true;
            }
            return false;
        }

        /// <summary>Whether every one of the <paramref name="count"/> names is one of <paramref name="offered"/>.</summary>
        private static bool Offered(uint count, byte** names, VkExtensionProperties[] offered)
        {
            for (uint i = 0; i < count; i++)
            {
                string name = names != null ? Utf8(names[i]) : null;
                bool found = false;
                foreach (VkExtensionProperties extension in offered)
                    found |= name != null && Name(extension) == name;
                if (!found)
                    return false;
            }
            return true;
        }

        private static string Name(VkExtensionProperties extension) => System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)extension.extensionName);

        // ---- displays ----

        /// <summary>The physical device's display, while the host has a screen to lend; made on first use.</summary>
        private static Display DisplayOf(PhysicalDevice device)
        {
            VulkanDriver driver = Driver;
            if (driver?.Screen is not { } screen || screen.Mode.Width <= 0)
                return null;
            lock (device.Instance.Lock)
            {
                if (device.Display != null)
                    return device.Display;
            }
            var display = new Display(device);
            driver.Add(display);
            display.Mode = new DisplayMode(display);
            driver.Add(display.Mode);
            lock (device.Instance.Lock)
            {
                if (device.Display == null)
                    return device.Display = display;
            }
            driver.Remove(display.Mode);
            driver.Remove(display);
            return device.Display;
        }

        private static VkExtent2D ScreenMode()
        {
            (int width, int height) = Driver?.Screen?.Mode ?? (0, 0);
            return new VkExtent2D { width = (uint)Math.Max(width, 0), height = (uint)Math.Max(height, 0) };
        }

        public static VkResult vkGetPhysicalDeviceDisplayPropertiesKHR(nint physicalDevice, uint* pPropertyCount, VkDisplayPropertiesKHR* pProperties)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            if (!device.Instance.Presentation)
                return VkResult.VK_ERROR_EXTENSION_NOT_PRESENT;
            Display display = DisplayOf(device);
            if (display == null)
                return Enumerate(ReadOnlySpan<VkDisplayPropertiesKHR>.Empty, pPropertyCount, pProperties);
            Span<VkDisplayPropertiesKHR> properties = stackalloc VkDisplayPropertiesKHR[1];
            properties[0] = Properties(display.Handle, ScreenMode(), Driver?.Screen?.Display);
            return Enumerate<VkDisplayPropertiesKHR>(properties, pPropertyCount, pProperties);
        }

        /// <summary>
        /// What the display says about itself (its EDID through <see cref="IScreen.Display"/>): its name; its visible area in
        /// millimetres, (0, 0) when it gives none, as Mesa's <c>wsi_display</c> reports a connector without a size, never a
        /// made-up density; and its native resolution, else the mode shown.
        /// </summary>
        internal static VkDisplayPropertiesKHR Properties(ulong display, VkExtent2D mode, DisplayIdentity identity)
        {
            bool sized = identity is { WidthMillimetres: > 0, HeightMillimetres: > 0 };
            return new VkDisplayPropertiesKHR
            {
                display = display,
                displayName = DisplayName(identity?.Name),
                physicalDimensions = sized ? new VkExtent2D { width = (uint)identity.WidthMillimetres, height = (uint)identity.HeightMillimetres } : default,
                physicalResolution = identity is { NativeWidth: > 0, NativeHeight: > 0 } ? new VkExtent2D { width = (uint)identity.NativeWidth, height = (uint)identity.NativeHeight } : mode,
                supportedTransforms = IdentityTransform,
            };
        }

        private static readonly Dictionary<string, nint> s_displayNames = new Dictionary<string, nint>();

        /// <summary>
        /// The display's name, in memory that lives as long as the front end (the app keeps the pointer): one copy per name
        /// seen, a handful at most.
        /// </summary>
        private static byte* DisplayName(string name)
        {
            name ??= "os.net screen";
            lock (s_displayNames)
            {
                if (!s_displayNames.TryGetValue(name, out nint copy))
                {
                    byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(name);
                    copy = (nint)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)utf8.Length + 1);
                    utf8.CopyTo(new Span<byte>((void*)copy, utf8.Length));
                    s_displayNames[name] = copy;
                }
                return (byte*)copy;
            }
        }

        public static VkResult vkGetPhysicalDeviceDisplayPlanePropertiesKHR(nint physicalDevice, uint* pPropertyCount, VkDisplayPlanePropertiesKHR* pProperties)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            if (!device.Instance.Presentation)
                return VkResult.VK_ERROR_EXTENSION_NOT_PRESENT;
            Span<VkDisplayPlanePropertiesKHR> planes = stackalloc VkDisplayPlanePropertiesKHR[1];
            planes[0] = new VkDisplayPlanePropertiesKHR { currentDisplay = DisplayOf(device)?.Handle ?? 0 };
            return Enumerate<VkDisplayPlanePropertiesKHR>(planes, pPropertyCount, pProperties);
        }

        public static VkResult vkGetDisplayPlaneSupportedDisplaysKHR(nint physicalDevice, uint planeIndex, uint* pDisplayCount, ulong* pDisplays)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            if (planeIndex != 0)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            Display display = DisplayOf(device);
            Span<ulong> displays = stackalloc ulong[1];
            displays[0] = display?.Handle ?? 0;
            return Enumerate<ulong>(display != null ? displays : ReadOnlySpan<ulong>.Empty, pDisplayCount, pDisplays);
        }

        public static VkResult vkGetDisplayModePropertiesKHR(nint physicalDevice, ulong display, uint* pPropertyCount, VkDisplayModePropertiesKHR* pProperties)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            Display target = Driver.Get<Display>(display);
            if (target == null || target.PhysicalDevice != device)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            Span<VkDisplayModePropertiesKHR> modes = stackalloc VkDisplayModePropertiesKHR[1];
            modes[0] = new VkDisplayModePropertiesKHR
            {
                displayMode = target.Mode.Handle,
                parameters = new VkDisplayModeParametersKHR { visibleRegion = ScreenMode(), refreshRate = (uint)(Driver.Screen?.RefreshMillihertz ?? 60_000) },
            };
            return Enumerate<VkDisplayModePropertiesKHR>(modes, pPropertyCount, pProperties);
        }

        /// <summary>Only the mode the display has: the host sets no other mode on request.</summary>
        public static VkResult vkCreateDisplayModeKHR(nint physicalDevice, ulong display, VkDisplayModeCreateInfoKHR* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pMode)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            Display target = Driver.Get<Display>(display);
            if (target == null || target.PhysicalDevice != device || pCreateInfo == null || pMode == null
                || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_DISPLAY_MODE_CREATE_INFO_KHR)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            VkExtent2D mode = ScreenMode();
            if (pCreateInfo->parameters.visibleRegion.width != mode.width || pCreateInfo->parameters.visibleRegion.height != mode.height)
                return VkResult.VK_ERROR_INITIALIZATION_FAILED;
            *pMode = target.Mode.Handle;
            return VkResult.VK_SUCCESS;
        }

        public static VkResult vkGetDisplayPlaneCapabilitiesKHR(nint physicalDevice, ulong mode, uint planeIndex, VkDisplayPlaneCapabilitiesKHR* pCapabilities)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            DisplayMode target = Driver.Get<DisplayMode>(mode);
            if (target == null || target.Display.PhysicalDevice != device || planeIndex != 0 || pCapabilities == null)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            VkExtent2D screen = ScreenMode();
            var largest = new VkExtent2D { width = MaxSurfaceExtent, height = MaxSurfaceExtent };
            *pCapabilities = new VkDisplayPlaneCapabilitiesKHR
            {
                supportedAlpha = (uint)VkDisplayPlaneAlphaFlagBitsKHR.VK_DISPLAY_PLANE_ALPHA_OPAQUE_BIT_KHR,
                minSrcExtent = new VkExtent2D { width = 1, height = 1 },
                maxSrcExtent = largest,
                minDstExtent = screen,
                maxDstExtent = screen,
            };
            return VkResult.VK_SUCCESS;
        }

        public static VkResult vkCreateDisplayPlaneSurfaceKHR(nint instance, VkDisplaySurfaceCreateInfoKHR* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pSurface)
        {
            try
            {
                Instance target = Driver?.Get<Instance>((ulong)instance);
                if (target == null || target.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (!target.Presentation)
                    return VkResult.VK_ERROR_EXTENSION_NOT_PRESENT;
                if (pCreateInfo == null || pSurface == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_DISPLAY_SURFACE_CREATE_INFO_KHR)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                DisplayMode mode = Driver.Get<DisplayMode>(pCreateInfo->displayMode);
                if (mode == null || mode.Instance != target || pCreateInfo->planeIndex != 0 || (uint)pCreateInfo->transform != IdentityTransform
                    || pCreateInfo->imageExtent.width == 0 || pCreateInfo->imageExtent.height == 0
                    || pCreateInfo->alphaMode is not (VkDisplayPlaneAlphaFlagBitsKHR.VK_DISPLAY_PLANE_ALPHA_OPAQUE_BIT_KHR or 0))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var surface = new Surface(target, mode.Display);
                Driver.Add(surface);
                *pSurface = surface.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        // ---- surfaces ----

        /// <summary>Ends the surface's lease: the console is shown again.</summary>
        public static void vkDestroySurfaceKHR(nint instance, ulong surface, VkAllocationCallbacks* pAllocator)
        {
            if (surface == 0)
                return;
            VulkanDriver driver = Driver;
            Surface target = driver?.Get<Surface>(surface);
            if (target == null || target.Instance != driver.Get<Instance>((ulong)instance))
            {
                driver?.UnknownDestroyed();
                return;
            }
            ReleasePort(target);
            driver.Remove(target);
        }

        internal static void ReleasePort(Surface surface)
        {
            IPresentationPort port;
            lock (surface.Instance.Lock)
            {
                port = surface.Port;
                surface.Port = null;
            }
            port?.Dispose();
        }

        private static Surface SurfaceOf(PhysicalDevice device, ulong handle)
        {
            Surface surface = Driver.Get<Surface>(handle);
            return surface != null && surface.Display.PhysicalDevice == device ? surface : null;
        }

        public static VkResult vkGetPhysicalDeviceSurfaceSupportKHR(nint physicalDevice, uint queueFamilyIndex, ulong surface, uint* pSupported)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            if (SurfaceOf(device, surface) == null || pSupported == null || queueFamilyIndex >= device.QueueFamilies.Length)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            *pSupported = (device.QueueFamilies[queueFamilyIndex].queueFlags & (uint)VkQueueFlagBits.VK_QUEUE_GRAPHICS_BIT) != 0 ? 1u : 0u;
            return VkResult.VK_SUCCESS;
        }

        public static VkResult vkGetPhysicalDeviceSurfaceCapabilitiesKHR(nint physicalDevice, ulong surface, VkSurfaceCapabilitiesKHR* pSurfaceCapabilities)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            Surface target = SurfaceOf(device, surface);
            if (target == null || pSurfaceCapabilities == null)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            if (target.Port?.IsLost == true)
                return VkResult.VK_ERROR_SURFACE_LOST_KHR;
            VkExtent2D current = target.Port is { } port ? new VkExtent2D { width = (uint)port.RequestedWidth, height = (uint)port.RequestedHeight } : ScreenMode();
            *pSurfaceCapabilities = new VkSurfaceCapabilitiesKHR
            {
                minImageCount = 2,
                maxImageCount = MaxSwapchainImages,
                currentExtent = current,
                minImageExtent = new VkExtent2D { width = 1, height = 1 },
                maxImageExtent = new VkExtent2D { width = MaxSurfaceExtent, height = MaxSurfaceExtent },
                maxImageArrayLayers = 1,
                supportedTransforms = IdentityTransform,
                currentTransform = VkSurfaceTransformFlagBitsKHR.VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR,
                supportedCompositeAlpha = OpaqueAlpha,
                supportedUsageFlags = SwapchainUsage,
            };
            return VkResult.VK_SUCCESS;
        }

        /// <summary>The formats the device draws into linear images of, asked once per physical device.</summary>
        private static VkSurfaceFormatKHR[] FormatsOf(PhysicalDevice device)
        {
            if (device.SurfaceFormats is { } known)
                return known;
            var formats = new List<VkSurfaceFormatKHR>();
            foreach (VkFormat format in SurfaceFormats)
            {
                VkFormatProperties properties;
                device.Adapter.GetFormatProperties(format, &properties);
                if ((properties.linearTilingFeatures & (uint)VkFormatFeatureFlagBits.VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) != 0)
                    formats.Add(new VkSurfaceFormatKHR { format = format, colorSpace = VkColorSpaceKHR.VK_COLOR_SPACE_SRGB_NONLINEAR_KHR });
            }
            return device.SurfaceFormats = formats.ToArray();
        }

        public static VkResult vkGetPhysicalDeviceSurfaceFormatsKHR(nint physicalDevice, ulong surface, uint* pSurfaceFormatCount, VkSurfaceFormatKHR* pSurfaceFormats)
        {
            try
            {
                PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
                if (device == null || device.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (SurfaceOf(device, surface) == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                return Enumerate<VkSurfaceFormatKHR>(FormatsOf(device), pSurfaceFormatCount, pSurfaceFormats);
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static VkResult vkGetPhysicalDeviceSurfacePresentModesKHR(nint physicalDevice, ulong surface, uint* pPresentModeCount, VkPresentModeKHR* pPresentModes)
        {
            PhysicalDevice device = Driver?.Get<PhysicalDevice>((ulong)physicalDevice);
            if (device == null || device.Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            if (SurfaceOf(device, surface) == null)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            Span<VkPresentModeKHR> modes = stackalloc VkPresentModeKHR[2] { VkPresentModeKHR.VK_PRESENT_MODE_FIFO_KHR, VkPresentModeKHR.VK_PRESENT_MODE_MAILBOX_KHR };
            return Enumerate<VkPresentModeKHR>(modes, pPresentModeCount, pPresentModes);
        }

        // ---- swapchains ----

        public static VkResult vkCreateSwapchainKHR(nint device, VkSwapchainCreateInfoKHR* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pSwapchain)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (!target.Swapchains)
                    return VkResult.VK_ERROR_EXTENSION_NOT_PRESENT;
                VkSwapchainCreateInfoKHR* info = pCreateInfo;
                if (info == null || pSwapchain == null || info->sType != VkStructureType.VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                Surface surface = SurfaceOf(target.PhysicalDevice, info->surface);
                VkFormat format = info->imageFormat;
                Swapchain old = info->oldSwapchain != 0 ? ChildOf<Swapchain>(target, info->oldSwapchain) : null;
                if (surface == null || (info->oldSwapchain != 0 && (old == null || old.Surface != surface))
                    || info->minImageCount == 0 || info->minImageCount > MaxSwapchainImages || info->imageArrayLayers != 1
                    || info->imageExtent.width == 0 || info->imageExtent.height == 0 || info->imageExtent.width > MaxSurfaceExtent || info->imageExtent.height > MaxSurfaceExtent
                    || info->imageUsage == 0 || (info->imageUsage & ~SwapchainUsage) != 0 || (uint)info->preTransform != IdentityTransform
                    || (uint)info->compositeAlpha != OpaqueAlpha
                    || info->presentMode is not (VkPresentModeKHR.VK_PRESENT_MODE_FIFO_KHR or VkPresentModeKHR.VK_PRESENT_MODE_MAILBOX_KHR)
                    || info->imageColorSpace != VkColorSpaceKHR.VK_COLOR_SPACE_SRGB_NONLINEAR_KHR
                    || Array.FindIndex(FormatsOf(target.PhysicalDevice), f => f.format == format) < 0)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;

                IPresentationPort port;
                lock (target.Instance.Lock)
                    port = surface.Port;
                if (port == null)
                {
                    IScreen screen = Driver.Screen;
                    if (screen == null || screen.Mode.Width <= 0)
                        return VkResult.VK_ERROR_SURFACE_LOST_KHR;
                    port = screen.TryAcquire();
                    if (port == null)
                        return VkResult.VK_ERROR_NATIVE_WINDOW_IN_USE_KHR;
                    lock (target.Instance.Lock)
                        surface.Port = port;
                }
                if (port.IsLost)
                    return VkResult.VK_ERROR_SURFACE_LOST_KHR;
                port.ApplyRequestedMode();
                if (old != null)
                    old.Retired = true;

                bool scanout = port.CanScanOut && Driver.BlobScanout;
                bool mailbox = info->presentMode == VkPresentModeKHR.VK_PRESENT_MODE_MAILBOX_KHR;
                var swapchain = new Swapchain(target, surface, port, info->imageExtent, info->imageFormat, scanout, mailbox);
                Driver.Add(swapchain);
                try
                {
                    CreateImages(target, swapchain, Math.Max(info->minImageCount, DefaultSwapchainImages), info->imageUsage);
                }
                catch
                {
                    DestroySwapchain(target, swapchain);
                    throw;
                }
                swapchain.Start();
                *pSwapchain = swapchain.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>
        /// Linear images, each with memory of its own bound at offset 0: host-visible memory, which Venus exports as a blob
        /// the scanout shows in place (device-local and host-visible preferred, so the GPU draws into VRAM); or, for
        /// copying, host-cached memory the CPU reads fast.
        /// </summary>
        private static void CreateImages(Device device, Swapchain swapchain, uint count, uint usage)
        {
            var images = new Image[count];
            var memories = new DeviceMemory[count];
            var fences = new Fence[count];
            var buffers = new ScanoutBuffer[count];
            var pixels = new nint[count];
            int rowPitch = 0;
            bool scanout = swapchain.Scanout;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var imageInfo = new VkImageCreateInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
                        imageType = VkImageType.VK_IMAGE_TYPE_2D,
                        format = swapchain.Format,
                        extent = new VkExtent3D { width = swapchain.Extent.width, height = swapchain.Extent.height, depth = 1 },
                        mipLevels = 1,
                        arrayLayers = 1,
                        samples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT,
                        tiling = VkImageTiling.VK_IMAGE_TILING_LINEAR,
                        usage = usage | (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
                        sharingMode = VkSharingMode.VK_SHARING_MODE_EXCLUSIVE,
                        initialLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED,
                    };
                    var image = new Image(device, imageInfo) { Owner = swapchain };
                    Driver.Add(image);
                    images[i] = image;
                    image.Backend = device.Backend.CreateImage(&imageInfo, image.Handle);

                    VkMemoryRequirements requirements;
                    device.Backend.GetImageMemoryRequirements(image.Backend, &requirements);
                    uint visible = (uint)VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT;
                    uint preferred = visible | (uint)(scanout ? VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT : VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
                    int type = MemoryType(device.PhysicalDevice, requirements.memoryTypeBits, preferred);
                    if (type < 0)
                        type = MemoryType(device.PhysicalDevice, requirements.memoryTypeBits, visible);
                    if (type < 0)
                        throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, "vulkan: no host-visible memory for a swapchain image");
                    var memory = new DeviceMemory(device, requirements.size, (uint)type, hostVisible: true) { Owner = swapchain };
                    Driver.Add(memory);
                    memories[i] = memory;
                    var allocate = new VkMemoryAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = requirements.size, memoryTypeIndex = (uint)type };
                    memory.Backend = device.Backend.AllocateMemory(&allocate, hostVisible: true, memory.Handle);
                    device.Backend.BindImageMemory(image.Backend, memory.Memory, 0);
                    image.Memory = memory;

                    var subresource = new VkImageSubresource { aspectMask = ColorAspect };
                    VkSubresourceLayout layout;
                    device.Backend.GetImageSubresourceLayout(image.Backend, &subresource, &layout);
                    if (layout.offset != 0 || layout.rowPitch > int.MaxValue || layout.rowPitch < swapchain.Extent.width * 4UL)
                        throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, "vulkan: a swapchain image's layout does not suit its scanout: offset "
                                                                                          + layout.offset + ", row pitch " + layout.rowPitch);
                    rowPitch = (int)layout.rowPitch;
                    if (scanout)
                    {
                        ulong resource = memory.Memory.ScanoutResource;
                        if (resource == 0)
                            throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, "vulkan: the backend cannot scan out a swapchain image");
                        buffers[i] = new ScanoutBuffer(resource, (int)swapchain.Extent.width, (int)swapchain.Extent.height, rowPitch, ScanoutFormat.B8G8R8X8);
                    }
                    else
                        pixels[i] = (nint)memory.Memory.Map();

                    var fence = new Fence(device) { Owner = swapchain };
                    Driver.Add(fence);
                    fences[i] = fence;
                    var fenceInfo = new VkFenceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
                    fence.Backend = device.Backend.CreateFence(&fenceInfo, fence.Handle);
                }
            }
            finally
            {
                swapchain.SetImages(images, memories, fences, buffers, pixels, rowPitch);
            }
        }

        private static int MemoryType(PhysicalDevice device, uint bits, uint wanted)
        {
            for (int i = 0; i < device.Memory.memoryTypeCount; i++)
            {
                if ((bits & (1u << i)) != 0 && (device.Memory.memoryTypes[i].propertyFlags & wanted) == wanted)
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Stops the presenter, puts the lease's own surface back on the scanout if this swapchain's image is shown there
        /// (its memory is about to go), and destroys the images, their memory and fences.
        /// </summary>
        internal static void DestroySwapchain(Device device, Swapchain swapchain)
        {
            swapchain.Close(PresenterStop);
            Console.WriteLine("vulkan: swapchain " + swapchain.Report());
            Surface surface = swapchain.Surface;
            if (surface.Showing == swapchain)
            {
                surface.Showing = null;
                IPresentationPort port = swapchain.Port;
                if (!port.IsLost && !device.Instance.IsLost)
                    port.Present(0, 0, port.Width, port.Height);
            }
            bool live = !device.Instance.IsLost;
            for (int i = 0; i < swapchain.Images.Length; i++)
            {
                DestroyOwned(device, swapchain.Images[i], live);
                DestroyOwned(device, swapchain.Memories[i], live);
                DestroyOwned(device, swapchain.Fences[i], live);
            }
            Driver.Remove(swapchain);
        }

        private static void DestroyOwned(Device device, DeviceChild child, bool live)
        {
            if (child == null)
                return;
            try
            {
                if (live && child.Backend != null)
                    device.Backend.Destroy(child.Backend);
            }
            catch (Exception e)
            {
                Ignored(nameof(vkDestroySwapchainKHR), e);
            }
            finally
            {
                Driver.Remove(child);
            }
        }

        public static void vkDestroySwapchainKHR(nint device, ulong swapchain, VkAllocationCallbacks* pAllocator)
        {
            if (swapchain == 0)
                return;
            Device target = Driver?.Get<Device>((ulong)device);
            Swapchain child = target != null ? ChildOf<Swapchain>(target, swapchain) : null;
            if (child == null)
            {
                Driver?.UnknownDestroyed();
                return;
            }
            DestroySwapchain(target, child);
        }

        public static VkResult vkGetSwapchainImagesKHR(nint device, ulong swapchain, uint* pSwapchainImageCount, ulong* pSwapchainImages)
        {
            Device target = DeviceOf(device);
            if (target == null)
                return VkResult.VK_ERROR_DEVICE_LOST;
            Swapchain child = ChildOf<Swapchain>(target, swapchain);
            if (child == null)
                return VkResult.VK_ERROR_VALIDATION_FAILED;
            Span<ulong> images = stackalloc ulong[child.Images.Length];
            for (int i = 0; i < images.Length; i++)
                images[i] = child.Images[i].Handle;
            return Enumerate<ulong>(images, pSwapchainImageCount, pSwapchainImages);
        }

        /// <summary>
        /// An image no longer queued or shown, so it is free now: the semaphore is marked signalled without touching the
        /// host (the wait on it is dropped from the batch that waits), the fence is signalled at once.
        /// </summary>
        public static VkResult vkAcquireNextImageKHR(nint device, ulong swapchain, ulong timeout, ulong semaphore, ulong fence, uint* pImageIndex)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                Swapchain child = ChildOf<Swapchain>(target, swapchain);
                Semaphore signal = semaphore != 0 ? ChildOf<Semaphore>(target, semaphore) : null;
                Fence done = fence != 0 ? ChildOf<Fence>(target, fence) : null;
                if (child == null || pImageIndex == null || (semaphore == 0 && fence == 0) || (semaphore != 0 && (signal == null || signal.State != SemaphoreState.Unsignaled))
                    || (fence != 0 && (done == null || done.Owner != null || done.Signal.IsPending)))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                VkResult result = child.Acquire(timeout, out uint index);
                if (result is not (VkResult.VK_SUCCESS or VkResult.VK_SUBOPTIMAL_KHR))
                    return result;
                if (signal != null)
                    signal.State = SemaphoreState.Acquired;
                done?.Signal.Signal();
                *pImageIndex = index;
                return result;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>
        /// Queues each image behind an empty batch on <paramref name="queue"/> that waits on the semaphores and signals the
        /// image's fence; the swapchain's presenter shows it once that fence is signalled, at the display's pace.
        /// </summary>
        public static VkResult vkQueuePresentKHR(nint queue, VkPresentInfoKHR* pPresentInfo)
        {
            try
            {
                Queue target = Driver?.Get<Queue>((ulong)queue);
                if (target == null || target.Instance.IsLost)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                Device device = target.Device;
                VkPresentInfoKHR* info = pPresentInfo;
                if (info == null || info->sType != VkStructureType.VK_STRUCTURE_TYPE_PRESENT_INFO_KHR || info->swapchainCount == 0 || info->pSwapchains == null
                    || info->pImageIndices == null || (info->waitSemaphoreCount != 0 && info->pWaitSemaphores == null))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                if (!TryPresentIds(info, out ulong* presentIds) || (presentIds != null && !device.PresentIds)
                    || !TryPresentRegions(info, out VkPresentRegionKHR* regions) || (regions != null && !device.IncrementalPresent))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                for (uint i = 0; i < info->swapchainCount; i++)
                {
                    Swapchain swapchain = ChildOf<Swapchain>(device, info->pSwapchains[i]);
                    if (swapchain == null || !swapchain.IsAcquired(info->pImageIndices[i]) || (presentIds != null && !swapchain.AcceptsPresentId(presentIds[i])))
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                }
                Span<uint> stages = stackalloc uint[(int)Math.Min(info->waitSemaphoreCount, 64)];
                if (info->waitSemaphoreCount > stages.Length)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                stages.Fill((uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_ALL_COMMANDS_BIT);
                VkResult overall = VkResult.VK_SUCCESS;
                for (uint i = 0; i < info->swapchainCount; i++)
                {
                    Swapchain swapchain = ChildOf<Swapchain>(device, info->pSwapchains[i]);
                    uint index = info->pImageIndices[i];
                    VkResult result = swapchain.Status();
                    if (result >= 0)
                    {
                        uint waits = i == 0 ? info->waitSemaphoreCount : 0;
                        fixed (uint* pStages = stages)
                            result = SubmitPresent(target, swapchain.Fences[index], waits, info->pWaitSemaphores, pStages);
                    }
                    if (result >= 0)
                    {
                        swapchain.Queue(index, presentIds != null ? presentIds[i] : 0, regions != null ? Damage(swapchain, &regions[i]) : null);
                        result = swapchain.Status();
                    }
                    else
                        swapchain.Release(index);
                    if (info->pResults != null)
                        info->pResults[i] = result;
                    if (overall >= 0 && (result < 0 || result == VkResult.VK_SUBOPTIMAL_KHR))
                        overall = result;
                }
                return overall;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>A VkPresentIdKHR's ids, one per swapchain (null: the present carries none, or its ids are all 0); false when its count differs from the present's.</summary>
        private static bool TryPresentIds(VkPresentInfoKHR* info, out ulong* presentIds)
        {
            presentIds = null;
            for (var next = (VkBaseStructure*)info->pNext; next != null; next = (VkBaseStructure*)next->pNext)
            {
                if (next->sType != VkStructureType.VK_STRUCTURE_TYPE_PRESENT_ID_KHR)
                    continue;
                var ids = (VkPresentIdKHR*)next;
                if (ids->swapchainCount != info->swapchainCount)
                    return false;
                presentIds = ids->pPresentIds;
            }
            return true;
        }

        /// <summary>A VkPresentRegionsKHR's regions, one per swapchain (null: none); false when its count differs from the present's.</summary>
        private static bool TryPresentRegions(VkPresentInfoKHR* info, out VkPresentRegionKHR* regions)
        {
            regions = null;
            for (var next = (VkBaseStructure*)info->pNext; next != null; next = (VkBaseStructure*)next->pNext)
            {
                if (next->sType != VkStructureType.VK_STRUCTURE_TYPE_PRESENT_REGIONS_KHR)
                    continue;
                var present = (VkPresentRegionsKHR*)next;
                if (present->swapchainCount != info->swapchainCount)
                    return false;
                regions = present->pRegions;
            }
            return true;
        }

        /// <summary>
        /// The rectangle bounding a region's, clipped to the swapchain's images; null (the whole image) for a region of no
        /// rectangles, as the specification has it. A rectangle's layer is ignored: swapchain images have one.
        /// </summary>
        private static PresentDamage? Damage(Swapchain swapchain, VkPresentRegionKHR* region)
        {
            if (region->rectangleCount == 0 || region->pRectangles == null)
                return null;
            int width = (int)swapchain.Extent.width, height = (int)swapchain.Extent.height;
            var damage = new PresentDamage(0, 0, 0, 0);
            for (uint i = 0; i < region->rectangleCount; i++)
            {
                VkRectLayerKHR rectangle = region->pRectangles[i];
                int left = Math.Clamp(rectangle.offset.x, 0, width), top = Math.Clamp(rectangle.offset.y, 0, height);
                int right = (int)Math.Clamp((long)rectangle.offset.x + rectangle.extent.width, left, width);
                int bottom = (int)Math.Clamp((long)rectangle.offset.y + rectangle.extent.height, top, height);
                damage = damage.Union(new PresentDamage(left, top, right - left, bottom - top));
            }
            return damage;
        }

        /// <summary>
        /// VK_KHR_present_wait: waits until the swapchain showed a present labelled at least <paramref name="presentId"/>
        /// (GPU-Perf-Plan.md F3). "Shown" is when the device took the frame: virtio-gpu has no vertical blank.
        /// </summary>
        public static VkResult vkWaitForPresentKHR(nint device, ulong swapchain, ulong presentId, ulong timeout)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                Swapchain child = ChildOf<Swapchain>(target, swapchain);
                if (child == null || !target.PresentWait)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                return child.WaitForPresent(presentId, timeout);
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        /// <summary>An empty batch that consumes the present's semaphores in the host and signals the image's fence once its rendering is done.</summary>
        private static VkResult SubmitPresent(Queue queue, Fence fence, uint waitCount, ulong* waits, uint* stages)
        {
            Device device = queue.Device;
            Grow(ref queue.Batches, 1);
            Grow(ref queue.Waits, (int)waitCount);
            Grow(ref queue.WaitStages, (int)waitCount);
            Grow(ref queue.Touched, (int)waitCount);
            Grow(ref queue.Before, (int)waitCount);
            var batch = new SubmissionBuilder(queue);
            VkResult result = batch.Add(device, waitCount, waits, stages, 0, null, 0, null);
            if (result != VkResult.VK_SUCCESS)
            {
                batch.Undo();
                return result;
            }
            try
            {
                ulong handle = fence.Handle;
                device.Backend.ResetFences(new ReadOnlySpan<ulong>(&handle, 1));
                queue.Backend.Submit(batch.Submission, fence.Signal);
            }
            finally
            {
                batch.Clear();
            }
            return VkResult.VK_SUCCESS;
        }
    }
}

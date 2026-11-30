using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>How a scene leaves the image it drew: its layout, and the stage and access of the last write.</summary>
internal readonly record struct ImageWrite(VkImageLayout Layout, VkPipelineStageFlags2 Stage, VkAccessFlags2 Access)
{
    public static readonly ImageWrite ColourAttachment = new(VkImageLayout.ColorAttachmentOptimal, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
    public static readonly ImageWrite Transfer = new(VkImageLayout.TransferDstOptimal, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite);
}

/// <summary>
/// What a sample shows: each frame recorded into a B8G8R8A8 image of any size (a swapchain's or an off-screen one), and
/// a check of a frame read back. Advancing, recording and checking run on the app's thread; the first two allocate nothing.
/// </summary>
internal interface IScene : IDisposable
{
    /// <summary>Sets the scene to frame <paramref name="frame"/>, <paramref name="seconds"/> into the run.</summary>
    void Advance(long frame, double seconds);

    /// <summary>Records the frame into <paramref name="image"/>, from UNDEFINED, leaving it as <see cref="Written"/> says.</summary>
    void Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkExtent2D extent);

    ImageWrite Written { get; }

    /// <summary>Checks the frame last recorded, read back (one word per pixel, <paramref name="width"/> per row); returns the failures, each described on the console.</summary>
    int Check(ReadOnlySpan<uint> pixels, int width, int height);

    /// <summary>What a passed check showed, for the console.</summary>
    string Checked { get; }

    /// <summary>
    /// A rectangle every pixel that differs between any two of the scene's frames lies in, for VK_KHR_incremental_present
    /// (GPU-Perf-Plan.md F4); null when it may change anywhere.
    /// </summary>
    VkRect2D? Changing(VkExtent2D extent) => null;
}

/// <summary>
/// Barriers with synchronization2, as Vortice's own samples write them; on a device without it (<see cref="Gpu.Vulkan13"/>),
/// as Vulkan 1.1's, the stages and accesses widened to the ones 1.1 has.
/// </summary>
internal static unsafe class Barriers
{
    public static void Image(Gpu gpu, VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to,
        VkPipelineStageFlags2 sourceStage, VkAccessFlags2 sourceAccess, VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destinationAccess,
        VkImageAspectFlags aspect = VkImageAspectFlags.Color, int layers = 1)
    {
        if (!gpu.Vulkan13)
        {
            var old = new VkImageMemoryBarrier
            {
                srcAccessMask = Access(sourceAccess),
                dstAccessMask = Access(destinationAccess),
                oldLayout = from,
                newLayout = to,
                srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                image = image,
                subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, (uint)layers),
            };
            gpu.Api.vkCmdPipelineBarrier(commands, Stage(sourceStage, VkPipelineStageFlags.TopOfPipe), Stage(destinationStage, VkPipelineStageFlags.BottomOfPipe),
                0, 0, null, 0, null, 1, &old);
            return;
        }
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = sourceStage,
            srcAccessMask = sourceAccess,
            dstStageMask = destinationStage,
            dstAccessMask = destinationAccess,
            oldLayout = from,
            newLayout = to,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, (uint)layers),
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        gpu.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    /// <summary>A global memory dependency.</summary>
    public static void Memory(Gpu gpu, VkCommandBuffer commands, VkPipelineStageFlags2 sourceStage, VkAccessFlags2 sourceAccess,
        VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destinationAccess)
    {
        if (!gpu.Vulkan13)
        {
            var old = new VkMemoryBarrier { srcAccessMask = Access(sourceAccess), dstAccessMask = Access(destinationAccess) };
            gpu.Api.vkCmdPipelineBarrier(commands, Stage(sourceStage, VkPipelineStageFlags.TopOfPipe), Stage(destinationStage, VkPipelineStageFlags.BottomOfPipe),
                0, 1, &old, 0, null, 0, null);
            return;
        }
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = sourceStage,
            srcAccessMask = sourceAccess,
            dstStageMask = destinationStage,
            dstAccessMask = destinationAccess,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        gpu.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    /// <summary>The 1.1 stages: the lower 32 bits are 1.1's own; the copy stages are its transfer; none is <paramref name="none"/>, as 1.1 has no empty mask.</summary>
    private static VkPipelineStageFlags Stage(VkPipelineStageFlags2 stage, VkPipelineStageFlags none)
    {
        const VkPipelineStageFlags2 Transfers = VkPipelineStageFlags2.Copy | VkPipelineStageFlags2.Resolve | VkPipelineStageFlags2.Blit | VkPipelineStageFlags2.Clear;
        var old = (VkPipelineStageFlags)(uint)(ulong)stage;
        if ((stage & Transfers) != 0)
            old |= VkPipelineStageFlags.Transfer;
        if (((ulong)stage >> 32 & ~((ulong)Transfers >> 32)) != 0)
            old |= VkPipelineStageFlags.AllCommands;
        return old == 0 ? none : old;
    }

    private static VkAccessFlags Access(VkAccessFlags2 access)
    {
        var old = (VkAccessFlags)(uint)(ulong)access;
        if ((access & (VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ShaderStorageRead)) != 0)
            old |= VkAccessFlags.ShaderRead;
        if ((access & VkAccessFlags2.ShaderStorageWrite) != 0)
            old |= VkAccessFlags.ShaderWrite;
        const VkAccessFlags2 Shader = VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite;
        if (((ulong)access >> 32 & ~((ulong)Shader >> 32)) != 0)
            old |= VkAccessFlags.MemoryRead | VkAccessFlags.MemoryWrite;
        return old;
    }

    /// <summary>
    /// Moves an image a scene wrote (<paramref name="written"/>) to TRANSFER_SRC_OPTIMAL and copies it into
    /// <paramref name="buffer"/>, made visible to the host.
    /// </summary>
    public static void ReadBack(Gpu gpu, VkCommandBuffer commands, VkImage image, ImageWrite written, VkExtent2D extent, GpuBuffer buffer)
    {
        Image(gpu, commands, image, written.Layout, VkImageLayout.TransferSrcOptimal, written.Stage, written.Access, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(extent.width, extent.height, 1),
        };
        gpu.Api.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.TransferSrcOptimal, buffer.Buffer, 1, &region);
        Memory(gpu, commands, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead);
    }
}

/// <summary>An image a scene is drawn into off the screen, and a host-visible buffer it is read back into.</summary>
internal sealed class OffscreenTarget : IDisposable
{
    private readonly Gpu _gpu;
    private readonly GpuImage _image;

    public OffscreenTarget(Gpu gpu, VkExtent2D extent, VkFormat format)
    {
        _gpu = gpu;
        _image = new GpuImage(gpu, extent, format, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color);
        Pixels = gpu.CreateBuffer(extent.width * extent.height * 4, hostVisible: true);
    }

    public VkExtent2D Extent => _image.Extent;
    public GpuBuffer Pixels { get; }

    /// <summary>Records a frame; with <paramref name="readBack"/>, copies it into <see cref="Pixels"/> too.</summary>
    /// <remarks>The copy into host-cached memory costs the GPU about 12 ms per 1280×800 frame (RX 9070 XT, also without
    /// Venus), so only a frame that is looked at is read back.</remarks>
    public void Record(VkCommandBuffer commands, IScene scene, bool readBack)
    {
        scene.Record(commands, _image.Image, _image.View, Extent);
        if (readBack)
            Barriers.ReadBack(_gpu, commands, _image.Image, scene.Written, Extent, Pixels);
    }

    public void Dispose()
    {
        Pixels.Dispose();
        _image.Dispose();
    }
}

/// <summary>
/// A scene on a surface: VK_KHR_display's one display (a plane surface on its mode) or a window's, and a FIFO (or MAILBOX)
/// swapchain, as plain Vulkan through Vortice.Vulkan. Two frames in flight, each with its command buffer, fence and acquire
/// semaphore; a render-done semaphore per image. Recreates the swapchain when it is suboptimal or out of date (the window
/// was resized). A window's surface leaves the extent to the swapchain: then it is <see cref="RequestedExtent"/>.
/// </summary>
internal sealed unsafe class ScreenPresenter : IDisposable
{
    private const int FramesInFlight = 2;

    private readonly Gpu _gpu;
    private readonly VkSurfaceKHR _surface;
    private readonly VkCommandPool _pool;
    private readonly VkCommandBuffer[] _commands = new VkCommandBuffer[FramesInFlight];
    private readonly VkFence[] _inFlight = new VkFence[FramesInFlight];
    private readonly VkSemaphore[] _acquired = new VkSemaphore[FramesInFlight];
    private VkSemaphore[] _rendered = [];
    private VkSwapchainKHR _swapchain;
    private VkImage[] _images = [];
    private VkImageView[] _views = [];
    private readonly VkPresentModeKHR _mode;
    private readonly bool _translucent;
    private readonly Timestamps _timestamps;
    private int _frame;
    /// <summary>The last present's id on this swapchain (VK_KHR_present_id), 0 before the first.</summary>
    private ulong _lastPresentId;

    private ScreenPresenter(Gpu gpu, VkFormat format, VkSurfaceKHR surface, VkPresentModeKHR mode, VkExtent2D requested, bool translucent)
    {
        _gpu = gpu;
        Format = format;
        _mode = mode;
        _translucent = translucent;
        _surface = surface;
        RequestedExtent = requested;
        var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = gpu.QueueFamily };
        VkCommandPool pool;
        Gpu.Check(gpu.Api.vkCreateCommandPool(&poolInfo, null, &pool), "vkCreateCommandPool");
        _pool = pool;
        for (int i = 0; i < FramesInFlight; i++)
        {
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
            VkCommandBuffer buffer;
            Gpu.Check(gpu.Api.vkAllocateCommandBuffers(&allocate, &buffer), "vkAllocateCommandBuffers");
            _commands[i] = buffer;
            var fenceInfo = new VkFenceCreateInfo { flags = VkFenceCreateFlags.Signaled };
            VkFence fence;
            Gpu.Check(gpu.Api.vkCreateFence(&fenceInfo, null, &fence), "vkCreateFence");
            _inFlight[i] = fence;
            _acquired[i] = Semaphore();
        }
        _timestamps = Timestamps.TryCreate(gpu, FramesInFlight, 2);
        CreateSwapchain(VkSwapchainKHR.Null);
    }

    /// <summary>The instance and device extensions a presenter needs.</summary>
    public static readonly string[] InstanceExtensions = ["VK_KHR_surface", "VK_KHR_display"];
    public static readonly string[] DeviceExtensions = ["VK_KHR_swapchain", "VK_KHR_present_id", "VK_KHR_present_wait", "VK_KHR_incremental_present"];

    /// <summary>Presents say what changed (<see cref="IScene.Changing"/>), where the device has VK_KHR_incremental_present.</summary>
    public bool Damage { get; set; }

    /// <summary>
    /// Each frame waits until the one before it is shown, then renders (VK_KHR_present_wait, where the device has it): a
    /// continuous app sees its frames about a refresh after drawing them rather than two (GPU-Perf-Plan.md F3).
    /// </summary>
    public bool Paced { get; set; }

    public VkExtent2D Extent { get; private set; }
    public VkFormat Format { get; }
    public int ImageCount => _images.Length;

    /// <summary>The extent for a surface that leaves it to the swapchain (a window's size); a display's surface has its own.</summary>
    public VkExtent2D RequestedExtent { get; set; }

    /// <summary>The compositor blends the frames' alpha (premultiplied) with what is behind the window: asked for, and the surface supports it.</summary>
    public bool Translucent { get; private set; }

    /// <summary>The first display's surface and a swapchain on it; null, with the reason, when there is no screen to present to.</summary>
    public static ScreenPresenter TryCreate(Gpu gpu, VkFormat format, bool mailbox, out string reason)
    {
        VkSurfaceKHR surface = CreateDisplaySurface(gpu, out reason);
        return surface == VkSurfaceKHR.Null ? null : TryCreate(gpu, surface, format, mailbox, default, out reason);
    }

    /// <summary>
    /// A swapchain on <paramref name="surface"/>, which the presenter then owns; null, with the reason, when the surface is
    /// in use or the queue cannot present to it (the surface is destroyed then). <paramref name="translucent"/>: blend
    /// with what is behind, where the surface can (a window's frame with its shadow).
    /// </summary>
    public static ScreenPresenter TryCreate(Gpu gpu, VkSurfaceKHR surface, VkFormat format, bool mailbox, VkExtent2D requested, out string reason, bool translucent = false)
    {
        VkBool32 supported;
        gpu.InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(gpu.PhysicalDevice, gpu.QueueFamily, surface, &supported);
        try
        {
            if (!supported)
            {
                gpu.InstanceApi.vkDestroySurfaceKHR(surface, null);
                reason = "the queue cannot present to the surface";
                return null;
            }
            VkPresentModeKHR mode = mailbox && Supports(gpu, surface, VkPresentModeKHR.Mailbox) ? VkPresentModeKHR.Mailbox : VkPresentModeKHR.Fifo;
            reason = null;
            return new ScreenPresenter(gpu, format, surface, mode, requested, translucent);
        }
        catch (VulkanFailure e) when (e.Result == VkResult.ErrorNativeWindowInUseKHR)
        {
            gpu.InstanceApi.vkDestroySurfaceKHR(surface, null);
            reason = "the screen is in use by another app";
            return null;
        }
        catch
        {
            gpu.InstanceApi.vkDestroySurfaceKHR(surface, null);
            throw;
        }
    }

    private static bool Supports(Gpu gpu, VkSurfaceKHR surface, VkPresentModeKHR wanted)
    {
        uint count = 0;
        gpu.InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(gpu.PhysicalDevice, surface, &count, null);
        VkPresentModeKHR* modes = stackalloc VkPresentModeKHR[(int)Math.Min(count, 16)];
        count = Math.Min(count, 16);
        gpu.InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(gpu.PhysicalDevice, surface, &count, modes);
        for (int i = 0; i < count; i++)
        {
            if (modes[i] == wanted)
                return true;
        }
        return false;
    }

    /// <summary>A plane surface on the first display's first mode (VK_KHR_display); null, with the reason, when there is no display.</summary>
    public static VkSurfaceKHR CreateDisplaySurface(Gpu gpu, out string reason)
    {
        if (Array.IndexOf(gpu.InstanceExtensions, "VK_KHR_display") < 0)
        {
            reason = "no VK_KHR_display";
            return VkSurfaceKHR.Null;
        }
        uint count = 0;
        Gpu.Check(gpu.InstanceApi.vkGetPhysicalDeviceDisplayPropertiesKHR(gpu.PhysicalDevice, &count, null), "vkGetPhysicalDeviceDisplayPropertiesKHR");
        if (count == 0)
        {
            reason = "no display (no GPU scanout)";
            return VkSurfaceKHR.Null;
        }
        VkDisplayPropertiesKHR display;
        count = 1;
        gpu.InstanceApi.vkGetPhysicalDeviceDisplayPropertiesKHR(gpu.PhysicalDevice, &count, &display);
        VkDisplayModePropertiesKHR mode;
        count = 1;
        Gpu.Check(gpu.InstanceApi.vkGetDisplayModePropertiesKHR(gpu.PhysicalDevice, display.display, &count, &mode), "vkGetDisplayModePropertiesKHR");
        var info = new VkDisplaySurfaceCreateInfoKHR
        {
            displayMode = mode.displayMode,
            planeIndex = 0,
            transform = VkSurfaceTransformFlagsKHR.Identity,
            alphaMode = VkDisplayPlaneAlphaFlagsKHR.Opaque,
            imageExtent = mode.parameters.visibleRegion,
        };
        VkSurfaceKHR surface;
        Gpu.Check(gpu.InstanceApi.vkCreateDisplayPlaneSurfaceKHR(&info, null, &surface), "vkCreateDisplayPlaneSurfaceKHR");
        reason = null;
        return surface;
    }

    /// <summary>
    /// The requested extent (a window's size, from its platform) within the surface's limits; with none, the surface's own.
    /// Android reports a turned surface's new size only once a frame came at the old one, but takes any extent and scales
    /// it; elsewhere a sized surface's limits are its size.
    /// </summary>
    private VkExtent2D ExtentFor(in VkSurfaceCapabilitiesKHR capabilities)
    {
        if (capabilities.currentExtent.width != uint.MaxValue && (RequestedExtent.width == 0 || RequestedExtent.height == 0))
            return capabilities.currentExtent;
        return new VkExtent2D(
            Math.Clamp(RequestedExtent.width, capabilities.minImageExtent.width, capabilities.maxImageExtent.width),
            Math.Clamp(RequestedExtent.height, capabilities.minImageExtent.height, capabilities.maxImageExtent.height));
    }

    private VkSemaphore Semaphore()
    {
        var info = new VkSemaphoreCreateInfo();
        VkSemaphore semaphore;
        Gpu.Check(_gpu.Api.vkCreateSemaphore(&info, null, &semaphore), "vkCreateSemaphore");
        return semaphore;
    }

    /// <summary>Opaque where the surface has it; Android's often offer only INHERIT (the window's own opacity).</summary>
    private static VkCompositeAlphaFlagsKHR OpaqueAlpha(VkCompositeAlphaFlagsKHR supported)
        => (supported & VkCompositeAlphaFlagsKHR.Opaque) != 0 ? VkCompositeAlphaFlagsKHR.Opaque : VkCompositeAlphaFlagsKHR.Inherit;

    /// <summary>
    /// A swapchain at the surface's extent, replacing <paramref name="old"/>. A zero extent (a minimised window) makes none:
    /// <see cref="Present"/> draws nothing until the surface has a size again.
    /// </summary>
    private void CreateSwapchain(VkSwapchainKHR old)
    {
        _lastPresentId = 0;                             // ids count per swapchain
        VkSurfaceCapabilitiesKHR capabilities;
        Gpu.Check(_gpu.InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(_gpu.PhysicalDevice, _surface, &capabilities), "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        VkExtent2D extent = ExtentFor(capabilities);
        Translucent = _translucent && (capabilities.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.PreMultiplied) != 0;
        if (extent.width == 0 || extent.height == 0)
        {
            DestroySwapchain(old);
            (_swapchain, _images, _views, _rendered) = (VkSwapchainKHR.Null, [], [], []);
            Extent = extent;
            return;
        }
        // maxImageCount 0 is no limit.
        uint imageCount = Math.Max(capabilities.minImageCount, capabilities.maxImageCount == 0 ? 3 : Math.Min(3, capabilities.maxImageCount));
        var info = new VkSwapchainCreateInfoKHR
        {
            surface = _surface,
            minImageCount = imageCount,
            imageFormat = Format,
            imageColorSpace = VkColorSpaceKHR.SrgbNonLinear,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst,
            imageSharingMode = VkSharingMode.Exclusive,
            preTransform = VkSurfaceTransformFlagsKHR.Identity,
            compositeAlpha = Translucent ? VkCompositeAlphaFlagsKHR.PreMultiplied : OpaqueAlpha(capabilities.supportedCompositeAlpha),
            presentMode = _mode,
            clipped = true,
            oldSwapchain = old,
        };
        VkSwapchainKHR swapchain;
        Gpu.Check(_gpu.Api.vkCreateSwapchainKHR(&info, null, &swapchain), "vkCreateSwapchainKHR");
        DestroySwapchain(old);
        _swapchain = swapchain;
        Extent = extent;
        uint count = 0;
        Gpu.Check(_gpu.Api.vkGetSwapchainImagesKHR(swapchain, &count, null), "vkGetSwapchainImagesKHR");
        _images = new VkImage[count];
        fixed (VkImage* images = _images)
            Gpu.Check(_gpu.Api.vkGetSwapchainImagesKHR(swapchain, &count, images), "vkGetSwapchainImagesKHR");
        _views = new VkImageView[count];
        _rendered = new VkSemaphore[count];
        for (int i = 0; i < count; i++)
        {
            var viewInfo = new VkImageViewCreateInfo
            {
                image = _images[i],
                viewType = VkImageViewType.Image2D,
                format = Format,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            VkImageView view;
            Gpu.Check(_gpu.Api.vkCreateImageView(&viewInfo, null, &view), "vkCreateImageView");
            _views[i] = view;
            _rendered[i] = Semaphore();
        }
    }

    /// <summary>
    /// Whether the surface's size (or the requested one) differs from the swapchain's: the mode changed while nothing was
    /// presented, or the window was resized. Recreates the swapchain if so.
    /// </summary>
    public bool SurfaceChanged()
    {
        if (!ExtentChanged())
            return false;
        CreateSwapchain(_swapchain);
        return true;
    }

    private bool ExtentChanged()
    {
        VkSurfaceCapabilitiesKHR capabilities;
        Gpu.Check(_gpu.InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(_gpu.PhysicalDevice, _surface, &capabilities), "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        VkExtent2D extent = ExtentFor(capabilities);
        return extent.width != Extent.width || extent.height != Extent.height;
    }

    private void DestroySwapchain(VkSwapchainKHR swapchain)
    {
        if (swapchain == VkSwapchainKHR.Null)
            return;
        Gpu.Check(_gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
        foreach (VkImageView view in _views)
            _gpu.Api.vkDestroyImageView(view, null);
        foreach (VkSemaphore semaphore in _rendered)
            _gpu.Api.vkDestroySemaphore(semaphore, null);
        _gpu.Api.vkDestroySwapchainKHR(swapchain, null);
    }

    /// <summary>
    /// What a frame cost the app's thread: waiting for an image, then recording, submitting and the present call, in
    /// milliseconds; and <see cref="GpuTime"/>, the GPU's time for the frame that last used this one's slot (NaN when not read).
    /// </summary>
    /// <remarks>Not <see cref="Drawn"/> when the swapchain was out of date: it was recreated instead.</remarks>
    public readonly record struct FrameTimes(long AcquiredAt, double Acquire, double Record, double Submit, double Present, bool Recreated, bool Drawn = true,
        double GpuTime = double.NaN);

    /// <summary>
    /// Draws one frame of <paramref name="scene"/> and presents it; with <paramref name="readBack"/>, also copies the
    /// image into it and waits for that. Recreates the swapchain when the screen asks for another size, which waits for
    /// the device first, so a scene may replace what its frames use when it sees a new extent.
    /// </summary>
    public FrameTimes Present(IScene scene, GpuBuffer readBack = null)
    {
        if (_swapchain == VkSwapchainKHR.Null)
        {
            CreateSwapchain(VkSwapchainKHR.Null);
            return new FrameTimes(System.Diagnostics.Stopwatch.GetTimestamp(), 0, 0, 0, 0, Recreated: _swapchain != VkSwapchainKHR.Null, Drawn: false);
        }
        int slot = _frame++ % FramesInFlight;
        VkFence inFlight = _inFlight[slot];
        Gpu.Check(_gpu.Api.vkWaitForFences(1, &inFlight, true, ulong.MaxValue), "vkWaitForFences");
        double gpuTime = ReadGpuTime(slot);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (Paced && _gpu.PresentWait && _lastPresentId != 0)
        {
            VkResult shown = _gpu.Api.vkWaitForPresentKHR(_swapchain, _lastPresentId, ulong.MaxValue);
            if (shown is not (VkResult.Success or VkResult.SuboptimalKHR or VkResult.ErrorOutOfDateKHR))
                Gpu.Check(shown, "vkWaitForPresentKHR");
        }
        uint index;
        VkResult acquired = _gpu.Api.vkAcquireNextImageKHR(_swapchain, ulong.MaxValue, _acquired[slot], VkFence.Null, &index);
        long acquiredAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (acquired == VkResult.ErrorOutOfDateKHR)
        {
            CreateSwapchain(_swapchain);
            return new FrameTimes(acquiredAt, 0, 0, 0, 0, Recreated: true, Drawn: false);
        }
        if (acquired != VkResult.SuboptimalKHR)
            Gpu.Check(acquired, "vkAcquireNextImageKHR");
        Gpu.Check(_gpu.Api.vkResetFences(1, &inFlight), "vkResetFences");

        VkCommandBuffer commands = _commands[slot];
        Gpu.Check(_gpu.Api.vkResetCommandBuffer(commands, 0), "vkResetCommandBuffer");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Gpu.Check(_gpu.Api.vkBeginCommandBuffer(commands, &begin), "vkBeginCommandBuffer");
        _timestamps?.Begin(commands, slot);
        _timestamps?.Write(commands, slot, 0, VkPipelineStageFlags.TopOfPipe);
        VkImage image = _images[index];
        scene.Record(commands, image, _views[index], Extent);
        ImageWrite written = scene.Written;
        if (readBack != null)
        {
            Barriers.ReadBack(_gpu, commands, image, written, Extent, readBack);
            written = new ImageWrite(VkImageLayout.TransferSrcOptimal, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
        }
        Barriers.Image(_gpu, commands, image, written.Layout, VkImageLayout.PresentSrcKHR, written.Stage, written.Access, VkPipelineStageFlags2.BottomOfPipe, VkAccessFlags2.None);
        _timestamps?.Write(commands, slot, 1, VkPipelineStageFlags.BottomOfPipe);
        Gpu.Check(_gpu.Api.vkEndCommandBuffer(commands), "vkEndCommandBuffer");
        long recorded = System.Diagnostics.Stopwatch.GetTimestamp();

        VkSemaphore wait = _acquired[slot], signal = _rendered[index];
        // Scenes write the image by drawing or by a copy: their first access waits for the image either way.
        VkPipelineStageFlags stage = VkPipelineStageFlags.AllCommands;
        var submit = new VkSubmitInfo
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &wait,
            pWaitDstStageMask = &stage,
            commandBufferCount = 1,
            pCommandBuffers = &commands,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &signal,
        };
        Gpu.Check(_gpu.Api.vkQueueSubmit(_gpu.Queue, 1, &submit, inFlight), "vkQueueSubmit");
        long submitted = System.Diagnostics.Stopwatch.GetTimestamp();
        VkSwapchainKHR swapchain = _swapchain;
        ulong presentId = _lastPresentId + 1;
        VkRect2D? changing = Damage && _gpu.IncrementalPresent ? scene.Changing(Extent) : null;
        var rectangle = new VkRectLayerKHR { offset = changing?.offset ?? default, extent = changing?.extent ?? default };
        var region = new VkPresentRegionKHR { rectangleCount = 1, pRectangles = &rectangle };
        var regions = new VkPresentRegionsKHR { swapchainCount = 1, pRegions = &region };
        var ids = new VkPresentIdKHR { pNext = changing != null ? &regions : null, swapchainCount = 1, pPresentIds = &presentId };
        var present = new VkPresentInfoKHR
        {
            pNext = _gpu.PresentWait ? &ids : changing != null ? &regions : null,
            waitSemaphoreCount = 1,
            pWaitSemaphores = &signal,
            swapchainCount = 1,
            pSwapchains = &swapchain,
            pImageIndices = &index,
        };
        VkResult presented = _gpu.Api.vkQueuePresentKHR(_gpu.Queue, &present);
        if (_gpu.PresentWait && presented is VkResult.Success or VkResult.SuboptimalKHR)
            _lastPresentId = presentId;
        long done = System.Diagnostics.Stopwatch.GetTimestamp();
        static double Milliseconds(long from, long to) => (to - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (readBack != null)
            Gpu.Check(_gpu.Api.vkWaitForFences(1, &inFlight, true, ulong.MaxValue), "vkWaitForFences");
        // Suboptimal alone is also Android's word that the compositor rotates the frames (preTransform is identity): a new
        // swapchain would be as suboptimal, so only a new extent makes one.
        bool suboptimal = acquired == VkResult.SuboptimalKHR || presented == VkResult.SuboptimalKHR;
        bool recreate = presented == VkResult.ErrorOutOfDateKHR || (suboptimal && ExtentChanged());
        if (!recreate && presented != VkResult.SuboptimalKHR)
            Gpu.Check(presented, "vkQueuePresentKHR");
        if (recreate)
            CreateSwapchain(_swapchain);
        return new FrameTimes(acquiredAt, Milliseconds(start, acquiredAt), Milliseconds(acquiredAt, recorded), Milliseconds(recorded, submitted), Milliseconds(submitted, done), recreate,
            GpuTime: gpuTime);
    }

    /// <summary>The GPU's time for the frame that last used <paramref name="slot"/>, once its fence was waited for; NaN without timestamps.</summary>
    private double ReadGpuTime(int slot)
    {
        Span<ulong> ticks = stackalloc ulong[2];
        return _timestamps != null && _timestamps.TryRead(slot, ticks) ? _timestamps.Milliseconds(ticks[0], ticks[1]) : double.NaN;
    }

    public void Dispose()
    {
        _gpu.Api.vkDeviceWaitIdle();
        DestroySwapchain(_swapchain);
        _timestamps?.Dispose();
        for (int i = 0; i < FramesInFlight; i++)
        {
            _gpu.Api.vkDestroyFence(_inFlight[i], null);
            _gpu.Api.vkDestroySemaphore(_acquired[i], null);
        }
        _gpu.Api.vkDestroyCommandPool(_pool, null);
        _gpu.InstanceApi.vkDestroySurfaceKHR(_surface, null);
    }
}

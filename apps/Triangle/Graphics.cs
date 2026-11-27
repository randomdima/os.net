using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>
/// The triangle's graphics pipeline (dynamic rendering, dynamic viewport and scissor) and its vertex buffer; records a
/// frame into any colour view of its format. Plain Vulkan through Vortice.Vulkan.
/// </summary>
internal sealed unsafe class TrianglePipeline : IDisposable
{
    private readonly Gpu _gpu;
    private readonly GpuBuffer _vertices;

    public TrianglePipeline(Gpu gpu, VkFormat format)
    {
        _gpu = gpu;
        Format = format;
        _vertices = gpu.CreateBuffer((ulong)(TriangleModel.Vertices.Length * sizeof(float)), hostVisible: true, VkBufferUsageFlags.VertexBuffer);
        TriangleModel.Vertices.CopyTo(_vertices.As<float>());

        var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Vertex, size = (uint)sizeof(TriangleFrame) };
        var layoutInfo = new VkPipelineLayoutCreateInfo { pushConstantRangeCount = 1, pPushConstantRanges = &range };
        VkPipelineLayout layout;
        Gpu.Check(gpu.Api.vkCreatePipelineLayout(&layoutInfo, null, &layout), "vkCreatePipelineLayout");
        Layout = layout;

        VkShaderModule vertex = Module(Shaders.TriangleVert), fragment = Module(Shaders.TriangleFrag);
        try
        {
            fixed (byte* main = "main\0"u8)
            {
                VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vertex, pName = main };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragment, pName = main };
                var binding = new VkVertexInputBindingDescription { binding = 0, stride = TriangleModel.VertexBytes, inputRate = VkVertexInputRate.Vertex };
                VkVertexInputAttributeDescription* attributes = stackalloc VkVertexInputAttributeDescription[2];
                attributes[0] = new VkVertexInputAttributeDescription { location = 0, binding = 0, format = VkFormat.R32G32Sfloat, offset = 0 };
                attributes[1] = new VkVertexInputAttributeDescription { location = 1, binding = 0, format = VkFormat.R32G32B32Sfloat, offset = 2 * sizeof(float) };
                var vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    vertexBindingDescriptionCount = 1,
                    pVertexBindingDescriptions = &binding,
                    vertexAttributeDescriptionCount = 2,
                    pVertexAttributeDescriptions = attributes,
                };
                var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                var rasterization = new VkPipelineRasterizationStateCreateInfo
                {
                    polygonMode = VkPolygonMode.Fill,
                    cullMode = VkCullModeFlags.None,
                    frontFace = VkFrontFace.CounterClockwise,
                    lineWidth = 1,
                };
                var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                var blendAttachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
                var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };
                VkDynamicState* states = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = states };
                VkFormat colour = format;
                var rendering = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &colour };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering,
                    stageCount = 2,
                    pStages = stages,
                    pVertexInputState = &vertexInput,
                    pInputAssemblyState = &inputAssembly,
                    pViewportState = &viewport,
                    pRasterizationState = &rasterization,
                    pMultisampleState = &multisample,
                    pColorBlendState = &blend,
                    pDynamicState = &dynamic,
                    layout = layout,
                    basePipelineIndex = -1,
                };
                VkPipeline pipeline;
                Gpu.Check(gpu.Api.vkCreateGraphicsPipelines(VkPipelineCache.Null, 1, &info, null, &pipeline), "vkCreateGraphicsPipelines");
                Pipeline = pipeline;
            }
        }
        finally
        {
            gpu.Api.vkDestroyShaderModule(vertex, null);
            gpu.Api.vkDestroyShaderModule(fragment, null);
        }
    }

    public VkFormat Format { get; }
    public VkPipelineLayout Layout { get; }
    public VkPipeline Pipeline { get; }

    private VkShaderModule Module(uint[] spirv)
    {
        fixed (uint* code = spirv)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)(spirv.Length * 4), pCode = code };
            VkShaderModule module;
            Gpu.Check(_gpu.Api.vkCreateShaderModule(&info, null, &module), "vkCreateShaderModule");
            return module;
        }
    }

    /// <summary>Clears <paramref name="view"/> (in COLOR_ATTACHMENT_OPTIMAL) to the background and draws the triangle.</summary>
    public void Draw(VkCommandBuffer commands, VkImageView view, VkExtent2D extent, in TriangleFrame frame)
    {
        var colour = new VkRenderingAttachmentInfo
        {
            imageView = view,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue(TriangleModel.BackgroundColour[0], TriangleModel.BackgroundColour[1], TriangleModel.BackgroundColour[2], 1),
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &colour,
        };
        _gpu.Api.vkCmdBeginRendering(commands, &rendering);
        var viewport = new VkViewport { width = extent.width, height = extent.height, maxDepth = 1 };
        _gpu.Api.vkCmdSetViewport(commands, 0, 1, &viewport);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        _gpu.Api.vkCmdSetScissor(commands, 0, 1, &scissor);
        _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, Pipeline);
        VkBuffer buffer = _vertices.Buffer;
        ulong offset = 0;
        _gpu.Api.vkCmdBindVertexBuffers(commands, 0, 1, &buffer, &offset);
        fixed (TriangleFrame* push = &frame)
            _gpu.Api.vkCmdPushConstants(commands, Layout, VkShaderStageFlags.Vertex, 0, (uint)sizeof(TriangleFrame), push);
        _gpu.Api.vkCmdDraw(commands, 3, 1, 0, 0);
        _gpu.Api.vkCmdEndRendering(commands);
    }

    public void Dispose()
    {
        _gpu.Api.vkDestroyPipeline(Pipeline, null);
        _gpu.Api.vkDestroyPipelineLayout(Layout, null);
        _vertices.Dispose();
    }
}

/// <summary>Layout transitions with synchronization2's barrier, as Vortice's own samples write them.</summary>
internal static unsafe class Barriers
{
    public static void Image(Gpu gpu, VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to,
        VkPipelineStageFlags2 sourceStage, VkAccessFlags2 sourceAccess, VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destinationAccess)
    {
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
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        gpu.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    /// <summary>Copies a colour image (in TRANSFER_SRC_OPTIMAL) into a buffer, made visible to the host.</summary>
    public static void ReadBack(Gpu gpu, VkCommandBuffer commands, VkImage image, VkExtent2D extent, GpuBuffer buffer)
    {
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(extent.width, extent.height, 1),
        };
        gpu.Api.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.TransferSrcOptimal, buffer.Buffer, 1, &region);
        var visible = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Transfer,
            srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host,
            dstAccessMask = VkAccessFlags2.HostRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &visible };
        gpu.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }
}

/// <summary>An image the triangle is drawn into off the screen, and a host-visible buffer it is read back into.</summary>
internal sealed unsafe class OffscreenTarget : IDisposable
{
    private readonly Gpu _gpu;
    private readonly VkDeviceMemory _memory;

    public OffscreenTarget(Gpu gpu, uint width, uint height, VkFormat format)
    {
        _gpu = gpu;
        Extent = new VkExtent2D(width, height);
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        Gpu.Check(gpu.Api.vkCreateImage(&info, null, &image), "vkCreateImage");
        Image = image;
        VkMemoryRequirements requirements;
        gpu.Api.vkGetImageMemoryRequirements(image, &requirements);
        int type = gpu.MemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
        if (type < 0)
            throw new InvalidOperationException("no device-local memory for an image");
        var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
        VkDeviceMemory memory;
        Gpu.Check(gpu.Api.vkAllocateMemory(&allocate, null, &memory), "vkAllocateMemory");
        _memory = memory;
        Gpu.Check(gpu.Api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory");
        var viewInfo = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        VkImageView view;
        Gpu.Check(gpu.Api.vkCreateImageView(&viewInfo, null, &view), "vkCreateImageView");
        View = view;
        Pixels = gpu.CreateBuffer(width * height * 4, hostVisible: true);
    }

    public VkImage Image { get; }
    public VkImageView View { get; }
    public VkExtent2D Extent { get; }
    public GpuBuffer Pixels { get; }

    /// <summary>Draws a frame; with <paramref name="readBack"/>, copies it into <see cref="Pixels"/> too.</summary>
    /// <remarks>The copy into host-cached memory costs the GPU about 12 ms per 1280×800 frame (RX 9070 XT, also without
    /// Venus), so only a frame that is looked at is read back.</remarks>
    public void Record(VkCommandBuffer commands, TrianglePipeline pipeline, in TriangleFrame frame, bool readBack)
    {
        Barriers.Image(_gpu, commands, Image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.TopOfPipe, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        pipeline.Draw(commands, View, Extent, frame);
        if (!readBack)
            return;
        Barriers.Image(_gpu, commands, Image, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
        Barriers.ReadBack(_gpu, commands, Image, Extent, Pixels);
    }

    public void Dispose()
    {
        Pixels.Dispose();
        _gpu.Api.vkDestroyImageView(View, null);
        _gpu.Api.vkDestroyImage(Image, null);
        _gpu.Api.vkFreeMemory(_memory, null);
    }
}

/// <summary>
/// The triangle on the screen: VK_KHR_display's one display, a plane surface on its mode, and a FIFO swapchain, as plain
/// Vulkan through Vortice.Vulkan. Two frames in flight, each with its command buffer, fence and acquire semaphore; a
/// render-done semaphore per image. Recreates the swapchain when it is suboptimal or out of date (the window was resized).
/// </summary>
internal sealed unsafe class ScreenPresenter : IDisposable
{
    private const int FramesInFlight = 2;

    private readonly Gpu _gpu;
    private readonly TrianglePipeline _pipeline;
    private readonly VkSurfaceKHR _surface;
    private readonly VkCommandPool _pool;
    private readonly VkCommandBuffer[] _commands = new VkCommandBuffer[FramesInFlight];
    private readonly VkFence[] _inFlight = new VkFence[FramesInFlight];
    private readonly VkSemaphore[] _acquired = new VkSemaphore[FramesInFlight];
    private VkSemaphore[] _rendered = [];
    private VkSwapchainKHR _swapchain;
    private VkImage[] _images = [];
    private VkImageView[] _views = [];
    private int _frame;

    private ScreenPresenter(Gpu gpu, TrianglePipeline pipeline, VkSurfaceKHR surface)
    {
        _gpu = gpu;
        _pipeline = pipeline;
        _surface = surface;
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
        CreateSwapchain(VkSwapchainKHR.Null);
    }

    /// <summary>The instance and device extensions a presenter needs.</summary>
    public static readonly string[] InstanceExtensions = ["VK_KHR_surface", "VK_KHR_display"];
    public static readonly string[] DeviceExtensions = ["VK_KHR_swapchain"];

    public VkExtent2D Extent { get; private set; }
    public VkFormat Format => _pipeline.Format;
    public int ImageCount => _images.Length;

    /// <summary>The first display's surface and a swapchain on it; null, with the reason, when there is no screen to present to.</summary>
    public static ScreenPresenter TryCreate(Gpu gpu, TrianglePipeline pipeline, out string reason)
    {
        uint count = 0;
        Gpu.Check(gpu.InstanceApi.vkGetPhysicalDeviceDisplayPropertiesKHR(gpu.PhysicalDevice, &count, null), "vkGetPhysicalDeviceDisplayPropertiesKHR");
        if (count == 0)
        {
            reason = "no display (no GPU scanout)";
            return null;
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
        VkBool32 supported;
        gpu.InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(gpu.PhysicalDevice, gpu.QueueFamily, surface, &supported);
        try
        {
            if (!supported)
                throw new InvalidOperationException("the queue cannot present to the display");
            reason = null;
            return new ScreenPresenter(gpu, pipeline, surface);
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

    private VkSemaphore Semaphore()
    {
        var info = new VkSemaphoreCreateInfo();
        VkSemaphore semaphore;
        Gpu.Check(_gpu.Api.vkCreateSemaphore(&info, null, &semaphore), "vkCreateSemaphore");
        return semaphore;
    }

    private void CreateSwapchain(VkSwapchainKHR old)
    {
        VkSurfaceCapabilitiesKHR capabilities;
        Gpu.Check(_gpu.InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(_gpu.PhysicalDevice, _surface, &capabilities), "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        var info = new VkSwapchainCreateInfoKHR
        {
            surface = _surface,
            minImageCount = Math.Min(3, capabilities.maxImageCount),
            imageFormat = Format,
            imageColorSpace = VkColorSpaceKHR.SrgbNonLinear,
            imageExtent = capabilities.currentExtent,
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc,
            imageSharingMode = VkSharingMode.Exclusive,
            preTransform = VkSurfaceTransformFlagsKHR.Identity,
            compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
            presentMode = VkPresentModeKHR.Fifo,
            clipped = true,
            oldSwapchain = old,
        };
        VkSwapchainKHR swapchain;
        Gpu.Check(_gpu.Api.vkCreateSwapchainKHR(&info, null, &swapchain), "vkCreateSwapchainKHR");
        DestroySwapchain(old);
        _swapchain = swapchain;
        Extent = capabilities.currentExtent;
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

    /// <summary>What a frame cost the app's thread: waiting for an image, then recording, submitting and the present call, in milliseconds.</summary>
    public readonly record struct FrameTimes(long AcquiredAt, double Acquire, double Record, double Submit, double Present, bool Recreated);

    /// <summary>
    /// Draws one frame and presents it; with <paramref name="readBack"/>, also copies the image into
    /// <paramref name="pixels"/> and waits for it. Recreates the swapchain when the screen asks for another size.
    /// </summary>
    public FrameTimes Present(in TriangleFrame frame, GpuBuffer pixels = null)
    {
        int slot = _frame++ % FramesInFlight;
        VkFence inFlight = _inFlight[slot];
        Gpu.Check(_gpu.Api.vkWaitForFences(1, &inFlight, true, ulong.MaxValue), "vkWaitForFences");
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        uint index;
        VkResult acquired = _gpu.Api.vkAcquireNextImageKHR(_swapchain, ulong.MaxValue, _acquired[slot], VkFence.Null, &index);
        long acquiredAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (acquired == VkResult.ErrorOutOfDateKHR)
        {
            CreateSwapchain(_swapchain);
            return new FrameTimes(acquiredAt, 0, 0, 0, 0, true);
        }
        if (acquired != VkResult.SuboptimalKHR)
            Gpu.Check(acquired, "vkAcquireNextImageKHR");
        Gpu.Check(_gpu.Api.vkResetFences(1, &inFlight), "vkResetFences");

        VkCommandBuffer commands = _commands[slot];
        Gpu.Check(_gpu.Api.vkResetCommandBuffer(commands, 0), "vkResetCommandBuffer");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Gpu.Check(_gpu.Api.vkBeginCommandBuffer(commands, &begin), "vkBeginCommandBuffer");
        VkImage image = _images[index];
        Barriers.Image(_gpu, commands, image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        _pipeline.Draw(commands, _views[index], Extent, frame);
        if (pixels != null)
        {
            Barriers.Image(_gpu, commands, image, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
            Barriers.ReadBack(_gpu, commands, image, Extent, pixels);
            Barriers.Image(_gpu, commands, image, VkImageLayout.TransferSrcOptimal, VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead, VkPipelineStageFlags2.BottomOfPipe, VkAccessFlags2.None);
        }
        else
        {
            Barriers.Image(_gpu, commands, image, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkPipelineStageFlags2.BottomOfPipe, VkAccessFlags2.None);
        }
        Gpu.Check(_gpu.Api.vkEndCommandBuffer(commands), "vkEndCommandBuffer");
        long recorded = System.Diagnostics.Stopwatch.GetTimestamp();

        VkSemaphore wait = _acquired[slot], signal = _rendered[index];
        VkPipelineStageFlags stage = VkPipelineStageFlags.ColorAttachmentOutput;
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
        var present = new VkPresentInfoKHR
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &signal,
            swapchainCount = 1,
            pSwapchains = &swapchain,
            pImageIndices = &index,
        };
        VkResult presented = _gpu.Api.vkQueuePresentKHR(_gpu.Queue, &present);
        long done = System.Diagnostics.Stopwatch.GetTimestamp();
        static double Milliseconds(long from, long to) => (to - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (pixels != null)
            Gpu.Check(_gpu.Api.vkWaitForFences(1, &inFlight, true, ulong.MaxValue), "vkWaitForFences");
        bool recreate = acquired == VkResult.SuboptimalKHR || presented == VkResult.SuboptimalKHR || presented == VkResult.ErrorOutOfDateKHR;
        if (!recreate)
            Gpu.Check(presented, "vkQueuePresentKHR");
        else
            CreateSwapchain(_swapchain);
        return new FrameTimes(acquiredAt, Milliseconds(start, acquiredAt), Milliseconds(acquiredAt, recorded), Milliseconds(recorded, submitted), Milliseconds(submitted, done), recreate);
    }

    public void Dispose()
    {
        _gpu.Api.vkDeviceWaitIdle();
        DestroySwapchain(_swapchain);
        for (int i = 0; i < FramesInFlight; i++)
        {
            _gpu.Api.vkDestroyFence(_inFlight[i], null);
            _gpu.Api.vkDestroySemaphore(_acquired[i], null);
        }
        _gpu.Api.vkDestroyCommandPool(_pool, null);
        _gpu.InstanceApi.vkDestroySurfaceKHR(_surface, null);
    }
}

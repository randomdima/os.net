using System;
using System.Collections.Generic;
using System.Linq;
using OsNet.Drivers.Amd.Shaders;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Tools.AmdShaders;

/// <summary>One draw of a frame: a pipeline of the list by name, indexed or not, its count and instances.</summary>
internal sealed record FrameDraw(string Pipeline, bool Indexed, uint Count, uint Instances);

/// <summary>
/// A frame as the census's samples render one, reduced to what decides the GPU's registers: a 640x400 linear
/// B8G8R8A8 colour target (the backend lays every image that is copied out linearly), an optimal D32 depth target when
/// <see cref="Depth"/>, both loaded (no clear: the backend clears by a fill, RADV by drawing), the viewport and scissor
/// over the whole target, each draw's pipeline with its sets, push constants (<see cref="RadvSession.PushMarker"/>),
/// vertex buffers and a 16-bit index buffer.
/// </summary>
internal sealed record FrameScenario(string Name, bool Depth, IReadOnlyList<FrameDraw> Draws)
{
    public const uint Width = 640, Height = 400;

    /// <summary>The frames of GPU-Device-Plan.md R10's samples (<c>triangle</c>, <c>cubes</c>, <c>textures</c>), as the oracle and the backend's test record them.</summary>
    public static readonly FrameScenario[] Samples =
    [
        new("triangle", false, [new FrameDraw("triangle/triangle", false, 3, 1)]),
        new("cubes", true, [new FrameDraw("cubes/cube", true, 36, 2), new FrameDraw("cubes/band", false, 6, 1)]),
        new("textures", false, [new FrameDraw("textures/quad", false, 6, 1), new FrameDraw("textures/quad", false, 6, 1)]),
    ];
}

internal sealed unsafe partial class RadvSession
{
    /// <summary>
    /// Records and submits <paramref name="scenario"/> on the graphics queue; <paramref name="beforeSubmit"/> runs just before
    /// the submission RADV dumps. Images and buffers are made fresh, so nothing of an earlier frame leaks into its state.
    /// </summary>
    public void Frame(FrameScenario scenario, IReadOnlyDictionary<string, ManifestPipeline> pipelines, Action beforeSubmit)
    {
        var cleanup = new List<Action>();
        try
        {
            var made = new Dictionary<string, (VkPipeline Pipeline, VkPipelineLayout Layout, VkDescriptorSet[] Sets, PipelineDescription Description)>();
            foreach (string name in scenario.Draws.Select(d => d.Pipeline).Distinct())
            {
                ManifestPipeline p = pipelines[name];
                VkDescriptorSetLayout[] setLayouts = p.Description.SetLayouts.Select(set => SetLayout(set, cleanup)).ToArray();
                VkPipelineLayout layout = PipelineLayout(p.Description, setLayouts, cleanup);
                made[name] = (GraphicsPipeline(p, layout, cleanup), layout, DescriptorSets(p.Description, setLayouts, cleanup), p.Description);
            }

            var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = _graphicsFamily };
            VkCommandPool pool;
            Check(_api.vkCreateCommandPool(&poolInfo, null, &pool), "vkCreateCommandPool");
            { var kept = pool; cleanup.Add(() => _api.vkDestroyCommandPool(kept, null)); }
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
            VkCommandBuffer commands;
            Check(_api.vkAllocateCommandBuffers(&allocate, &commands), "vkAllocateCommandBuffers");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            Check(_api.vkBeginCommandBuffer(commands, &begin), "vkBeginCommandBuffer");

            VkImageView colour = FrameImage(commands, VkFormat.B8G8R8A8Unorm, VkImageTiling.Linear,
                VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color,
                VkImageLayout.ColorAttachmentOptimal, cleanup);
            var colourAttachment = new VkRenderingAttachmentInfo
            {
                imageView = colour,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Load,
                storeOp = VkAttachmentStoreOp.Store,
            };
            var depthAttachment = new VkRenderingAttachmentInfo();
            if (scenario.Depth)
            {
                depthAttachment = new VkRenderingAttachmentInfo
                {
                    imageView = FrameImage(commands, VkFormat.D32Sfloat, VkImageTiling.Optimal, VkImageUsageFlags.DepthStencilAttachment, VkImageAspectFlags.Depth,
                        VkImageLayout.DepthAttachmentOptimal, cleanup),
                    imageLayout = VkImageLayout.DepthAttachmentOptimal,
                    loadOp = VkAttachmentLoadOp.Load,
                    storeOp = VkAttachmentStoreOp.Store,
                };
            }
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, FrameScenario.Width, FrameScenario.Height),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colourAttachment,
                pDepthAttachment = scenario.Depth ? &depthAttachment : null,
            };
            _api.vkCmdBeginRendering(commands, &rendering);
            var viewport = new VkViewport { width = FrameScenario.Width, height = FrameScenario.Height, maxDepth = 1 };
            _api.vkCmdSetViewport(commands, 0, 1, &viewport);
            var scissor = new VkRect2D(0, 0, FrameScenario.Width, FrameScenario.Height);
            _api.vkCmdSetScissor(commands, 0, 1, &scissor);
            uint* values = stackalloc uint[MaxPushDwords];
            foreach (FrameDraw draw in scenario.Draws)
            {
                (VkPipeline pipeline, VkPipelineLayout layout, VkDescriptorSet[] sets, PipelineDescription description) = made[draw.Pipeline];
                _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
                if (sets.Length != 0)
                {
                    fixed (VkDescriptorSet* list = sets)
                        _api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Graphics, layout, 0, (uint)sets.Length, list, 0, null);
                }
                foreach (PushConstantRangeDescription range in description.PushConstantRanges)
                {
                    for (uint i = 0; i < (range.Size + 3) / 4; i++)
                        values[i] = PushMarker + range.Offset / 4 + i;
                    _api.vkCmdPushConstants(commands, layout, (VkShaderStageFlags)range.Stages, range.Offset, range.Size, values);
                }
                BindVertexBuffers(commands, description.Graphics, cleanup);
                if (draw.Indexed)
                {
                    VkBuffer indices = HostBuffer(4096, VkBufferUsageFlags.IndexBuffer, cleanup);
                    _api.vkCmdBindIndexBuffer(commands, indices, 0, VkIndexType.Uint16);
                    _api.vkCmdDrawIndexed(commands, draw.Count, draw.Instances, 0, 0, 0);
                }
                else
                    _api.vkCmdDraw(commands, draw.Count, draw.Instances, 0, 0);
            }
            _api.vkCmdEndRendering(commands);
            Check(_api.vkEndCommandBuffer(commands), "vkEndCommandBuffer");

            var fenceInfo = new VkFenceCreateInfo();
            VkFence fence;
            Check(_api.vkCreateFence(&fenceInfo, null, &fence), "vkCreateFence");
            { var kept = fence; cleanup.Add(() => _api.vkDestroyFence(kept, null)); }
            var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
            beforeSubmit();
            Check(_api.vkQueueSubmit(_graphicsQueue, 1, &submit, fence), "vkQueueSubmit");
            Check(_api.vkWaitForFences(1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        }
        finally
        {
            for (int i = cleanup.Count - 1; i >= 0; i--)
                cleanup[i]();
        }
    }

    private VkBuffer HostBuffer(ulong size, VkBufferUsageFlags usage, List<Action> cleanup)
    {
        var info = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
        VkBuffer buffer;
        Check(_api.vkCreateBuffer(&info, null, &buffer), "vkCreateBuffer");
        { var kept = buffer; cleanup.Add(() => _api.vkDestroyBuffer(kept, null)); }
        VkMemoryRequirements requirements;
        _api.vkGetBufferMemoryRequirements(buffer, &requirements);
        Check(_api.vkBindBufferMemory(buffer, Allocate(requirements, VkMemoryPropertyFlags.HostVisible, cleanup), 0), "vkBindBufferMemory");
        return buffer;
    }

    /// <summary>A 640x400 frame target with a view, moved from no layout to <paramref name="layout"/>.</summary>
    private VkImageView FrameImage(VkCommandBuffer commands, VkFormat format, VkImageTiling tiling, VkImageUsageFlags usage, VkImageAspectFlags aspect,
        VkImageLayout layout, List<Action> cleanup)
    {
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(FrameScenario.Width, FrameScenario.Height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = tiling,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        Check(_api.vkCreateImage(&info, null, &image), "vkCreateImage");
        { var kept = image; cleanup.Add(() => _api.vkDestroyImage(kept, null)); }
        VkMemoryRequirements requirements;
        _api.vkGetImageMemoryRequirements(image, &requirements);
        Check(_api.vkBindImageMemory(image, Allocate(requirements, VkMemoryPropertyFlags.DeviceLocal, cleanup), 0), "vkBindImageMemory");
        var view = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1),
        };
        VkImageView handle;
        Check(_api.vkCreateImageView(&view, null, &handle), "vkCreateImageView");
        { var kept = handle; cleanup.Add(() => _api.vkDestroyImageView(kept, null)); }
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.None,
            dstStageMask = VkPipelineStageFlags2.AllGraphics,
            dstAccessMask = VkAccessFlags2.MemoryWrite,
            oldLayout = VkImageLayout.Undefined,
            newLayout = layout,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1),
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        return handle;
    }
}

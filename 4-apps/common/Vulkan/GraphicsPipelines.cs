using Vortice.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>
/// The graphics pipelines the samples draw with: triangle lists, no culling, dynamic viewport and scissor, dynamic rendering
/// (or on Vulkan 1.1, a render pass).
/// </summary>
internal static unsafe class GraphicsPipelines
{
    /// <summary>
    /// A pipeline from vertex and fragment SPIR-V that renders into one colour attachment of <paramref name="colourFormat"/>,
    /// and with <paramref name="depthFormat"/> other than UNDEFINED, a depth attachment of that format, against which it
    /// is depth-tested (less, written) when <paramref name="depthTest"/>. With <paramref name="renderPass"/>, it draws in
    /// that pass's one subpass instead: what a device without dynamic rendering needs (<see cref="Gpu.Vulkan13"/>).
    /// </summary>
    public static VkPipeline Create(Gpu gpu, VkPipelineLayout layout, uint[] vertexShader, uint[] fragmentShader, VkPipelineVertexInputStateCreateInfo* vertexInput,
        VkPipelineColorBlendAttachmentState blendAttachment, VkFormat colourFormat, VkFormat depthFormat = VkFormat.Undefined, bool depthTest = true,
        VkRenderPass renderPass = default)
    {
        if (renderPass == VkRenderPass.Null && !gpu.Vulkan13)
            throw new VulkanFailure($"{gpu.Name} has no Vulkan 1.3: dynamic rendering is not there", VkResult.ErrorFeatureNotPresent);
        VkShaderModule vertex = Module(gpu, vertexShader), fragment = Module(gpu, fragmentShader);
        try
        {
            fixed (byte* main = "main\0"u8)
            {
                VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vertex, pName = main };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragment, pName = main };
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
                bool depth = depthFormat != VkFormat.Undefined, tested = depth && depthTest;
                var depthStencil = new VkPipelineDepthStencilStateCreateInfo { depthTestEnable = tested, depthWriteEnable = tested, depthCompareOp = VkCompareOp.Less, maxDepthBounds = 1 };
                var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };
                VkDynamicState* states = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = states };
                var rendering = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &colourFormat, depthAttachmentFormat = depthFormat };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = renderPass == VkRenderPass.Null ? &rendering : null,
                    renderPass = renderPass,
                    stageCount = 2,
                    pStages = stages,
                    pVertexInputState = vertexInput,
                    pInputAssemblyState = &inputAssembly,
                    pViewportState = &viewport,
                    pRasterizationState = &rasterization,
                    pMultisampleState = &multisample,
                    pDepthStencilState = depth ? &depthStencil : null,
                    pColorBlendState = &blend,
                    pDynamicState = &dynamic,
                    layout = layout,
                    basePipelineIndex = -1,
                };
                VkPipeline pipeline;
                Gpu.Check(gpu.Api.vkCreateGraphicsPipelines(VkPipelineCache.Null, 1, &info, null, &pipeline), "vkCreateGraphicsPipelines");
                return pipeline;
            }
        }
        finally
        {
            gpu.Api.vkDestroyShaderModule(vertex, null);
            gpu.Api.vkDestroyShaderModule(fragment, null);
        }
    }

    /// <summary>A viewport and scissor covering <paramref name="extent"/>.</summary>
    public static void SetViewport(Gpu gpu, VkCommandBuffer commands, VkExtent2D extent)
    {
        var viewport = new VkViewport { width = extent.width, height = extent.height, maxDepth = 1 };
        gpu.Api.vkCmdSetViewport(commands, 0, 1, &viewport);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        gpu.Api.vkCmdSetScissor(commands, 0, 1, &scissor);
    }

    private static VkShaderModule Module(Gpu gpu, uint[] spirv)
    {
        fixed (uint* code = spirv)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)(spirv.Length * 4), pCode = code };
            VkShaderModule module;
            Gpu.Check(gpu.Api.vkCreateShaderModule(&info, null, &module), "vkCreateShaderModule");
            return module;
        }
    }
}

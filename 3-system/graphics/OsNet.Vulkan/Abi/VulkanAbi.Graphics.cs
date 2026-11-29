using System;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;
using Buffer = OsNet.Vulkan.FrontEnd.Buffer;

namespace OsNet.Vulkan.Abi
{
    /// <summary>
    /// Graphics with dynamic rendering (Vulkan 1.3 core, OS-Plan.md D51): pipelines name their attachment formats in a
    /// VkPipelineRenderingCreateInfo, and command buffers render between vkCmdBeginRendering and vkCmdEndRendering.
    /// Render passes and framebuffers are not implemented.
    /// </summary>
    public static unsafe partial class VulkanAbi
    {
        /// <summary>Every device the front end drives offers at least this many (Vulkan's minimum is 4; RADV 8).</summary>
        private const uint MaxColorAttachments = 8;
        private const uint MaxVertexBindings = 32;
        private const uint MaxViewports = 16;
        private const uint GraphicsStages = (uint)(VkShaderStageFlagBits.VK_SHADER_STAGE_VERTEX_BIT | VkShaderStageFlagBits.VK_SHADER_STAGE_FRAGMENT_BIT
            | VkShaderStageFlagBits.VK_SHADER_STAGE_GEOMETRY_BIT | VkShaderStageFlagBits.VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT
            | VkShaderStageFlagBits.VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT);
        private const uint TessellationStages = (uint)(VkShaderStageFlagBits.VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT | VkShaderStageFlagBits.VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT);

        [ThreadStatic]
        private static IGpuObject[] t_vertexBuffers;

        private static bool ValidStage(Device device, VkPipelineShaderStageCreateInfo* stage)
        {
            if (stage->sType != VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO || stage->pName == null || ChildOf<ShaderModule>(device, stage->module) == null)
                return false;
            VkSpecializationInfo* specialization = stage->pSpecializationInfo;
            if (specialization == null)
                return true;
            if ((specialization->mapEntryCount != 0 && specialization->pMapEntries == null) || (specialization->dataSize != 0 && specialization->pData == null))
                return false;
            for (uint i = 0; i < specialization->mapEntryCount; i++)
            {
                VkSpecializationMapEntry* entry = &specialization->pMapEntries[i];
                if (entry->offset > specialization->dataSize || entry->size > specialization->dataSize - entry->offset)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Copies a graphics pipeline's description into <paramref name="copy"/> and the structures behind it, checked, with
        /// what the pipeline ignores cleared: the specification lets an app leave garbage there (dynamic viewports and
        /// scissors, state of a discarded rasterizer, depth state without a depth attachment, tessellation without its
        /// stages), and Venus would follow those pointers.
        /// </summary>
        private static bool GraphicsInfo(Device device, VkGraphicsPipelineCreateInfo* source, VkGraphicsPipelineCreateInfo* copy, VkPipelineShaderStageCreateInfo* stages,
            VkPipelineViewportStateCreateInfo* viewport, VkPipelineRenderingCreateInfo* rendering)
        {
            if (source->sType != VkStructureType.VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO || source->stageCount == 0 || source->stageCount > 5 || source->pStages == null
                || source->renderPass != 0 || ChildOf<PipelineLayout>(device, source->layout) == null
                || (source->basePipelineHandle != 0 && ChildOf<Pipeline>(device, source->basePipelineHandle) == null)
                || source->pVertexInputState == null || source->pInputAssemblyState == null || source->pRasterizationState == null)
                return false;
            *copy = *source;
            copy->pNext = null;
            *rendering = new VkPipelineRenderingCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO };
            for (var next = (VkBaseStructure*)source->pNext; next != null; next = (VkBaseStructure*)next->pNext)
            {
                if (next->sType != VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO)
                    continue;
                *rendering = *(VkPipelineRenderingCreateInfo*)next;
                rendering->pNext = null;
                if (rendering->colorAttachmentCount > MaxColorAttachments || (rendering->colorAttachmentCount != 0 && rendering->pColorAttachmentFormats == null))
                    return false;
                copy->pNext = rendering;
            }

            uint seen = 0;
            for (uint i = 0; i < source->stageCount; i++)
            {
                VkPipelineShaderStageCreateInfo* stage = &source->pStages[i];
                uint bit = (uint)stage->stage;
                if (!ValidStage(device, stage) || (bit & GraphicsStages) == 0 || (bit & (bit - 1)) != 0 || (seen & bit) != 0)
                    return false;
                seen |= bit;
                stages[i] = *stage;
                stages[i].pNext = null;                 // subgroup sizes, module identifiers: none
            }
            if ((seen & (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_VERTEX_BIT) == 0)
                return false;
            copy->pStages = stages;

            VkPipelineVertexInputStateCreateInfo* input = source->pVertexInputState;
            if (input->vertexBindingDescriptionCount > MaxVertexBindings || input->vertexAttributeDescriptionCount > MaxVertexBindings
                || (input->vertexBindingDescriptionCount != 0 && input->pVertexBindingDescriptions == null)
                || (input->vertexAttributeDescriptionCount != 0 && input->pVertexAttributeDescriptions == null))
                return false;

            bool dynamicViewport = false, dynamicScissor = false, viewportCounted = false, scissorCounted = false, dynamicDiscard = false;
            VkPipelineDynamicStateCreateInfo* dynamic = source->pDynamicState;
            if (dynamic != null)
            {
                if (dynamic->dynamicStateCount != 0 && dynamic->pDynamicStates == null)
                    return false;
                for (uint i = 0; i < dynamic->dynamicStateCount; i++)
                {
                    switch (dynamic->pDynamicStates[i])
                    {
                        case VkDynamicState.VK_DYNAMIC_STATE_VIEWPORT:
                            dynamicViewport = true;
                            break;
                        case VkDynamicState.VK_DYNAMIC_STATE_SCISSOR:
                            dynamicScissor = true;
                            break;
                        case VkDynamicState.VK_DYNAMIC_STATE_VIEWPORT_WITH_COUNT:
                            viewportCounted = true;
                            break;
                        case VkDynamicState.VK_DYNAMIC_STATE_SCISSOR_WITH_COUNT:
                            scissorCounted = true;
                            break;
                        case VkDynamicState.VK_DYNAMIC_STATE_RASTERIZER_DISCARD_ENABLE:
                            dynamicDiscard = true;
                            break;
                    }
                }
            }

            bool discard = source->pRasterizationState->rasterizerDiscardEnable != 0 && !dynamicDiscard;
            if ((seen & TessellationStages) == 0)
                copy->pTessellationState = null;
            if (discard)
            {
                copy->pViewportState = null;
                copy->pMultisampleState = null;
                copy->pDepthStencilState = null;
                copy->pColorBlendState = null;
                return true;
            }

            if (source->pViewportState != null)
            {
                *viewport = *source->pViewportState;
                if (viewport->viewportCount > MaxViewports || viewport->scissorCount > MaxViewports)
                    return false;
                if (dynamicViewport || viewportCounted)
                    viewport->pViewports = null;
                else if (viewport->viewportCount != 0 && viewport->pViewports == null)
                    return false;
                if (dynamicScissor || scissorCounted)
                    viewport->pScissors = null;
                else if (viewport->scissorCount != 0 && viewport->pScissors == null)
                    return false;
                copy->pViewportState = viewport;
            }
            else if (!viewportCounted || !scissorCounted)
                return false;

            if (source->pMultisampleState == null)
                return false;
            if (rendering->depthAttachmentFormat == VkFormat.VK_FORMAT_UNDEFINED && rendering->stencilAttachmentFormat == VkFormat.VK_FORMAT_UNDEFINED)
                copy->pDepthStencilState = null;
            if (rendering->colorAttachmentCount == 0)
                copy->pColorBlendState = null;
            else if (source->pColorBlendState == null || (source->pColorBlendState->attachmentCount != 0 && source->pColorBlendState->pAttachments == null)
                     || source->pColorBlendState->attachmentCount > rendering->colorAttachmentCount)
                return false;
            return true;
        }

        /// <summary>No pipeline caches: <paramref name="pipelineCache"/> must be VK_NULL_HANDLE. No render passes: each pipeline's must be too.</summary>
        public static VkResult vkCreateGraphicsPipelines(nint device, ulong pipelineCache, uint createInfoCount, VkGraphicsPipelineCreateInfo* pCreateInfos,
            VkAllocationCallbacks* pAllocator, ulong* pPipelines)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pipelineCache != 0 || createInfoCount == 0 || pCreateInfos == null || pPipelines == null)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                VkGraphicsPipelineCreateInfo info;
                VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[5];
                VkPipelineViewportStateCreateInfo viewport;
                VkPipelineRenderingCreateInfo rendering;
                for (uint i = 0; i < createInfoCount; i++)
                {
                    if (!GraphicsInfo(target, &pCreateInfos[i], &info, stages, &viewport, &rendering))
                        return VkResult.VK_ERROR_VALIDATION_FAILED;
                    pPipelines[i] = 0;
                }
                for (uint i = 0; i < createInfoCount; i++)
                {
                    GraphicsInfo(target, &pCreateInfos[i], &info, stages, &viewport, &rendering);
                    var pipeline = new Pipeline(target, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_GRAPHICS);
                    Driver.Add(pipeline);
                    try
                    {
                        pipeline.Backend = target.Backend.CreateGraphicsPipeline(&info, pipeline.Handle);
                    }
                    catch
                    {
                        Driver.Remove(pipeline);
                        throw;
                    }
                    pPipelines[i] = pipeline.Handle;
                }
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        // ---- recording ----

        private static bool Attachment(Device device, VkRenderingAttachmentInfo* source, VkRenderingAttachmentInfo* copy)
        {
            if (source->sType != VkStructureType.VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO)
                return false;
            *copy = *source;
            copy->pNext = null;
            copy->imageLayout = HostLayout(copy->imageLayout);
            if (copy->imageView != 0 && ChildOf<ImageView>(device, copy->imageView) == null)
                return false;
            if (copy->resolveMode == VkResolveModeFlagBits.VK_RESOLVE_MODE_NONE || copy->imageView == 0)
            {
                copy->resolveImageView = 0;
                copy->resolveImageLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED;
            }
            else if (ChildOf<ImageView>(device, copy->resolveImageView) == null)
                return false;
            return true;
        }

        public static void vkCmdBeginRendering(nint commandBuffer, VkRenderingInfo* pRenderingInfo)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdBeginRendering));
            if (buffer == null)
                return;
            VkRenderingInfo info = default;
            VkRenderingAttachmentInfo* colours = stackalloc VkRenderingAttachmentInfo[(int)MaxColorAttachments];
            VkRenderingAttachmentInfo depth, stencil;
            bool valid = !buffer.Rendering && pRenderingInfo != null && pRenderingInfo->sType == VkStructureType.VK_STRUCTURE_TYPE_RENDERING_INFO
                         && pRenderingInfo->layerCount != 0 && pRenderingInfo->colorAttachmentCount <= MaxColorAttachments
                         && (pRenderingInfo->colorAttachmentCount == 0 || pRenderingInfo->pColorAttachments != null);
            if (valid)
            {
                info = *pRenderingInfo;
                info.pNext = null;
                for (uint i = 0; valid && i < info.colorAttachmentCount; i++)
                    valid = Attachment(buffer.Device, &pRenderingInfo->pColorAttachments[i], &colours[i]);
                info.pColorAttachments = info.colorAttachmentCount != 0 ? colours : null;
                if (valid && info.pDepthAttachment != null)
                {
                    valid = Attachment(buffer.Device, pRenderingInfo->pDepthAttachment, &depth);
                    info.pDepthAttachment = &depth;
                }
                if (valid && info.pStencilAttachment != null)
                {
                    valid = Attachment(buffer.Device, pRenderingInfo->pStencilAttachment, &stencil);
                    info.pStencilAttachment = &stencil;
                }
            }
            if (!valid)
            {
                Refuse(buffer, nameof(vkCmdBeginRendering));
                return;
            }
            try
            {
                buffer.Backend.BeginRendering(&info);
                buffer.Rendering = true;
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdBeginRendering), e);
            }
        }

        public static void vkCmdEndRendering(nint commandBuffer)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdEndRendering));
            if (buffer == null)
                return;
            if (!buffer.Rendering)
            {
                Refuse(buffer, nameof(vkCmdEndRendering));
                return;
            }
            try
            {
                buffer.Rendering = false;
                buffer.Backend.EndRendering();
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdEndRendering), e);
            }
        }

        public static void vkCmdSetViewport(nint commandBuffer, uint firstViewport, uint viewportCount, VkViewport* pViewports)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdSetViewport));
            if (buffer == null)
                return;
            if (viewportCount == 0 || pViewports == null || firstViewport >= MaxViewports || viewportCount > MaxViewports - firstViewport)
            {
                Refuse(buffer, nameof(vkCmdSetViewport));
                return;
            }
            try
            {
                buffer.Backend.SetViewports(firstViewport, new ReadOnlySpan<VkViewport>(pViewports, (int)viewportCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdSetViewport), e);
            }
        }

        public static void vkCmdSetScissor(nint commandBuffer, uint firstScissor, uint scissorCount, VkRect2D* pScissors)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdSetScissor));
            if (buffer == null)
                return;
            if (scissorCount == 0 || pScissors == null || firstScissor >= MaxViewports || scissorCount > MaxViewports - firstScissor)
            {
                Refuse(buffer, nameof(vkCmdSetScissor));
                return;
            }
            try
            {
                buffer.Backend.SetScissors(firstScissor, new ReadOnlySpan<VkRect2D>(pScissors, (int)scissorCount));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdSetScissor), e);
            }
        }

        public static void vkCmdBindVertexBuffers(nint commandBuffer, uint firstBinding, uint bindingCount, ulong* pBuffers, ulong* pOffsets)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdBindVertexBuffers));
            if (buffer == null)
                return;
            bool valid = bindingCount != 0 && pBuffers != null && pOffsets != null && firstBinding < MaxVertexBindings && bindingCount <= MaxVertexBindings - firstBinding;
            IGpuObject[] buffers = t_vertexBuffers ??= new IGpuObject[MaxVertexBindings];
            for (uint i = 0; valid && i < bindingCount; i++)
            {
                Buffer vertices = ChildOf<Buffer>(buffer.Device, pBuffers[i]);
                valid = vertices != null && pOffsets[i] < vertices.Size;
                buffers[i] = vertices?.Backend;
            }
            try
            {
                if (valid)
                    buffer.Backend.BindVertexBuffers(firstBinding, new ReadOnlySpan<IGpuObject>(buffers, 0, (int)bindingCount), new ReadOnlySpan<ulong>(pOffsets, (int)bindingCount));
                else
                    Refuse(buffer, nameof(vkCmdBindVertexBuffers));
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdBindVertexBuffers), e);
            }
            finally
            {
                Array.Clear(buffers);
            }
        }

        public static void vkCmdBindIndexBuffer(nint commandBuffer, ulong buffer, ulong offset, VkIndexType indexType)
        {
            CommandBuffer recording = Recording(commandBuffer, nameof(vkCmdBindIndexBuffer));
            if (recording == null)
                return;
            Buffer indices = ChildOf<Buffer>(recording.Device, buffer);
            if (indices == null || offset >= indices.Size)
            {
                Refuse(recording, nameof(vkCmdBindIndexBuffer));
                return;
            }
            try
            {
                recording.Backend.BindIndexBuffer(indices.Backend, offset, indexType);
            }
            catch (Exception e)
            {
                Record(recording, nameof(vkCmdBindIndexBuffer), e);
            }
        }

        /// <summary>A draw reaches the host only inside rendering with a graphics pipeline bound.</summary>
        private static CommandBuffer Drawing(nint handle, string function)
        {
            CommandBuffer buffer = Recording(handle, function);
            if (buffer != null && (!buffer.Rendering || !buffer.GraphicsBound))
            {
                Refuse(buffer, function);
                return null;
            }
            return buffer;
        }

        public static void vkCmdDraw(nint commandBuffer, uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance)
        {
            CommandBuffer buffer = Drawing(commandBuffer, nameof(vkCmdDraw));
            if (buffer == null)
                return;
            try
            {
                buffer.Backend.Draw(vertexCount, instanceCount, firstVertex, firstInstance);
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdDraw), e);
            }
        }

        public static void vkCmdDrawIndexed(nint commandBuffer, uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance)
        {
            CommandBuffer buffer = Drawing(commandBuffer, nameof(vkCmdDrawIndexed));
            if (buffer == null)
                return;
            try
            {
                buffer.Backend.DrawIndexed(indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdDrawIndexed), e);
            }
        }
    }
}

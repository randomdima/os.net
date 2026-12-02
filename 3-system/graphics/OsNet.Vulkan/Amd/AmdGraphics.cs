using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// A graphics pipeline from the bundle: its two shaders' code (the NGG vertex shader, then the pixel shader) in one
    /// block, the PM4 that sets its static registers and code addresses, the registers it leaves to each draw, and the
    /// vertex bindings its vertex shader fetches from.
    /// </summary>
    internal sealed class AmdGraphicsPipeline(ulong handle, AmdPipeline record, GpuMemory code, uint[] registers, RuntimeEntry[] runtime,
        (uint Binding, uint Stride)[] vertexBindings) : AmdObject(handle)
    {
        public AmdPipeline Record => record;
        public GpuMemory Code => code;

        /// <summary>SET_*_REG packets for every static and code-address register, written when the pipeline is bound.</summary>
        public uint[] Registers => registers;

        /// <summary>The registers each draw computes (<see cref="AmdRenderState.Value"/>).</summary>
        public RuntimeEntry[] Runtime => runtime;

        /// <summary>
        /// The bindings the vertex shader reads, in binding order: one descriptor each in the vertex-buffer table, compacted
        /// as RADV numbers them (<c>radv_write_vertex_descriptors()</c>: the bit count of <c>vb_desc_usage_mask</c> below).
        /// </summary>
        public (uint Binding, uint Stride)[] VertexBindings => vertexBindings;

        public AmdShader VertexShader => record.Shaders[0];
        public AmdShader PixelShader => record.Shaders[1];
    }

    internal sealed unsafe partial class AmdDevice
    {
        /// <summary>
        /// A graphics pipeline from the bundle (route B, OS-Plan.md D71): the create-info described as GPU-Pipeline-Format.md
        /// §3 says, looked up by its key; both shaders uploaded, 256-byte aligned; static registers written once into PM4,
        /// runtime ones left to the draw (a name the backend cannot compute is refused here, not at the draw).
        /// </summary>
        public IGpuObject CreateGraphicsPipeline(VkGraphicsPipelineCreateInfo* info, ulong handle)
        {
            ThrowIfLost();
            var layout = Find<AmdPipelineLayout>(info->layout);
            PipelineDescription description = DescribeGraphics(info, layout);
            PipelineKey key = description.Key;
            AmdPipeline record = Backend.Bundle.Find(key)
                ?? throw Refused(
                    $"amd: no graphics pipeline {key} in {PipelineBundle.SystemPath(Backend.Bundle.Target)} (Tech-Debt S105: route B runs only the pipelines " +
                    "compiled at build time; add this one to pipelines.txt and run dotnet build -t:AmdPipelines)");
            if (record.Kind != PipelineKind.Graphics || record.Shaders.Count != 2 || record.Shaders[0].HardwareStage != HardwareStage.Gs
                || record.Shaders[1].HardwareStage != HardwareStage.Ps || record.WorkOpcode != Pm4.Opcode.DRAW_INDEX_AUTO)
                throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, $"amd: {record.Name} is not an NGG vertex shader and a pixel shader");
            foreach (AmdShader shader in record.Shaders)
            {
                if (shader.EntryOffset != 0 || shader.ScratchBytesPerWave != 0)
                    throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {record.Name}: an entry offset or scratch (GPU-Pipeline-Format.md §6)");
                foreach (UserDataSlot slot in shader.UserData)
                {
                    if (slot.Kind is UserDataKind.GridSize or UserDataKind.PushConstantsAddress)
                        throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {record.Name}: user data {slot.Kind} in a graphics pipeline");
                }
            }

            ulong pixelOffset = ((ulong)record.Shaders[0].Code.Length + 255) & ~255UL;
            GpuMemory code = AllocateSystem(pixelOffset + (ulong)record.Shaders[1].Code.Length, $"vulkan pipeline 0x{handle:x}'s code ({record.Name})");
            try
            {
                record.Shaders[0].Code.CopyTo(code.Span(0, record.Shaders[0].Code.Length));
                record.Shaders[1].Code.CopyTo(code.Span(pixelOffset, record.Shaders[1].Code.Length));
                (uint[] registers, RuntimeEntry[] runtime) = GraphicsRegisters(record, [code.GpuAddress, code.GpuAddress + pixelOffset]);
                return new AmdGraphicsPipeline(handle, record, code, registers, runtime, VertexBindings(description.Graphics));
            }
            catch
            {
                Release(code);
                throw;
            }
        }

        /// <summary>The pipeline's registers: static values and code addresses as PM4, runtime ones as entries for the draw.</summary>
        private (uint[] Registers, RuntimeEntry[] Runtime) GraphicsRegisters(AmdPipeline record, ReadOnlySpan<ulong> codeAddresses)
        {
            Span<uint> scratch = stackalloc uint[3 * record.Registers.Count];
            var w = new Pm4Writer(scratch);
            var runtime = new List<RuntimeEntry>();
            foreach (RegisterEntry r in record.Registers)
            {
                string name = Backend.Bundle.NameOf(r);
                uint value;
                switch (r.Use)
                {
                    case RegisterUse.Static:
                        value = r.Value;
                        break;
                    case RegisterUse.CodeAddressLo:
                        value = (uint)(codeAddresses[r.Shader] >> 8);
                        break;
                    case RegisterUse.CodeAddressHi:
                        value = (uint)(codeAddresses[r.Shader] >> 40) & 0xFF;
                        break;
                    default:
                        if (!AmdRenderState.TryKind(name, out RuntimeRegister kind) || kind < RuntimeRegister.CbColorBase)
                            throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {record.Name}'s runtime register {name} is not one the backend computes");
                        runtime.Add(new RuntimeEntry(r.Space, r.Offset, kind, r.Value));
                        continue;
                }
                bool written = r.Space switch
                {
                    RegisterSpace.Sh => w.SetShRegister(r.Offset, value),
                    RegisterSpace.Context => w.SetContextRegister(r.Offset, value),
                    // radv_emit_primitive_topology(): VGT_PRIMITIVE_TYPE through SET_UCONFIG_REG_INDEX, index 1, on GFX9 and later.
                    RegisterSpace.Uconfig when name == "VGT_PRIMITIVE_TYPE" => w.SetUconfigRegisterIndex(r.Offset, 1, value),
                    RegisterSpace.Uconfig => w.SetUconfigRegister(r.Offset, value),
                    _ => false,
                };
                if (!written)
                    throw new InvalidOperationException("amd: a pipeline's registers did not fit");
            }
            return (scratch[..w.Position].ToArray(), runtime.ToArray());
        }

        /// <summary>RADV's <c>vb_desc_usage_mask</c> for static vertex input: every binding an attribute names, in binding order.</summary>
        private static (uint Binding, uint Stride)[] VertexBindings(GraphicsStateDescription g)
        {
            var used = new SortedDictionary<uint, uint>();
            foreach (VertexAttributeDescription a in g.VertexAttributes)
            {
                VertexBindingDescription binding = null;
                foreach (VertexBindingDescription b in g.VertexBindings)
                {
                    if (b.Binding == a.Binding)
                        binding = b;
                }
                used[a.Binding] = binding?.Stride ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, $"amd: attribute {a.Location} names no binding {a.Binding}");
            }
            var bindings = new (uint, uint)[used.Count];
            int i = 0;
            foreach ((uint binding, uint stride) in used)
                bindings[i++] = (binding, stride);
            return bindings;
        }

        /// <summary>
        /// The create-info as a <see cref="PipelineDescription"/> (GPU-Pipeline-Format.md §3), field by field as the producer's
        /// list describes it; the attachment formats from the one structure the front end leaves in the chain
        /// (<c>VkPipelineRenderingCreateInfo</c>).
        /// </summary>
        private PipelineDescription DescribeGraphics(VkGraphicsPipelineCreateInfo* info, AmdPipelineLayout layout)
        {
            var stages = new ShaderStageDescription[info->stageCount];
            for (uint i = 0; i < info->stageCount; i++)
                stages[i] = Stage(&info->pStages[i]);
            var rendering = (VkPipelineRenderingCreateInfo*)info->pNext;
            if (rendering == null || rendering->sType != VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: a graphics pipeline without dynamic rendering's formats");

            var bindings = new List<VertexBindingDescription>();
            var attributes = new List<VertexAttributeDescription>();
            if (info->pVertexInputState != null)
            {
                VkPipelineVertexInputStateCreateInfo* v = info->pVertexInputState;
                for (uint i = 0; i < v->vertexBindingDescriptionCount; i++)
                {
                    VkVertexInputBindingDescription* b = &v->pVertexBindingDescriptions[i];
                    bindings.Add(new VertexBindingDescription(b->binding, b->stride, (uint)b->inputRate));
                }
                for (uint i = 0; i < v->vertexAttributeDescriptionCount; i++)
                {
                    VkVertexInputAttributeDescription* a = &v->pVertexAttributeDescriptions[i];
                    attributes.Add(new VertexAttributeDescription(a->location, a->binding, (uint)a->format, a->offset));
                }
            }
            VkPipelineRasterizationStateCreateInfo* r = info->pRasterizationState;
            VkPipelineMultisampleStateCreateInfo* m = info->pMultisampleState;
            DepthStencilDescription depthStencil = null;
            if (info->pDepthStencilState != null)
            {
                VkPipelineDepthStencilStateCreateInfo* d = info->pDepthStencilState;
                depthStencil = new DepthStencilDescription
                {
                    DepthTest = d->depthTestEnable != 0,
                    DepthWrite = d->depthWriteEnable != 0,
                    DepthCompareOp = (uint)d->depthCompareOp,
                    DepthBoundsTest = d->depthBoundsTestEnable != 0,
                    StencilTest = d->stencilTestEnable != 0,
                    Front = Stencil(d->front),
                    Back = Stencil(d->back),
                    MinDepthBounds = d->minDepthBounds,
                    MaxDepthBounds = d->maxDepthBounds,
                };
            }
            var blends = new List<BlendAttachmentDescription>();
            float[] constants = [0, 0, 0, 0];
            bool logicOpEnable = false;
            uint logicOp = 0;
            if (info->pColorBlendState != null)
            {
                VkPipelineColorBlendStateCreateInfo* c = info->pColorBlendState;
                logicOpEnable = c->logicOpEnable != 0;
                logicOp = (uint)c->logicOp;
                for (uint i = 0; i < c->attachmentCount; i++)
                {
                    VkPipelineColorBlendAttachmentState* a = &c->pAttachments[i];
                    blends.Add(new BlendAttachmentDescription(a->blendEnable != 0, (uint)a->srcColorBlendFactor, (uint)a->dstColorBlendFactor, (uint)a->colorBlendOp,
                        (uint)a->srcAlphaBlendFactor, (uint)a->dstAlphaBlendFactor, (uint)a->alphaBlendOp, a->colorWriteMask));
                }
                for (int i = 0; i < 4; i++)
                    constants[i] = c->blendConstants[i];
            }
            var dynamic = new List<uint>();
            if (info->pDynamicState != null)
            {
                for (uint i = 0; i < info->pDynamicState->dynamicStateCount; i++)
                    dynamic.Add((uint)info->pDynamicState->pDynamicStates[i]);
            }
            var formats = new uint[rendering->colorAttachmentCount];
            for (uint i = 0; i < formats.Length; i++)
                formats[i] = (uint)rendering->pColorAttachmentFormats[i];
            var sets = new DescriptorSetLayoutDescription[layout.Sets.Length];
            for (int i = 0; i < sets.Length; i++)
                sets[i] = layout.Sets[i].Description;
            return new PipelineDescription
            {
                Kind = PipelineKind.Graphics,
                Stages = stages,
                SetLayouts = sets,
                PushConstantRanges = layout.Push,
                Graphics = new GraphicsStateDescription
                {
                    VertexBindings = bindings,
                    VertexAttributes = attributes,
                    Topology = (uint)info->pInputAssemblyState->topology,
                    PrimitiveRestart = info->pInputAssemblyState->primitiveRestartEnable != 0,
                    DepthClamp = r->depthClampEnable != 0,
                    RasterizerDiscard = r->rasterizerDiscardEnable != 0,
                    PolygonMode = (uint)r->polygonMode,
                    CullMode = r->cullMode,
                    FrontFace = (uint)r->frontFace,
                    DepthBias = r->depthBiasEnable != 0,
                    DepthBiasConstant = r->depthBiasConstantFactor,
                    DepthBiasClamp = r->depthBiasClamp,
                    DepthBiasSlope = r->depthBiasSlopeFactor,
                    LineWidth = r->lineWidth,
                    Samples = m == null ? 1 : (uint)m->rasterizationSamples,
                    SampleShading = m != null && m->sampleShadingEnable != 0,
                    MinSampleShading = m == null ? 0 : m->minSampleShading,
                    SampleMask = m == null || m->pSampleMask == null ? uint.MaxValue : m->pSampleMask[0],
                    AlphaToCoverage = m != null && m->alphaToCoverageEnable != 0,
                    AlphaToOne = m != null && m->alphaToOneEnable != 0,
                    DepthStencil = depthStencil,
                    LogicOpEnable = logicOpEnable,
                    LogicOp = logicOp,
                    Attachments = blends,
                    BlendConstants = constants,
                    DynamicStates = dynamic,
                    ViewportCount = info->pViewportState == null ? 0 : info->pViewportState->viewportCount,
                    ScissorCount = info->pViewportState == null ? 0 : info->pViewportState->scissorCount,
                    ColorFormats = formats,
                    DepthFormat = (uint)rendering->depthAttachmentFormat,
                    StencilFormat = (uint)rendering->stencilAttachmentFormat,
                    ViewMask = rendering->viewMask,
                },
            };
        }

        private static StencilOpDescription Stencil(in VkStencilOpState s)
            => new((uint)s.failOp, (uint)s.passOp, (uint)s.depthFailOp, (uint)s.compareOp, s.compareMask, s.writeMask, s.reference);
    }
}

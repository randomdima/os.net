using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>A pipeline's 32-byte key: the SHA-256 of its <see cref="PipelineDescription"/>'s canonical bytes.</summary>
    public readonly struct PipelineKey : IEquatable<PipelineKey>, IComparable<PipelineKey>
    {
        public const int Size = 32;
        private readonly byte[] _bytes;

        public PipelineKey(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length != Size)
                throw new ArgumentException($"a pipeline key is {Size} bytes, not {bytes.Length}");
            _bytes = bytes.ToArray();
        }

        public ReadOnlySpan<byte> Bytes => _bytes;

        public bool Equals(PipelineKey other) => Bytes.SequenceEqual(other.Bytes);
        public override bool Equals(object obj) => obj is PipelineKey other && Equals(other);
        public override int GetHashCode() => _bytes == null ? 0 : BitConverter.ToInt32(_bytes, 0);
        public int CompareTo(PipelineKey other) => Bytes.SequenceCompareTo(other.Bytes);
        public override string ToString() => _bytes == null ? "(none)" : Convert.ToHexStringLower(_bytes);
    }

    /// <summary>The kinds of pipeline the format holds.</summary>
    public enum PipelineKind : byte
    {
        Compute = 1,
        Graphics = 2,
    }

    /// <summary>
    /// Everything a pipeline's create-info fixes that a compiled binary depends on, in Vulkan's own numbering (enum and
    /// flag values as the Vulkan specification defines them), so the backend builds one from an app's create-info and the
    /// build-time compiler from its pipeline list, and both reach the same <see cref="Key"/> (GPU-Pipeline-Format.md §3).
    /// </summary>
    /// <remarks>
    /// The canonical bytes put arrays in a fixed order (stages by stage bit, bindings by number, attributes by location,
    /// dynamic states sorted, specialization entries by constant ID with their data re-packed in that order), and leave
    /// out what Vulkan says is ignored: the depth-stencil state when no depth or stencil format is given. Nothing else is
    /// normalised: two create-infos that differ in any other field have different keys.
    /// </remarks>
    public sealed class PipelineDescription
    {
        /// <summary>The canonical bytes' version, hashed first: a change to them changes every key.</summary>
        public const string KeyDomain = "os.net AMD pipeline key 1";

        public PipelineKind Kind { get; init; }
        public IReadOnlyList<ShaderStageDescription> Stages { get; init; } = [];
        public IReadOnlyList<DescriptorSetLayoutDescription> SetLayouts { get; init; } = [];
        public IReadOnlyList<PushConstantRangeDescription> PushConstantRanges { get; init; } = [];
        /// <summary>Null for a compute pipeline.</summary>
        public GraphicsStateDescription Graphics { get; init; }

        public PipelineKey Key
        {
            get
            {
                byte[] canonical = Canonical();
                byte[] domain = System.Text.Encoding.ASCII.GetBytes(KeyDomain);
                var all = new byte[domain.Length + canonical.Length];
                domain.CopyTo(all, 0);
                canonical.CopyTo(all, domain.Length);
                return new PipelineKey(SHA256.HashData(all));
            }
        }

        public byte[] Canonical()
        {
            var w = new FormatWriter();
            w.U8((byte)Kind);
            if (Kind != PipelineKind.Compute && Kind != PipelineKind.Graphics)
                throw new InvalidOperationException($"pipeline kind {Kind}");
            if ((Kind == PipelineKind.Graphics) != (Graphics != null))
                throw new InvalidOperationException("a graphics pipeline, and only one, has graphics state");
            ShaderStageDescription[] stages = Stages.OrderBy(s => (uint)s.Stage).ToArray();
            if (stages.Select(s => s.Stage).Distinct().Count() != stages.Length)
                throw new InvalidOperationException("a stage given twice");
            w.U32((uint)stages.Length);
            foreach (ShaderStageDescription stage in stages)
                stage.Write(w);
            w.U32((uint)SetLayouts.Count);
            foreach (DescriptorSetLayoutDescription set in SetLayouts)
                set.Write(w);
            PushConstantRangeDescription[] ranges = PushConstantRanges.OrderBy(r => r.Offset).ThenBy(r => r.Size).ThenBy(r => r.Stages).ToArray();
            w.U32((uint)ranges.Length);
            foreach (PushConstantRangeDescription range in ranges)
            {
                w.U32(range.Stages);
                w.U32(range.Offset);
                w.U32(range.Size);
            }
            Graphics?.Write(w);
            return w.ToArray();
        }

        /// <summary>A description from its canonical bytes (as a bundle carries them).</summary>
        public static PipelineDescription FromCanonical(ReadOnlySpan<byte> bytes)
        {
            var r = new FormatReader(bytes);
            var kind = (PipelineKind)r.U8();
            if (kind != PipelineKind.Compute && kind != PipelineKind.Graphics)
                throw new FormatException($"pipeline kind {(int)kind}");
            var stages = new ShaderStageDescription[r.Count(44)];
            for (int i = 0; i < stages.Length; i++)
                stages[i] = ShaderStageDescription.Read(ref r);
            var sets = new DescriptorSetLayoutDescription[r.Count(8)];
            for (int i = 0; i < sets.Length; i++)
                sets[i] = DescriptorSetLayoutDescription.Read(ref r);
            var ranges = new PushConstantRangeDescription[r.Count(12)];
            for (int i = 0; i < ranges.Length; i++)
                ranges[i] = new PushConstantRangeDescription { Stages = r.U32(), Offset = r.U32(), Size = r.U32() };
            GraphicsStateDescription graphics = kind == PipelineKind.Graphics ? GraphicsStateDescription.Read(ref r) : null;
            if (r.Remaining != 0)
                throw new FormatException($"{r.Remaining} bytes after a pipeline description");
            return new PipelineDescription { Kind = kind, Stages = stages, SetLayouts = sets, PushConstantRanges = ranges, Graphics = graphics };
        }
    }

    /// <summary>One shader stage: the SPIR-V by its SHA-256 (over the words' little-endian bytes), the entry point and the specialization.</summary>
    public sealed class ShaderStageDescription
    {
        /// <summary>One <c>VkShaderStageFlagBits</c> bit.</summary>
        public uint Stage { get; init; }
        public byte[] SpirvSha256 { get; init; }
        public uint SpirvWords { get; init; }
        public string EntryPoint { get; init; } = "main";
        /// <summary>The specialization constants by ID, each with its value's bytes; empty when the stage has no <c>VkSpecializationInfo</c> or one without entries.</summary>
        public IReadOnlyList<SpecializationConstant> Specialization { get; init; } = [];

        public static byte[] HashSpirv(ReadOnlySpan<uint> words)
        {
            var bytes = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
            return SHA256.HashData(bytes);
        }

        internal void Write(FormatWriter w)
        {
            if (SpirvSha256 == null || SpirvSha256.Length != 32)
                throw new InvalidOperationException("a stage without its SPIR-V's SHA-256");
            w.U32(Stage);
            w.Raw(SpirvSha256);
            w.U32(SpirvWords);
            w.String(EntryPoint);
            SpecializationConstant[] constants = Specialization.OrderBy(c => c.ConstantId).ToArray();
            if (constants.Select(c => c.ConstantId).Distinct().Count() != constants.Length)
                throw new InvalidOperationException("a specialization constant given twice");
            w.U32((uint)constants.Length);
            foreach (SpecializationConstant constant in constants)
            {
                w.U32(constant.ConstantId);
                w.Bytes(constant.Value);
            }
        }

        internal static ShaderStageDescription Read(ref FormatReader r)
        {
            uint stage = r.U32();
            byte[] sha = r.Take(32).ToArray();
            uint words = r.U32();
            string entry = r.String();
            var constants = new SpecializationConstant[r.Count(8)];
            for (int i = 0; i < constants.Length; i++)
                constants[i] = new SpecializationConstant(r.U32(), r.Bytes().ToArray());
            return new ShaderStageDescription { Stage = stage, SpirvSha256 = sha, SpirvWords = words, EntryPoint = entry, Specialization = constants };
        }
    }

    public sealed record SpecializationConstant(uint ConstantId, byte[] Value);

    public sealed class PushConstantRangeDescription
    {
        public uint Stages { get; init; }
        public uint Offset { get; init; }
        public uint Size { get; init; }
    }

    /// <summary>A descriptor set layout: its create flags and bindings.</summary>
    public sealed class DescriptorSetLayoutDescription
    {
        public uint Flags { get; init; }
        public IReadOnlyList<DescriptorBindingDescription> Bindings { get; init; } = [];

        internal void Write(FormatWriter w)
        {
            w.U32(Flags);
            DescriptorBindingDescription[] bindings = Bindings.OrderBy(b => b.Binding).ToArray();
            if (bindings.Select(b => b.Binding).Distinct().Count() != bindings.Length)
                throw new InvalidOperationException("a descriptor binding given twice");
            w.U32((uint)bindings.Length);
            foreach (DescriptorBindingDescription binding in bindings)
            {
                w.U32(binding.Binding);
                w.U32(binding.Type);
                w.U32(binding.Count);
                w.U32(binding.Stages);
                w.U32((uint)binding.ImmutableSamplers.Count);
                foreach (SamplerDescription sampler in binding.ImmutableSamplers)
                    sampler.Write(w);
            }
        }

        internal static DescriptorSetLayoutDescription Read(ref FormatReader r)
        {
            uint flags = r.U32();
            var bindings = new DescriptorBindingDescription[r.Count(20)];
            for (int i = 0; i < bindings.Length; i++)
            {
                uint binding = r.U32(), type = r.U32(), count = r.U32(), stages = r.U32();
                var samplers = new SamplerDescription[r.Count(SamplerDescription.Bytes)];
                for (int s = 0; s < samplers.Length; s++)
                    samplers[s] = SamplerDescription.Read(ref r);
                bindings[i] = new DescriptorBindingDescription { Binding = binding, Type = type, Count = count, Stages = stages, ImmutableSamplers = samplers };
            }
            return new DescriptorSetLayoutDescription { Flags = flags, Bindings = bindings };
        }
    }

    public sealed class DescriptorBindingDescription
    {
        public uint Binding { get; init; }
        /// <summary>A <c>VkDescriptorType</c>.</summary>
        public uint Type { get; init; }
        public uint Count { get; init; }
        public uint Stages { get; init; }
        /// <summary>One per descriptor when the binding has immutable samplers, else empty.</summary>
        public IReadOnlyList<SamplerDescription> ImmutableSamplers { get; init; } = [];
    }

    /// <summary>A <c>VkSamplerCreateInfo</c> without a <c>pNext</c> chain: an immutable sampler is compiled into the shader.</summary>
    public sealed record SamplerDescription
    {
        internal const int Bytes = 16 * 4;

        public uint Flags { get; init; }
        public uint MagFilter { get; init; }
        public uint MinFilter { get; init; }
        public uint MipmapMode { get; init; }
        public uint AddressModeU { get; init; }
        public uint AddressModeV { get; init; }
        public uint AddressModeW { get; init; }
        public float MipLodBias { get; init; }
        public bool AnisotropyEnable { get; init; }
        public float MaxAnisotropy { get; init; }
        public bool CompareEnable { get; init; }
        public uint CompareOp { get; init; }
        public float MinLod { get; init; }
        public float MaxLod { get; init; }
        public uint BorderColor { get; init; }
        public bool UnnormalizedCoordinates { get; init; }

        internal void Write(FormatWriter w)
        {
            w.U32(Flags);
            w.U32(MagFilter);
            w.U32(MinFilter);
            w.U32(MipmapMode);
            w.U32(AddressModeU);
            w.U32(AddressModeV);
            w.U32(AddressModeW);
            w.F32(MipLodBias);
            w.U32(AnisotropyEnable ? 1u : 0u);
            w.F32(MaxAnisotropy);
            w.U32(CompareEnable ? 1u : 0u);
            w.U32(CompareOp);
            w.F32(MinLod);
            w.F32(MaxLod);
            w.U32(BorderColor);
            w.U32(UnnormalizedCoordinates ? 1u : 0u);
        }

        internal static SamplerDescription Read(ref FormatReader r) => new SamplerDescription
        {
            Flags = r.U32(),
            MagFilter = r.U32(),
            MinFilter = r.U32(),
            MipmapMode = r.U32(),
            AddressModeU = r.U32(),
            AddressModeV = r.U32(),
            AddressModeW = r.U32(),
            MipLodBias = r.F32(),
            AnisotropyEnable = r.U32() != 0,
            MaxAnisotropy = r.F32(),
            CompareEnable = r.U32() != 0,
            CompareOp = r.U32(),
            MinLod = r.F32(),
            MaxLod = r.F32(),
            BorderColor = r.U32(),
            UnnormalizedCoordinates = r.U32() != 0,
        };
    }

    public sealed record VertexBindingDescription(uint Binding, uint Stride, uint InputRate);

    public sealed record VertexAttributeDescription(uint Location, uint Binding, uint Format, uint Offset);

    /// <summary>One colour attachment's <c>VkPipelineColorBlendAttachmentState</c>.</summary>
    public sealed record BlendAttachmentDescription(bool BlendEnable, uint SrcColorFactor, uint DstColorFactor, uint ColorOp,
        uint SrcAlphaFactor, uint DstAlphaFactor, uint AlphaOp, uint WriteMask);

    public sealed record StencilOpDescription(uint FailOp, uint PassOp, uint DepthFailOp, uint CompareOp, uint CompareMask, uint WriteMask, uint Reference);

    /// <summary>A <c>VkPipelineDepthStencilStateCreateInfo</c>.</summary>
    public sealed record DepthStencilDescription
    {
        public bool DepthTest { get; init; }
        public bool DepthWrite { get; init; }
        public uint DepthCompareOp { get; init; }
        public bool DepthBoundsTest { get; init; }
        public bool StencilTest { get; init; }
        public StencilOpDescription Front { get; init; } = new StencilOpDescription(0, 0, 0, 0, 0, 0, 0);
        public StencilOpDescription Back { get; init; } = new StencilOpDescription(0, 0, 0, 0, 0, 0, 0);
        public float MinDepthBounds { get; init; }
        public float MaxDepthBounds { get; init; }
    }

    /// <summary>
    /// A graphics pipeline's fixed-function state, with dynamic rendering's attachment formats (a render pass's subpass
    /// is described by the same formats).
    /// </summary>
    public sealed class GraphicsStateDescription
    {
        public IReadOnlyList<VertexBindingDescription> VertexBindings { get; init; } = [];
        public IReadOnlyList<VertexAttributeDescription> VertexAttributes { get; init; } = [];
        public uint Topology { get; init; }
        public bool PrimitiveRestart { get; init; }

        public bool DepthClamp { get; init; }
        public bool RasterizerDiscard { get; init; }
        public uint PolygonMode { get; init; }
        public uint CullMode { get; init; }
        public uint FrontFace { get; init; }
        public bool DepthBias { get; init; }
        public float DepthBiasConstant { get; init; }
        public float DepthBiasClamp { get; init; }
        public float DepthBiasSlope { get; init; }
        public float LineWidth { get; init; } = 1;

        public uint Samples { get; init; } = 1;
        public bool SampleShading { get; init; }
        public float MinSampleShading { get; init; }
        /// <summary>The sample mask's first word; all ones when the create-info gives none.</summary>
        public uint SampleMask { get; init; } = uint.MaxValue;
        public bool AlphaToCoverage { get; init; }
        public bool AlphaToOne { get; init; }

        /// <summary>Null when the create-info gives none, or when no depth or stencil format is given (Vulkan then ignores it).</summary>
        public DepthStencilDescription DepthStencil { get; init; }

        public bool LogicOpEnable { get; init; }
        public uint LogicOp { get; init; }
        public IReadOnlyList<BlendAttachmentDescription> Attachments { get; init; } = [];
        public float[] BlendConstants { get; init; } = [0, 0, 0, 0];

        public IReadOnlyList<uint> DynamicStates { get; init; } = [];
        public uint ViewportCount { get; init; } = 1;
        public uint ScissorCount { get; init; } = 1;

        public IReadOnlyList<uint> ColorFormats { get; init; } = [];
        public uint DepthFormat { get; init; }
        public uint StencilFormat { get; init; }
        public uint ViewMask { get; init; }

        internal void Write(FormatWriter w)
        {
            VertexBindingDescription[] bindings = VertexBindings.OrderBy(b => b.Binding).ToArray();
            w.U32((uint)bindings.Length);
            foreach (VertexBindingDescription b in bindings)
            {
                w.U32(b.Binding);
                w.U32(b.Stride);
                w.U32(b.InputRate);
            }
            VertexAttributeDescription[] attributes = VertexAttributes.OrderBy(a => a.Location).ToArray();
            w.U32((uint)attributes.Length);
            foreach (VertexAttributeDescription a in attributes)
            {
                w.U32(a.Location);
                w.U32(a.Binding);
                w.U32(a.Format);
                w.U32(a.Offset);
            }
            w.U32(Topology);
            w.Bool(PrimitiveRestart);

            w.Bool(DepthClamp);
            w.Bool(RasterizerDiscard);
            w.U32(PolygonMode);
            w.U32(CullMode);
            w.U32(FrontFace);
            w.Bool(DepthBias);
            w.F32(DepthBiasConstant);
            w.F32(DepthBiasClamp);
            w.F32(DepthBiasSlope);
            w.F32(LineWidth);

            w.U32(Samples);
            w.Bool(SampleShading);
            w.F32(MinSampleShading);
            w.U32(SampleMask);
            w.Bool(AlphaToCoverage);
            w.Bool(AlphaToOne);

            DepthStencilDescription depthStencil = DepthFormat == 0 && StencilFormat == 0 ? null : DepthStencil;
            w.Bool(depthStencil != null);
            if (depthStencil != null)
            {
                w.Bool(depthStencil.DepthTest);
                w.Bool(depthStencil.DepthWrite);
                w.U32(depthStencil.DepthCompareOp);
                w.Bool(depthStencil.DepthBoundsTest);
                w.Bool(depthStencil.StencilTest);
                WriteStencil(w, depthStencil.Front);
                WriteStencil(w, depthStencil.Back);
                w.F32(depthStencil.MinDepthBounds);
                w.F32(depthStencil.MaxDepthBounds);
            }

            w.Bool(LogicOpEnable);
            w.U32(LogicOp);
            w.U32((uint)Attachments.Count);
            foreach (BlendAttachmentDescription a in Attachments)
            {
                w.Bool(a.BlendEnable);
                w.U32(a.SrcColorFactor);
                w.U32(a.DstColorFactor);
                w.U32(a.ColorOp);
                w.U32(a.SrcAlphaFactor);
                w.U32(a.DstAlphaFactor);
                w.U32(a.AlphaOp);
                w.U32(a.WriteMask);
            }
            if (BlendConstants.Length != 4)
                throw new InvalidOperationException("four blend constants");
            foreach (float c in BlendConstants)
                w.F32(c);

            uint[] dynamic = DynamicStates.Distinct().Order().ToArray();
            w.U32((uint)dynamic.Length);
            foreach (uint state in dynamic)
                w.U32(state);
            w.U32(ViewportCount);
            w.U32(ScissorCount);

            w.U32((uint)ColorFormats.Count);
            foreach (uint format in ColorFormats)
                w.U32(format);
            w.U32(DepthFormat);
            w.U32(StencilFormat);
            w.U32(ViewMask);
        }

        private static void WriteStencil(FormatWriter w, StencilOpDescription s)
        {
            w.U32(s.FailOp);
            w.U32(s.PassOp);
            w.U32(s.DepthFailOp);
            w.U32(s.CompareOp);
            w.U32(s.CompareMask);
            w.U32(s.WriteMask);
            w.U32(s.Reference);
        }

        private static StencilOpDescription ReadStencil(ref FormatReader r) =>
            new StencilOpDescription(r.U32(), r.U32(), r.U32(), r.U32(), r.U32(), r.U32(), r.U32());

        internal static GraphicsStateDescription Read(ref FormatReader r)
        {
            var bindings = new VertexBindingDescription[r.Count(12)];
            for (int i = 0; i < bindings.Length; i++)
                bindings[i] = new VertexBindingDescription(r.U32(), r.U32(), r.U32());
            var attributes = new VertexAttributeDescription[r.Count(16)];
            for (int i = 0; i < attributes.Length; i++)
                attributes[i] = new VertexAttributeDescription(r.U32(), r.U32(), r.U32(), r.U32());
            uint topology = r.U32();
            bool restart = r.Bool();
            bool clamp = r.Bool(), discard = r.Bool();
            uint polygon = r.U32(), cull = r.U32(), front = r.U32();
            bool bias = r.Bool();
            float biasConstant = r.F32(), biasClamp = r.F32(), biasSlope = r.F32(), lineWidth = r.F32();
            uint samples = r.U32();
            bool sampleShading = r.Bool();
            float minSampleShading = r.F32();
            uint sampleMask = r.U32();
            bool alphaToCoverage = r.Bool(), alphaToOne = r.Bool();
            DepthStencilDescription depthStencil = null;
            if (r.Bool())
            {
                bool test = r.Bool(), write = r.Bool();
                uint compare = r.U32();
                bool boundsTest = r.Bool(), stencilTest = r.Bool();
                StencilOpDescription stencilFront = ReadStencil(ref r), stencilBack = ReadStencil(ref r);
                float minBounds = r.F32(), maxBounds = r.F32();
                depthStencil = new DepthStencilDescription
                {
                    DepthTest = test, DepthWrite = write, DepthCompareOp = compare, DepthBoundsTest = boundsTest, StencilTest = stencilTest,
                    Front = stencilFront, Back = stencilBack, MinDepthBounds = minBounds, MaxDepthBounds = maxBounds,
                };
            }
            bool logicOpEnable = r.Bool();
            uint logicOp = r.U32();
            var attachments = new BlendAttachmentDescription[r.Count(29)];
            for (int i = 0; i < attachments.Length; i++)
                attachments[i] = new BlendAttachmentDescription(r.Bool(), r.U32(), r.U32(), r.U32(), r.U32(), r.U32(), r.U32(), r.U32());
            float[] constants = [r.F32(), r.F32(), r.F32(), r.F32()];
            var dynamic = new uint[r.Count(4)];
            for (int i = 0; i < dynamic.Length; i++)
                dynamic[i] = r.U32();
            uint viewports = r.U32(), scissors = r.U32();
            var formats = new uint[r.Count(4)];
            for (int i = 0; i < formats.Length; i++)
                formats[i] = r.U32();
            uint depthFormat = r.U32(), stencilFormat = r.U32(), viewMask = r.U32();
            return new GraphicsStateDescription
            {
                VertexBindings = bindings, VertexAttributes = attributes, Topology = topology, PrimitiveRestart = restart,
                DepthClamp = clamp, RasterizerDiscard = discard, PolygonMode = polygon, CullMode = cull, FrontFace = front,
                DepthBias = bias, DepthBiasConstant = biasConstant, DepthBiasClamp = biasClamp, DepthBiasSlope = biasSlope, LineWidth = lineWidth,
                Samples = samples, SampleShading = sampleShading, MinSampleShading = minSampleShading, SampleMask = sampleMask,
                AlphaToCoverage = alphaToCoverage, AlphaToOne = alphaToOne, DepthStencil = depthStencil,
                LogicOpEnable = logicOpEnable, LogicOp = logicOp, Attachments = attachments, BlendConstants = constants,
                DynamicStates = dynamic, ViewportCount = viewports, ScissorCount = scissors,
                ColorFormats = formats, DepthFormat = depthFormat, StencilFormat = stencilFormat, ViewMask = viewMask,
            };
        }
    }
}

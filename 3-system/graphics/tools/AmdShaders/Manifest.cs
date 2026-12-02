using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using OsNet.Drivers.Amd.Shaders;
using Vortice.Vulkan;

namespace OsNet.Tools.AmdShaders;

/// <summary>A pipeline of pipelines.txt: its name, its description, and each stage's SPIR-V.</summary>
internal sealed record ManifestPipeline(string Name, PipelineDescription Description, IReadOnlyDictionary<uint, uint[]> Spirv);

/// <summary>Reads pipelines.txt (its header documents the lines), with the SPIR-V from <see cref="SpirvSource"/>.</summary>
internal static class Manifest
{
    public static List<ManifestPipeline> Read(string path, SpirvSource spirv)
    {
        var pipelines = new List<ManifestPipeline>();
        var builders = new Dictionary<string, Builder>();
        var samplers = new Dictionary<string, SamplerDescription>();
        Builder current = null;
        int lineNumber = 0;
        foreach (string raw in File.ReadLines(path))
        {
            lineNumber++;
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            try
            {
                switch (words[0])
                {
                    case "pipeline":
                        Expect(words, 3);
                        Finish();
                        current = new Builder(words[1], words[2] switch
                        {
                            "compute" => PipelineKind.Compute,
                            "graphics" => PipelineKind.Graphics,
                            _ => throw new FormatException($"pipeline kind '{words[2]}'"),
                        });
                        if (!builders.TryAdd(current.Name, current))
                            throw new FormatException($"a second pipeline named {current.Name}");
                        break;
                    case "sampler":
                        samplers[words[1]] = Sampler(words.Skip(2));
                        break;
                    default:
                        if (current == null)
                            throw new FormatException($"'{words[0]}' before the first pipeline");
                        current.Line(words, builders, samplers, spirv);
                        break;
                }
            }
            catch (Exception e) when (e is FormatException or ArgumentException or KeyNotFoundException)
            {
                throw new FormatException($"{path}:{lineNumber}: {e.Message}", e);
            }
        }
        Finish();
        return pipelines;

        void Finish()
        {
            if (current != null)
                pipelines.Add(current.Build());
        }
    }

    private static void Expect(string[] words, int count)
    {
        if (words.Length != count)
            throw new FormatException($"'{words[0]}' takes {count - 1} words");
    }

    /// <summary>One member by its name (a number or a list is refused).</summary>
    internal static T Parse<T>(string name) where T : struct, Enum =>
        name.Length > 0 && char.IsLetter(name[0]) && !name.Contains(',') && Enum.TryParse(name, ignoreCase: false, out T value)
            ? value
            : throw new FormatException($"no {typeof(T).Name} named '{name}'");

    private static uint Flags<T>(string names) where T : struct, Enum =>
        names.Split('|').Aggregate(0u, (all, name) => all | Convert.ToUInt32(Parse<T>(name), CultureInfo.InvariantCulture));

    private static uint Value<T>(string name) where T : struct, Enum => Convert.ToUInt32(Parse<T>(name), CultureInfo.InvariantCulture);

    private static SamplerDescription Sampler(IEnumerable<string> fields)
    {
        var sampler = new SamplerDescription();
        foreach (string field in fields)
        {
            string[] pair = field.Split('=', 2);
            if (pair.Length != 2)
                throw new FormatException($"sampler field '{field}' is not KEY=VALUE");
            string v = pair[1];
            sampler = pair[0] switch
            {
                "MagFilter" => sampler with { MagFilter = Value<VkFilter>(v) },
                "MinFilter" => sampler with { MinFilter = Value<VkFilter>(v) },
                "MipmapMode" => sampler with { MipmapMode = Value<VkSamplerMipmapMode>(v) },
                "AddressModeU" => sampler with { AddressModeU = Value<VkSamplerAddressMode>(v) },
                "AddressModeV" => sampler with { AddressModeV = Value<VkSamplerAddressMode>(v) },
                "AddressModeW" => sampler with { AddressModeW = Value<VkSamplerAddressMode>(v) },
                "MipLodBias" => sampler with { MipLodBias = float.Parse(v, CultureInfo.InvariantCulture) },
                "MaxAnisotropy" => sampler with { AnisotropyEnable = true, MaxAnisotropy = float.Parse(v, CultureInfo.InvariantCulture) },
                "CompareOp" => sampler with { CompareEnable = true, CompareOp = Value<VkCompareOp>(v) },
                "MinLod" => sampler with { MinLod = float.Parse(v, CultureInfo.InvariantCulture) },
                "MaxLod" => sampler with { MaxLod = float.Parse(v, CultureInfo.InvariantCulture) },
                "BorderColor" => sampler with { BorderColor = Value<VkBorderColor>(v) },
                "Unnormalized" => sampler with { UnnormalizedCoordinates = bool.Parse(v) },
                _ => throw new FormatException($"no sampler field '{pair[0]}'"),
            };
        }
        return sampler;
    }

    private sealed class Builder(string name, PipelineKind kind)
    {
        public string Name { get; } = name;
        private readonly PipelineKind _kind = kind;
        private readonly List<ShaderStageDescription> _stages = [];
        private readonly Dictionary<uint, uint[]> _spirv = [];
        private List<DescriptorSetLayoutDescription> _sets = [];
        private List<PushConstantRangeDescription> _push = [];
        private List<VertexBindingDescription> _vertexBindings = [];
        private List<VertexAttributeDescription> _vertexAttributes = [];
        private List<uint> _colors = [];
        private List<BlendAttachmentDescription> _blends = [];
        private uint _depthFormat;
        private DepthStencilDescription _depthStencil;

        public void Line(string[] words, Dictionary<string, Builder> earlier, Dictionary<string, SamplerDescription> samplers, SpirvSource spirv)
        {
            switch (words[0])
            {
                case "from":
                    Expect(words, 2);
                    Builder from = earlier.TryGetValue(words[1], out Builder b) && b != this ? b : throw new FormatException($"no earlier pipeline {words[1]}");
                    if (from._kind != _kind)
                        throw new FormatException($"{words[1]} is another kind of pipeline");
                    _sets = [.. from._sets];
                    _push = [.. from._push];
                    _vertexBindings = [.. from._vertexBindings];
                    _vertexAttributes = [.. from._vertexAttributes];
                    _colors = [.. from._colors];
                    _blends = [.. from._blends];
                    _depthFormat = from._depthFormat;
                    _depthStencil = from._depthStencil;
                    break;
                case "shader":
                {
                    uint stage = Value<VkShaderStageFlags>(words[1]);
                    string[] source = words[2].Split(':', 2);
                    if (source.Length != 2)
                        throw new FormatException($"shader source '{words[2]}' is not ASSEMBLY:FIELD");
                    uint[] code = spirv.Get(source[0], source[1]);
                    var constants = new List<SpecializationConstant>();
                    foreach (string constant in words.Skip(3))
                    {
                        string[] pair = constant.Split('=', 2);
                        uint value = uint.Parse(pair[1], CultureInfo.InvariantCulture);
                        constants.Add(new SpecializationConstant(uint.Parse(pair[0], CultureInfo.InvariantCulture), BitConverter.GetBytes(value)));
                    }
                    if (!_spirv.TryAdd(stage, code))
                        throw new FormatException($"a second {words[1]} shader");
                    _stages.Add(new ShaderStageDescription
                    {
                        Stage = stage, SpirvSha256 = ShaderStageDescription.HashSpirv(code), SpirvWords = (uint)code.Length, Specialization = constants,
                    });
                    break;
                }
                case "set":
                    _sets.Add(new DescriptorSetLayoutDescription
                    {
                        Bindings = words.Skip(1).Select(word =>
                        {
                            string[] parts = word.Split(':');
                            if (parts.Length is < 3 or > 4)
                                throw new FormatException($"binding '{word}' is not B:TYPE:STAGES[:SAMPLER]");
                            return new DescriptorBindingDescription
                            {
                                Binding = uint.Parse(parts[0], CultureInfo.InvariantCulture),
                                Type = Value<VkDescriptorType>(parts[1]),
                                Count = 1,
                                Stages = Flags<VkShaderStageFlags>(parts[2]),
                                ImmutableSamplers = parts.Length == 4 ? [samplers[parts[3]]] : [],
                            };
                        }).ToList(),
                    });
                    break;
                case "push":
                    Expect(words, 4);
                    _push.Add(new PushConstantRangeDescription
                    {
                        Stages = Flags<VkShaderStageFlags>(words[1]),
                        Offset = uint.Parse(words[2], CultureInfo.InvariantCulture),
                        Size = uint.Parse(words[3], CultureInfo.InvariantCulture),
                    });
                    break;
                case "vertex-binding":
                    Expect(words, 4);
                    _vertexBindings.Add(new VertexBindingDescription(uint.Parse(words[1], CultureInfo.InvariantCulture), uint.Parse(words[2], CultureInfo.InvariantCulture),
                        Value<VkVertexInputRate>(words[3])));
                    break;
                case "vertex-attribute":
                    Expect(words, 5);
                    _vertexAttributes.Add(new VertexAttributeDescription(uint.Parse(words[1], CultureInfo.InvariantCulture), uint.Parse(words[2], CultureInfo.InvariantCulture),
                        Value<VkFormat>(words[3]), uint.Parse(words[4], CultureInfo.InvariantCulture)));
                    break;
                case "color":
                    Expect(words, 2);
                    _colors = [Value<VkFormat>(words[1])];
                    break;
                case "blend":
                    Expect(words, 7);
                    _blends = [new BlendAttachmentDescription(true, Value<VkBlendFactor>(words[1]), Value<VkBlendFactor>(words[2]), Value<VkBlendOp>(words[3]),
                        Value<VkBlendFactor>(words[4]), Value<VkBlendFactor>(words[5]), Value<VkBlendOp>(words[6]), (uint)VkColorComponentFlags.All)];
                    break;
                case "depth":
                    Expect(words, 3);
                    _depthFormat = Value<VkFormat>(words[1]);
                    bool tested = words[2] switch
                    {
                        "test" => true,
                        "notest" => false,
                        _ => throw new FormatException($"depth '{words[2]}' is not test or notest"),
                    };
                    // GraphicsPipelines.Create's state: less, written when tested, depth bounds 0..1.
                    _depthStencil = new DepthStencilDescription { DepthTest = tested, DepthWrite = tested, DepthCompareOp = (uint)VkCompareOp.Less, MaxDepthBounds = 1 };
                    break;
                default:
                    throw new FormatException($"unknown line '{words[0]}'");
            }
        }

        public ManifestPipeline Build()
        {
            if (_kind == PipelineKind.Compute ? !_spirv.ContainsKey((uint)VkShaderStageFlags.Compute) || _spirv.Count != 1
                    : !_spirv.ContainsKey((uint)VkShaderStageFlags.Vertex) || !_spirv.ContainsKey((uint)VkShaderStageFlags.Fragment) || _spirv.Count != 2)
                throw new FormatException($"{Name}: a compute pipeline has one compute shader, a graphics one a vertex and a fragment shader");
            GraphicsStateDescription graphics = null;
            if (_kind == PipelineKind.Graphics)
            {
                if (_colors.Count != 1)
                    throw new FormatException($"{Name}: one colour attachment");
                graphics = new GraphicsStateDescription
                {
                    VertexBindings = _vertexBindings,
                    VertexAttributes = _vertexAttributes,
                    Topology = (uint)VkPrimitiveTopology.TriangleList,
                    PolygonMode = (uint)VkPolygonMode.Fill,
                    CullMode = (uint)VkCullModeFlags.None,
                    FrontFace = (uint)VkFrontFace.CounterClockwise,
                    LineWidth = 1,
                    Samples = (uint)VkSampleCountFlags.Count1,
                    DepthStencil = _depthStencil,
                    Attachments = _blends.Count != 0 ? _blends : [new BlendAttachmentDescription(false, 0, 0, 0, 0, 0, 0, (uint)VkColorComponentFlags.All)],
                    DynamicStates = [(uint)VkDynamicState.Viewport, (uint)VkDynamicState.Scissor],
                    ColorFormats = _colors,
                    DepthFormat = _depthFormat,
                };
            }
            var description = new PipelineDescription
            {
                Kind = _kind,
                Stages = _stages,
                SetLayouts = _sets,
                PushConstantRanges = _push,
                Graphics = graphics,
            };
            return new ManifestPipeline(Name, description, _spirv);
        }
    }
}

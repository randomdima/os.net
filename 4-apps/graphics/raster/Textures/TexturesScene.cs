using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>quad.vert's and quad.frag's push constants.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct QuadPush
{
    public float X0, Y0, X1, Y1;
    public float ScaleU, ScaleV;
    public float OffsetU, OffsetV;
    public int Source;
}

/// <summary>
/// Three textured quads (Tech-Debt.md S38): a 4x4 palette uploaded once through a staging buffer with padded rows
/// (vkCmdCopyBufferToImage), magnified through a combined image sampler (linear, clamped) and tiled through a sampled
/// image and a separate sampler (nearest, repeated, scrolling); and a 64x64 image a compute shader fills once as a
/// storage image, sampled in the GENERAL layout through a combined image sampler whose sampler is immutable.
/// </summary>
internal sealed unsafe class TexturesScene : IScene
{
    private const VkFormat TextureFormat = VkFormat.R8G8B8A8Unorm;
    private const int PaletteSize = 4, PaletteRowTexels = 8, PatternSize = 64;
    private const double ScrollPerSecond = 0.125;

    /// <summary>The palette's texels as red, green, blue; alpha is opaque.</summary>
    private static readonly uint[] Palette =
    [
        0xE03C31, 0xF2A900, 0x2E8B57, 0x1F4E79,
        0xFFFFFF, 0x101010, 0x7F7F7F, 0xC71585,
        0x00A3AD, 0x8B4513, 0xADFF2F, 0x4B0082,
        0xFF7F50, 0x40E0D0, 0x9ACD32, 0x000080,
    ];

    private static readonly float[] Background = [0x18 / 255f, 0x18 / 255f, 0x20 / 255f];

    /// <summary>The quads: magnified, tiled twice (scrolling), and the pattern.</summary>
    private static readonly QuadPush[] Quads =
    [
        new QuadPush { X0 = -0.95f, Y0 = -0.5f, X1 = -0.35f, Y1 = 0.5f, ScaleU = 1, ScaleV = 1, Source = 0 },
        new QuadPush { X0 = -0.3f, Y0 = -0.5f, X1 = 0.3f, Y1 = 0.5f, ScaleU = 2, ScaleV = 2, Source = 1 },
        new QuadPush { X0 = 0.35f, Y0 = -0.5f, X1 = 0.95f, Y1 = 0.5f, ScaleU = 1, ScaleV = 1, Source = 2 },
    ];

    private readonly Gpu _gpu;
    private readonly GpuImage _palette, _pattern;
    private readonly VkSampler _linear, _nearestRepeat;
    private readonly VkDescriptorSetLayout _setLayout, _storageLayout;
    private readonly VkDescriptorPool _pool;
    private readonly VkDescriptorSet _set;
    private readonly QuadPush[] _quads = (QuadPush[])Quads.Clone();

    public TexturesScene(Gpu gpu, VkFormat format)
    {
        _gpu = gpu;
        _palette = new GpuImage(gpu, new VkExtent2D(PaletteSize, PaletteSize), TextureFormat, VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color);
        _pattern = new GpuImage(gpu, new VkExtent2D(PatternSize, PatternSize), TextureFormat, VkImageUsageFlags.Storage | VkImageUsageFlags.Sampled, VkImageAspectFlags.Color);
        _linear = Sampler(gpu, VkFilter.Linear, VkSamplerAddressMode.ClampToEdge);
        _nearestRepeat = Sampler(gpu, VkFilter.Nearest, VkSamplerAddressMode.Repeat);

        VkSampler immutable = _linear;
        VkShaderStageFlags fragment = VkShaderStageFlags.Fragment;
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[4];
        bindings[0] = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 1, stageFlags = fragment };
        bindings[1] = new VkDescriptorSetLayoutBinding { binding = 1, descriptorType = VkDescriptorType.SampledImage, descriptorCount = 1, stageFlags = fragment };
        bindings[2] = new VkDescriptorSetLayoutBinding { binding = 2, descriptorType = VkDescriptorType.Sampler, descriptorCount = 1, stageFlags = fragment };
        bindings[3] = new VkDescriptorSetLayoutBinding { binding = 3, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 1, stageFlags = fragment, pImmutableSamplers = &immutable };
        _setLayout = SetLayout(gpu, bindings, 4);
        var storageBinding = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.StorageImage, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
        _storageLayout = SetLayout(gpu, &storageBinding, 1);

        VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[4];
        sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = 2 };
        sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = 1 };
        sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = 1 };
        sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 1 };
        var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 2, poolSizeCount = 4, pPoolSizes = sizes };
        VkDescriptorPool pool;
        Gpu.Check(gpu.Api.vkCreateDescriptorPool(&poolInfo, null, &pool), "vkCreateDescriptorPool");
        _pool = pool;
        _set = AllocateSet(_setLayout);
        VkDescriptorSet storageSet = AllocateSet(_storageLayout);
        WriteDescriptors(storageSet);

        var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, size = (uint)sizeof(QuadPush) };
        VkDescriptorSetLayout setLayout = _setLayout;
        var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &range };
        VkPipelineLayout layout;
        Gpu.Check(gpu.Api.vkCreatePipelineLayout(&layoutInfo, null, &layout), "vkCreatePipelineLayout");
        Layout = layout;
        var vertexInput = new VkPipelineVertexInputStateCreateInfo();
        var opaque = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
        Pipeline = GraphicsPipelines.Create(gpu, layout, Shaders.QuadVert, Shaders.QuadFrag, &vertexInput, opaque, format);

        Prepare(storageSet);
    }

    public VkPipelineLayout Layout { get; }
    public VkPipeline Pipeline { get; }
    public ImageWrite Written => ImageWrite.ColourAttachment;
    public string Checked => "the first frame shows the palette filtered, tiled and the pattern sampled where they belong";

    private static VkSampler Sampler(Gpu gpu, VkFilter filter, VkSamplerAddressMode address)
    {
        var info = new VkSamplerCreateInfo
        {
            magFilter = filter,
            minFilter = filter,
            mipmapMode = VkSamplerMipmapMode.Nearest,
            addressModeU = address,
            addressModeV = address,
            addressModeW = address,
            maxLod = 0,
            borderColor = VkBorderColor.FloatOpaqueBlack,
        };
        VkSampler sampler;
        Gpu.Check(gpu.Api.vkCreateSampler(&info, null, &sampler), "vkCreateSampler");
        return sampler;
    }

    private static VkDescriptorSetLayout SetLayout(Gpu gpu, VkDescriptorSetLayoutBinding* bindings, uint count)
    {
        var info = new VkDescriptorSetLayoutCreateInfo { bindingCount = count, pBindings = bindings };
        VkDescriptorSetLayout layout;
        Gpu.Check(gpu.Api.vkCreateDescriptorSetLayout(&info, null, &layout), "vkCreateDescriptorSetLayout");
        return layout;
    }

    private VkDescriptorSet AllocateSet(VkDescriptorSetLayout layout)
    {
        var info = new VkDescriptorSetAllocateInfo { descriptorPool = _pool, descriptorSetCount = 1, pSetLayouts = &layout };
        VkDescriptorSet set;
        Gpu.Check(_gpu.Api.vkAllocateDescriptorSets(&info, &set), "vkAllocateDescriptorSets");
        return set;
    }

    /// <summary>The sampled set's four bindings (the immutable sampler's sampler member left null) and the compute shader's storage image.</summary>
    private void WriteDescriptors(VkDescriptorSet storageSet)
    {
        VkDescriptorImageInfo* images = stackalloc VkDescriptorImageInfo[5];
        images[0] = new VkDescriptorImageInfo { sampler = _linear, imageView = _palette.View, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        images[1] = new VkDescriptorImageInfo { imageView = _palette.View, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        images[2] = new VkDescriptorImageInfo { sampler = _nearestRepeat };
        images[3] = new VkDescriptorImageInfo { imageView = _pattern.View, imageLayout = VkImageLayout.General };
        images[4] = new VkDescriptorImageInfo { imageView = _pattern.View, imageLayout = VkImageLayout.General };
        VkDescriptorType[] types = [VkDescriptorType.CombinedImageSampler, VkDescriptorType.SampledImage, VkDescriptorType.Sampler, VkDescriptorType.CombinedImageSampler];
        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[5];
        for (int i = 0; i < 4; i++)
            writes[i] = new VkWriteDescriptorSet { dstSet = _set, dstBinding = (uint)i, descriptorCount = 1, descriptorType = types[i], pImageInfo = &images[i] };
        writes[4] = new VkWriteDescriptorSet { dstSet = storageSet, dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.StorageImage, pImageInfo = &images[4] };
        _gpu.Api.vkUpdateDescriptorSets(5, writes, 0, null);
    }

    /// <summary>Uploads the palette and runs the pattern's compute shader, once, waiting for both.</summary>
    private void Prepare(VkDescriptorSet storageSet)
    {
        using GpuBuffer staging = _gpu.CreateBuffer(PaletteRowTexels * PaletteSize * 4, hostVisible: true, VkBufferUsageFlags.TransferSrc);
        Span<uint> texels = staging.As<uint>();
        texels.Fill(0xDEADBEEF);                                // the padding: never copied
        for (int y = 0; y < PaletteSize; y++)
        {
            for (int x = 0; x < PaletteSize; x++)
                texels[y * PaletteRowTexels + x] = Rgba(Palette[y * PaletteSize + x]);
        }

        VkPipelineLayout computeLayout;
        VkDescriptorSetLayout storageLayout = _storageLayout;
        var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &storageLayout };
        Gpu.Check(_gpu.Api.vkCreatePipelineLayout(&layoutInfo, null, &computeLayout), "vkCreatePipelineLayout");
        VkShaderModule module;
        fixed (uint* code = Shaders.Pattern)
        {
            var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)(Shaders.Pattern.Length * 4), pCode = code };
            Gpu.Check(_gpu.Api.vkCreateShaderModule(&moduleInfo, null, &module), "vkCreateShaderModule");
        }
        VkPipeline compute;
        fixed (byte* main = "main\0"u8)
        {
            var info = new VkComputePipelineCreateInfo
            {
                stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = main },
                layout = computeLayout,
                basePipelineIndex = -1,
            };
            Gpu.Check(_gpu.Api.vkCreateComputePipelines(VkPipelineCache.Null, 1, &info, null, &compute), "vkCreateComputePipelines");
        }
        _gpu.Api.vkDestroyShaderModule(module, null);

        using CommandRecorder recorder = _gpu.CreateRecorder();
        recorder.Begin();
        VkCommandBuffer commands = recorder.Buffer;
        Barriers.Image(_gpu, commands, _palette.Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
            VkPipelineStageFlags2.None, VkAccessFlags2.None, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
        var region = new VkBufferImageCopy
        {
            bufferRowLength = PaletteRowTexels,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(PaletteSize, PaletteSize, 1),
        };
        _gpu.Api.vkCmdCopyBufferToImage(commands, staging.Buffer, _palette.Image, VkImageLayout.TransferDstOptimal, 1, &region);
        Barriers.Image(_gpu, commands, _palette.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);

        Barriers.Image(_gpu, commands, _pattern.Image, VkImageLayout.Undefined, VkImageLayout.General,
            VkPipelineStageFlags2.None, VkAccessFlags2.None, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
        _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, compute);
        _gpu.Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Compute, computeLayout, 0, 1, &storageSet, 0, null);
        _gpu.Api.vkCmdDispatch(commands, PatternSize / 8, PatternSize / 8, 1);
        Barriers.Image(_gpu, commands, _pattern.Image, VkImageLayout.General, VkImageLayout.General,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
        recorder.End();
        recorder.SubmitAndWait();

        _gpu.Api.vkDestroyPipeline(compute, null);
        _gpu.Api.vkDestroyPipelineLayout(computeLayout, null);
    }

    /// <summary>0xRRGGBB as an R8G8B8A8 texel in memory, opaque.</summary>
    private static uint Rgba(uint rgb) => 0xFF000000 | (rgb & 0xFF) << 16 | (rgb & 0xFF00) | (rgb >> 16 & 0xFF);

    public void Advance(long frame, double seconds)
    {
        double scroll = seconds * ScrollPerSecond;
        _quads[1].OffsetU = (float)(scroll - Math.Floor(scroll));
    }

    public void Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkExtent2D extent)
    {
        Barriers.Image(_gpu, commands, image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        var colour = new VkRenderingAttachmentInfo
        {
            imageView = view,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue(Background[0], Background[1], Background[2], 1),
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &colour,
        };
        _gpu.Api.vkCmdBeginRendering(commands, &rendering);
        GraphicsPipelines.SetViewport(_gpu, commands, extent);
        _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, Pipeline);
        VkDescriptorSet set = _set;
        _gpu.Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Graphics, Layout, 0, 1, &set, 0, null);
        fixed (QuadPush* quads = _quads)
        {
            for (int i = 0; i < _quads.Length; i++)
            {
                _gpu.Api.vkCmdPushConstants(commands, Layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, (uint)sizeof(QuadPush), &quads[i]);
                _gpu.Api.vkCmdDraw(commands, 6, 1, 0, 0);
            }
        }
        _gpu.Api.vkCmdEndRendering(commands);
    }

    // ---- the check: probes compared with the same sampling done on the CPU ----

    /// <summary>A texel of the palette or the pattern as red, green, blue (0-255).</summary>
    private static (float R, float G, float B) Texel(int source, int x, int y)
    {
        if (source == 2)
        {
            float blue = ((x / 8 + y / 8) & 1) == 0 ? 255 : 64;
            return (x * 4, y * 4, blue);
        }
        uint rgb = Palette[y * PaletteSize + x];
        return (rgb >> 16 & 0xFF, rgb >> 8 & 0xFF, rgb & 0xFF);
    }

    /// <summary>What quad <paramref name="quad"/> shows at texture coordinates (u, v), as its sampler filters and addresses them.</summary>
    private static (float R, float G, float B) Sample(QuadPush quad, float u, float v)
    {
        int size = quad.Source == 2 ? PatternSize : PaletteSize;
        if (quad.Source == 1)
        {
            int x = (int)Math.Floor(u * size), y = (int)Math.Floor(v * size);
            return Texel(1, ((x % size) + size) % size, ((y % size) + size) % size);
        }
        float tx = u * size - 0.5f, ty = v * size - 0.5f;
        int x0 = (int)Math.Floor(tx), y0 = (int)Math.Floor(ty);
        float fx = tx - x0, fy = ty - y0;
        (float R, float G, float B) At(int x, int y) => Texel(quad.Source, Math.Clamp(x, 0, size - 1), Math.Clamp(y, 0, size - 1));
        (float R, float G, float B) a = At(x0, y0), b = At(x0 + 1, y0), c = At(x0, y0 + 1), d = At(x0 + 1, y0 + 1);
        float Mix(float p, float q, float r, float s) => (p * (1 - fx) + q * fx) * (1 - fy) + (r * (1 - fx) + s * fx) * fy;
        return (Mix(a.R, b.R, c.R, d.R), Mix(a.G, b.G, c.G, d.G), Mix(a.B, b.B, c.B, d.B));
    }

    /// <summary>Probe points of each quad, as fractions of its width and height: texel centres, edges between texels, corners.</summary>
    private static readonly (float X, float Y)[] Probes =
    [
        (0.125f, 0.125f), (0.375f, 0.625f), (0.5f, 0.5f), (0.25f, 0.5f), (0.62f, 0.31f), (0.875f, 0.875f), (0.07f, 0.93f), (0.45f, 0.2f),
    ];

    public int Check(ReadOnlySpan<uint> pixels, int width, int height)
    {
        int failures = 0;
        uint background = (uint)MathF.Round(Background[0] * 255) << 16 | (uint)MathF.Round(Background[1] * 255) << 8 | (uint)MathF.Round(Background[2] * 255);
        foreach ((int X, int Y) at in new[] { (0, 0), (width - 1, height - 1), (width / 2, 2) })
        {
            if (!Near(pixels[at.Y * width + at.X], (background >> 16, background >> 8 & 0xFF, background & 0xFF), 2))
                failures += Fail("the background is not cleared", at, pixels[at.Y * width + at.X]);
        }
        foreach (QuadPush quad in _quads)
        {
            // The pixel whose centre is nearest each probe, and what the quad maps that centre to.
            float left = (quad.X0 + 1) * 0.5f * width, right = (quad.X1 + 1) * 0.5f * width;
            float top = (quad.Y0 + 1) * 0.5f * height, bottom = (quad.Y1 + 1) * 0.5f * height;
            foreach ((float X, float Y) probe in Probes)
            {
                int px = (int)(left + probe.X * (right - left)), py = (int)(top + probe.Y * (bottom - top));
                float s = (px + 0.5f - left) / (right - left), t = (py + 0.5f - top) / (bottom - top);
                float u = s * quad.ScaleU + quad.OffsetU, v = t * quad.ScaleV + quad.OffsetV;
                (float R, float G, float B) expected = Sample(quad, u, v);
                uint pixel = pixels[py * width + px];
                bool matches = quad.Source == 1
                    // Nearest: exact, but a centre within a hair of a texel edge may round to either side.
                    ? Near(pixel, Rounded(expected), 0) || Near(pixel, Rounded(Sample(quad, u - Hair, v - Hair)), 0) || Near(pixel, Rounded(Sample(quad, u + Hair, v + Hair)), 0)
                      || Near(pixel, Rounded(Sample(quad, u - Hair, v + Hair)), 0) || Near(pixel, Rounded(Sample(quad, u + Hair, v - Hair)), 0)
                    // Linear filtering at the GPU's sub-texel precision (8 bits at least) moves a value by up to a few steps.
                    : Near(pixel, Rounded(expected), 4);
                if (!matches)
                    failures += Fail($"quad {quad.Source} does not sample as expected (#{(int)MathF.Round(expected.R):x2}{(int)MathF.Round(expected.G):x2}{(int)MathF.Round(expected.B):x2})",
                        (px, py), pixel);
            }
        }
        return failures;
    }

    /// <summary>Texture coordinates well below a pixel's footprint at any of the quads' sizes.</summary>
    private const float Hair = 1e-3f;

    private static (uint R, uint G, uint B) Rounded((float R, float G, float B) colour)
        => ((uint)MathF.Round(colour.R), (uint)MathF.Round(colour.G), (uint)MathF.Round(colour.B));

    private static bool Near(uint pixel, (uint R, uint G, uint B) expected, int tolerance)
        => Math.Abs((int)(pixel >> 16 & 0xFF) - (int)expected.R) <= tolerance && Math.Abs((int)(pixel >> 8 & 0xFF) - (int)expected.G) <= tolerance
           && Math.Abs((int)(pixel & 0xFF) - (int)expected.B) <= tolerance;

    private static int Fail(string what, (int X, int Y) at, uint pixel)
    {
        Console.WriteLine($"textures: {what} at ({at.X}, {at.Y}): #{pixel & 0xFFFFFF:x6}");
        return 1;
    }

    public void Dispose()
    {
        _gpu.Api.vkDestroyPipeline(Pipeline, null);
        _gpu.Api.vkDestroyPipelineLayout(Layout, null);
        _gpu.Api.vkDestroyDescriptorPool(_pool, null);
        _gpu.Api.vkDestroyDescriptorSetLayout(_storageLayout, null);
        _gpu.Api.vkDestroyDescriptorSetLayout(_setLayout, null);
        _gpu.Api.vkDestroySampler(_nearestRepeat, null);
        _gpu.Api.vkDestroySampler(_linear, null);
        _pattern.Dispose();
        _palette.Dispose();
    }
}

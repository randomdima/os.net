using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>cube.vert's push constants.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CubesFrame
{
    /// <summary>World to clip space; System.Numerics' row-vector matrix is the column-major one GLSL multiplies from the left.</summary>
    public Matrix4x4 ViewProjection;
    public float Angle;
    public float Tilt;
}

/// <summary>
/// Four cubes turning about their centres, drawn in depth by one indexed, instanced draw, with a translucent band blended
/// over them by a second pipeline. The red cube is in front of the larger green one, which the draw puts after it, so
/// only the depth test keeps red in front.
/// </summary>
internal sealed unsafe class CubesScene : IScene
{
    private const VkFormat DepthFormat = VkFormat.D32Sfloat;
    private const double TurnsPerSecond = 0.15;
    private const int IndexCount = 36;

    /// <summary>Per instance: centre x, y, z, half the edge, then red, green, blue.</summary>
    private static readonly float[] Instances =
    [
        0.0f, 0.0f, 0.9f, 0.45f, 0.9f, 0.15f, 0.1f,
        0.0f, 0.1f, -1.4f, 0.95f, 0.15f, 0.75f, 0.25f,
        1.7f, 0.25f, -0.4f, 0.45f, 0.2f, 0.4f, 0.95f,
        -1.7f, 0.25f, -0.4f, 0.45f, 0.95f, 0.75f, 0.1f,
    ];
    private const int InstanceFloats = 7;

    /// <summary>The clear colour, and band.frag's colour and alpha.</summary>
    private static readonly Vector3 Background = new(0x10 / 255f, 0x12 / 255f, 0x1C / 255f);
    private static readonly Vector4 Band = new(1.0f, 0.9f, 0.4f, 0.5f);

    /// <summary>A point inside the band (band.vert's corners) where only the background is beneath it, in normalised device coordinates.</summary>
    private static readonly Vector2 BandProbe = new(-0.85f, 0.7f);

    private static readonly Vector3 Eye = new(0, 1.2f, 4.5f);

    private readonly Gpu _gpu;
    private readonly GpuBuffer _vertices, _instances, _indices;
    private GpuImage _depth;
    private CubesFrame _frame = new CubesFrame { Tilt = 0.45f };

    public CubesScene(Gpu gpu, VkFormat format)
    {
        _gpu = gpu;
        (float[] vertices, ushort[] indices) = Cube();
        _vertices = gpu.CreateBuffer((ulong)(vertices.Length * sizeof(float)), hostVisible: true, VkBufferUsageFlags.VertexBuffer);
        vertices.CopyTo(_vertices.As<float>());
        _instances = gpu.CreateBuffer((ulong)(Instances.Length * sizeof(float)), hostVisible: true, VkBufferUsageFlags.VertexBuffer);
        Instances.CopyTo(_instances.As<float>());
        _indices = gpu.CreateBuffer((ulong)(indices.Length * sizeof(ushort)), hostVisible: true, VkBufferUsageFlags.IndexBuffer);
        indices.CopyTo(_indices.As<ushort>());

        var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Vertex, size = (uint)sizeof(CubesFrame) };
        var layoutInfo = new VkPipelineLayoutCreateInfo { pushConstantRangeCount = 1, pPushConstantRanges = &range };
        VkPipelineLayout layout;
        Gpu.Check(gpu.Api.vkCreatePipelineLayout(&layoutInfo, null, &layout), "vkCreatePipelineLayout");
        Layout = layout;

        VkVertexInputBindingDescription* bindings = stackalloc VkVertexInputBindingDescription[2];
        bindings[0] = new VkVertexInputBindingDescription { binding = 0, stride = 6 * sizeof(float), inputRate = VkVertexInputRate.Vertex };
        bindings[1] = new VkVertexInputBindingDescription { binding = 1, stride = InstanceFloats * sizeof(float), inputRate = VkVertexInputRate.Instance };
        VkVertexInputAttributeDescription* attributes = stackalloc VkVertexInputAttributeDescription[4];
        attributes[0] = new VkVertexInputAttributeDescription { location = 0, binding = 0, format = VkFormat.R32G32B32Sfloat, offset = 0 };
        attributes[1] = new VkVertexInputAttributeDescription { location = 1, binding = 0, format = VkFormat.R32G32B32Sfloat, offset = 3 * sizeof(float) };
        attributes[2] = new VkVertexInputAttributeDescription { location = 2, binding = 1, format = VkFormat.R32G32B32A32Sfloat, offset = 0 };
        attributes[3] = new VkVertexInputAttributeDescription { location = 3, binding = 1, format = VkFormat.R32G32B32Sfloat, offset = 4 * sizeof(float) };
        var cubeInput = new VkPipelineVertexInputStateCreateInfo
        {
            vertexBindingDescriptionCount = 2,
            pVertexBindingDescriptions = bindings,
            vertexAttributeDescriptionCount = 4,
            pVertexAttributeDescriptions = attributes,
        };
        var opaque = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
        CubePipeline = GraphicsPipelines.Create(gpu, layout, Shaders.CubeVert, Shaders.CubeFrag, &cubeInput, opaque, format, DepthFormat);

        var bandInput = new VkPipelineVertexInputStateCreateInfo();
        var blended = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = true,
            srcColorBlendFactor = VkBlendFactor.SrcAlpha,
            dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.One,
            dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            alphaBlendOp = VkBlendOp.Add,
            colorWriteMask = VkColorComponentFlags.All,
        };
        BandPipeline = GraphicsPipelines.Create(gpu, layout, Shaders.BandVert, Shaders.BandFrag, &bandInput, blended, format, DepthFormat, depthTest: false);
    }

    public VkPipelineLayout Layout { get; }
    public VkPipeline CubePipeline { get; }
    public VkPipeline BandPipeline { get; }
    public ImageWrite Written => ImageWrite.ColourAttachment;
    public string Checked => "the first frame shows the cubes in depth under the band";

    /// <summary>The 24 corners of a cube from -1 to 1, four per face with the face's normal (x, y, z, then the normal), and its 36 indices.</summary>
    private static (float[] Vertices, ushort[] Indices) Cube()
    {
        var vertices = new List<float>();
        var indices = new List<ushort>();
        Vector3[] axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        for (int axis = 0; axis < 3; axis++)
        {
            Vector3 u = axes[(axis + 1) % 3], v = axes[(axis + 2) % 3];
            foreach (float side in new[] { 1f, -1f })
            {
                Vector3 normal = axes[axis] * side;
                var first = (ushort)(vertices.Count / 6);
                foreach (Vector3 corner in new[] { normal - u - v, normal + u - v, normal + u + v, normal - u + v })
                    vertices.AddRange([corner.X, corner.Y, corner.Z, normal.X, normal.Y, normal.Z]);
                indices.AddRange([first, (ushort)(first + 1), (ushort)(first + 2), first, (ushort)(first + 2), (ushort)(first + 3)]);
            }
        }
        return (vertices.ToArray(), indices.ToArray());
    }

    public void Advance(long frame, double seconds) => _frame.Angle = (float)(seconds * TurnsPerSecond * 2 * Math.PI);

    private static Matrix4x4 ViewProjection(VkExtent2D extent)
    {
        Matrix4x4 projection = Matrix4x4.CreatePerspectiveFieldOfView(50 * MathF.PI / 180, (float)extent.width / extent.height, 0.1f, 20);
        projection.M22 = -projection.M22;                   // Vulkan's clip space has y down
        return Matrix4x4.CreateLookAt(Eye, Vector3.Zero, Vector3.UnitY) * projection;
    }

    public void Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkExtent2D extent)
    {
        if (_depth == null || _depth.Extent.width != extent.width || _depth.Extent.height != extent.height)
        {
            // Only at the first frame or after a swapchain was recreated, which waits for the device: nothing uses the old image.
            _depth?.Dispose();
            _depth = new GpuImage(_gpu, extent, DepthFormat, VkImageUsageFlags.DepthStencilAttachment, VkImageAspectFlags.Depth);
        }
        _frame.ViewProjection = ViewProjection(extent);
        Barriers.Image(_gpu, commands, image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        // The previous frame's depth tests used the same image.
        Barriers.Image(_gpu, commands, _depth.Image, VkImageLayout.Undefined, VkImageLayout.DepthStencilAttachmentOptimal,
            VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentWrite,
            VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
            VkImageAspectFlags.Depth);
        var colour = new VkRenderingAttachmentInfo
        {
            imageView = view,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue(Background.X, Background.Y, Background.Z, 1),
        };
        var depth = new VkRenderingAttachmentInfo
        {
            imageView = _depth.View,
            imageLayout = VkImageLayout.DepthStencilAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.DontCare,
            clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(1, 0) },
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &colour,
            pDepthAttachment = &depth,
        };
        _gpu.Api.vkCmdBeginRendering(commands, &rendering);
        GraphicsPipelines.SetViewport(_gpu, commands, extent);
        _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, CubePipeline);
        VkBuffer* buffers = stackalloc VkBuffer[2] { _vertices.Buffer, _instances.Buffer };
        ulong* offsets = stackalloc ulong[2] { 0, 0 };
        _gpu.Api.vkCmdBindVertexBuffers(commands, 0, 2, buffers, offsets);
        _gpu.Api.vkCmdBindIndexBuffer(commands, _indices.Buffer, 0, VkIndexType.Uint16);
        fixed (CubesFrame* push = &_frame)
            _gpu.Api.vkCmdPushConstants(commands, Layout, VkShaderStageFlags.Vertex, 0, (uint)sizeof(CubesFrame), push);
        _gpu.Api.vkCmdDrawIndexed(commands, IndexCount, (uint)(Instances.Length / InstanceFloats), 0, 0, 0);
        _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, BandPipeline);
        _gpu.Api.vkCmdDraw(commands, 6, 1, 0, 0);
        _gpu.Api.vkCmdEndRendering(commands);
    }

    public int Check(ReadOnlySpan<uint> pixels, int width, int height)
    {
        int failures = 0;
        uint background = Pack(Background);
        foreach ((int X, int Y) corner in new[] { (0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1) })
        {
            if (!Near(pixels[corner.Y * width + corner.X], background, 2))
                failures += Fail("a corner of the frame is not background", corner, pixels[corner.Y * width + corner.X]);
        }
        Vector4 clip = Vector4.Transform(new Vector4(Instances[0], Instances[1], Instances[2], 1), _frame.ViewProjection);
        (int X, int Y) front = Pixel(new Vector2(clip.X / clip.W, clip.Y / clip.W), width, height);
        uint red = pixels[front.Y * width + front.X];
        if (Red(red) < 2 * Green(red) || Red(red) < 2 * Blue(red))
            failures += Fail("the front cube is not in front of the one drawn after it", front, red);
        (int X, int Y) band = Pixel(BandProbe, width, height);
        uint blended = Pack(new Vector3(Band.X, Band.Y, Band.Z) * Band.W + Background * (1 - Band.W));
        if (!Near(pixels[band.Y * width + band.X], blended, 2))
            failures += Fail($"the band is not blended over the background (#{blended & 0xFFFFFF:x6})", band, pixels[band.Y * width + band.X]);
        return failures;
    }

    private static (int X, int Y) Pixel(Vector2 ndc, int width, int height)
        => (Math.Clamp((int)((ndc.X + 1) * 0.5f * width), 0, width - 1), Math.Clamp((int)((ndc.Y + 1) * 0.5f * height), 0, height - 1));

    private static uint Pack(Vector3 colour)
        => (uint)MathF.Round(colour.X * 255) << 16 | (uint)MathF.Round(colour.Y * 255) << 8 | (uint)MathF.Round(colour.Z * 255);

    private static int Red(uint pixel) => (int)(pixel >> 16) & 0xFF;
    private static int Green(uint pixel) => (int)(pixel >> 8) & 0xFF;
    private static int Blue(uint pixel) => (int)pixel & 0xFF;

    private static bool Near(uint a, uint b, int tolerance)
        => Math.Abs(Red(a) - Red(b)) <= tolerance && Math.Abs(Green(a) - Green(b)) <= tolerance && Math.Abs(Blue(a) - Blue(b)) <= tolerance;

    private static int Fail(string what, (int X, int Y) at, uint pixel)
    {
        Console.WriteLine($"cubes: {what} at ({at.X}, {at.Y}): #{pixel & 0xFFFFFF:x6}");
        return 1;
    }

    public void Dispose()
    {
        _depth?.Dispose();
        _gpu.Api.vkDestroyPipeline(BandPipeline, null);
        _gpu.Api.vkDestroyPipeline(CubePipeline, null);
        _gpu.Api.vkDestroyPipelineLayout(Layout, null);
        _indices.Dispose();
        _instances.Dispose();
        _vertices.Dispose();
    }
}

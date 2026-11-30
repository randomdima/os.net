using Vortice.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>
/// The turning triangle: a graphics pipeline (dynamic rendering, dynamic viewport and scissor) and its vertex buffer,
/// drawn over a cleared background into any colour view of its format. Plain Vulkan through Vortice.Vulkan.
/// </summary>
internal sealed unsafe class TriangleScene : IScene
{
    private const double TurnsPerSecond = 0.25;

    private readonly Gpu _gpu;
    private readonly GpuBuffer _vertices;
    private TriangleFrame _frame = new TriangleFrame { Scale = 1 };

    public TriangleScene(Gpu gpu, VkFormat format)
    {
        _gpu = gpu;
        _vertices = gpu.CreateBuffer((ulong)(TriangleModel.Vertices.Length * sizeof(float)), hostVisible: true, VkBufferUsageFlags.VertexBuffer);
        TriangleModel.Vertices.CopyTo(_vertices.As<float>());

        var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Vertex, size = (uint)sizeof(TriangleFrame) };
        var layoutInfo = new VkPipelineLayoutCreateInfo { pushConstantRangeCount = 1, pPushConstantRanges = &range };
        VkPipelineLayout layout;
        Gpu.Check(gpu.Api.vkCreatePipelineLayout(&layoutInfo, null, &layout), "vkCreatePipelineLayout");
        Layout = layout;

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
        var blendAttachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
        Pipeline = GraphicsPipelines.Create(gpu, layout, Shaders.TriangleVert, Shaders.TriangleFrag, &vertexInput, blendAttachment, format);
    }

    public VkPipelineLayout Layout { get; }
    public VkPipeline Pipeline { get; }
    public ImageWrite Written => ImageWrite.ColourAttachment;
    public string Checked => "the first frame shows the triangle where it belongs";

    public void Advance(long frame, double seconds) => _frame.Angle = (float)(seconds * TurnsPerSecond * 2 * Math.PI);

    /// <summary>
    /// The square the turning triangle stays in: the circle through its farthest corner, in pixels, and two pixels more
    /// for rasterisation's edge rule; the background outside it never changes.
    /// </summary>
    public VkRect2D? Changing(VkExtent2D extent)
    {
        float radius = 0f;
        for (int i = 0; i < 3; i++)
        {
            (float x, float y) = TriangleModel.Vertex(i);
            radius = MathF.Max(radius, MathF.Sqrt(x * x + y * y) * _frame.Scale);
        }
        float aspect = (float)extent.width / extent.height;
        int halfWidth = (int)MathF.Ceiling(radius / aspect * extent.width / 2) + 2, halfHeight = (int)MathF.Ceiling(radius * extent.height / 2) + 2;
        int left = Math.Max((int)extent.width / 2 - halfWidth, 0), top = Math.Max((int)extent.height / 2 - halfHeight, 0);
        return new VkRect2D(left, top, (uint)Math.Min(2 * halfWidth, (int)extent.width - left), (uint)Math.Min(2 * halfHeight, (int)extent.height - top));
    }

    public void Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkExtent2D extent)
    {
        _frame.Aspect = (float)extent.width / extent.height;
        Barriers.Image(_gpu, commands, image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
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
        GraphicsPipelines.SetViewport(_gpu, commands, extent);
        _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, Pipeline);
        VkBuffer buffer = _vertices.Buffer;
        ulong offset = 0;
        _gpu.Api.vkCmdBindVertexBuffers(commands, 0, 1, &buffer, &offset);
        fixed (TriangleFrame* push = &_frame)
            _gpu.Api.vkCmdPushConstants(commands, Layout, VkShaderStageFlags.Vertex, 0, (uint)sizeof(TriangleFrame), push);
        _gpu.Api.vkCmdDraw(commands, 3, 1, 0, 0);
        _gpu.Api.vkCmdEndRendering(commands);
    }

    public int Check(ReadOnlySpan<uint> pixels, int width, int height) => TriangleModel.Check(_frame, pixels, width, height, width, "triangle");

    public void Dispose()
    {
        _gpu.Api.vkDestroyPipeline(Pipeline, null);
        _gpu.Api.vkDestroyPipelineLayout(Layout, null);
        _vertices.Dispose();
    }
}

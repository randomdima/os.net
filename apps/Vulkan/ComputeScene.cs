using Vortice.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>
/// A scene a compute shader draws, one invocation per pixel in 16×16 groups, into a storage buffer of B8G8R8A8 words
/// (set 0, binding 0) that is then copied into the frame's image. The push constants are a <typeparamref name="TPush"/>.
/// </summary>
internal abstract unsafe class ComputeScene<TPush> : IScene where TPush : unmanaged
{
    private readonly Gpu _gpu;
    private readonly Kernel _kernel;
    private GpuBuffer _pixels;
    private VkExtent2D _extent;

    protected ComputeScene(Gpu gpu, uint[] spirv)
    {
        _gpu = gpu;
        _kernel = gpu.CreateKernel<TPush>(spirv, bindings: 1);
    }

    public ImageWrite Written => ImageWrite.Transfer;

    public abstract string Checked { get; }

    public abstract void Advance(long frame, double seconds);

    /// <summary>The push constants of the current frame at <paramref name="extent"/>.</summary>
    protected abstract TPush Constants(VkExtent2D extent);

    public abstract int Check(ReadOnlySpan<uint> pixels, int width, int height);

    public void Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkExtent2D extent)
    {
        if (_pixels == null || _extent.width != extent.width || _extent.height != extent.height)
        {
            // Only at the first frame or after a swapchain was recreated, which waits for the device: nothing uses the old buffer.
            _pixels?.Dispose();
            _pixels = _gpu.CreateBuffer(extent.width * extent.height * 4, hostVisible: false);
            _kernel.Bind(0, _pixels);
            _extent = extent;
        }
        TPush push = Constants(extent);
        // The previous frame's copy reads the buffer this dispatch writes.
        Barriers.Memory(_gpu, commands, VkPipelineStageFlags2.Transfer, VkAccessFlags2.None, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite);
        _kernel.Record(commands, 0, &push, (uint)sizeof(TPush), (extent.width + 15) / 16, (extent.height + 15) / 16);
        Barriers.Memory(_gpu, commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
        Barriers.Image(_gpu, commands, image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
            VkPipelineStageFlags2.AllCommands, VkAccessFlags2.None, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(extent.width, extent.height, 1),
        };
        _gpu.Api.vkCmdCopyBufferToImage(commands, _pixels.Buffer, image, VkImageLayout.TransferDstOptimal, 1, &region);
    }

    public virtual void Dispose()
    {
        _pixels?.Dispose();
        _kernel.Dispose();
    }
}

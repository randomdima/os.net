using System;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// A 2D image of one mip level and one sample, laid out as addrlib lays GFX11's out (<see cref="Gfx11Surfaces"/>).
    /// </summary>
    /// <remarks>
    /// <para><b>Linear or tiled</b> (<see cref="Choose"/>): linear when the app asks for linear tiling, or when the image
    /// is a copy's source or destination (<c>TRANSFER_SRC</c>/<c>DST</c>), because the backend copies between buffers and
    /// images with the CP's DMA row by row, which needs rows in memory; otherwise the mode RADV would choose
    /// (<see cref="Gfx11Surfaces.Preferred"/>), a depth image's always tiled (the DB has no linear mode). Copies of tiled
    /// images (SDMA's tiled sub-window copy or a compute blit) are Tech-Debt S124's.</para>
    /// <para><b>Never compressed:</b> no DCC, HTILE or CMASK, so layout transitions are cache flushes only, and a clear
    /// is a fill of the image's memory.</para>
    /// </remarks>
    internal sealed class AmdImage(ulong handle, ImageFormat format, uint width, uint height, uint layers, uint usage, SurfaceLayout layout) : AmdObject(handle)
    {
        public ImageFormat Format => format;
        public uint Width => width;
        public uint Height => height;
        public uint Layers => layers;
        public uint Usage => usage;
        public SurfaceLayout Layout => layout;
        public AmdMemory Memory { get; set; }
        public ulong Offset { get; set; }

        /// <summary>The image's first byte in VMID 0.</summary>
        public ulong Address => Memory?.Block.GpuAddress + Offset ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: an image without memory");

        /// <summary>A row's bytes, for a linear image.</summary>
        public ulong RowPitch => (ulong)layout.Pitch * layout.BytesPerElement;

        private const uint TransferUsage = (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_DST_BIT);

        /// <summary>The image's swizzle mode: see the remarks.</summary>
        public static AddrSwizzleMode Choose(Gfx11Surfaces surfaces, ImageFormat format, VkImageTiling tiling, uint usage, uint width, uint height, uint layers)
        {
            if (format.IsDepth)
            {
                if (tiling == VkImageTiling.VK_IMAGE_TILING_LINEAR || (usage & TransferUsage) != 0)
                    throw new VulkanException(VkResult.VK_ERROR_FORMAT_NOT_SUPPORTED,
                        "amd: a depth image is tiled and cannot be copied (Tech-Debt S124: copies of tiled images)");
                return surfaces.Preferred(SurfaceUsage.Depth, format.BytesPerElement, width, height, layers);
            }
            if (tiling == VkImageTiling.VK_IMAGE_TILING_LINEAR || (usage & TransferUsage) != 0)
                return AddrSwizzleMode.ADDR_SW_LINEAR;
            SurfaceUsage use = 0;
            if ((usage & (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT) != 0)
                use |= SurfaceUsage.Color;
            if ((usage & (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_SAMPLED_BIT) != 0)
                use |= SurfaceUsage.Sampled;
            if ((usage & (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_STORAGE_BIT) != 0)
                use |= SurfaceUsage.Storage;
            // RADV sets ac_surface's colour flag for every image that is not depth (Gfx11Surfaces.Preferred's remarks).
            return surfaces.Preferred(use == 0 ? SurfaceUsage.Color : use, format.BytesPerElement, width, height, layers);
        }
    }

    /// <summary>
    /// An image view: its T# (<see cref="ImageDescriptor"/>), written into descriptor sets as it is, and the image it
    /// renders into when it is an attachment.
    /// </summary>
    internal sealed class AmdImageView(ulong handle, AmdImage image, uint baseLayer, uint layerCount, uint[] descriptor) : AmdObject(handle)
    {
        public AmdImage Image => image;
        public uint BaseLayer => baseLayer;
        public uint LayerCount => layerCount;

        /// <summary>The view's eight-dword T#.</summary>
        public uint[] Descriptor => descriptor;
    }

    /// <summary>A sampler: its description (immutable samplers enter a pipeline's key) and its four-dword S#.</summary>
    internal sealed class AmdSampler(ulong handle, SamplerDescription description, uint[] descriptor) : AmdObject(handle)
    {
        public SamplerDescription Description => description;
        public uint[] Descriptor => descriptor;
    }

    internal sealed unsafe partial class AmdDevice
    {
        /// <summary>A 2D image of the census's formats, one mip level, one sample (GPU-Shader-Census.md §2); anything else is refused.</summary>
        public IGpuObject CreateImage(VkImageCreateInfo* info, ulong handle)
        {
            if (info->imageType != VkImageType.VK_IMAGE_TYPE_2D || info->mipLevels != 1 || info->samples != VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT
                || info->extent.depth != 1 || (info->flags & ~(uint)VkImageCreateFlagBits.VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT) != 0)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT,
                    $"amd: images are 2D, one mip level and one sample (type {info->imageType}, {info->mipLevels} levels, {info->samples}, flags 0x{info->flags:x})");
            if (!ImageFormats.TryGet((uint)info->format, out ImageFormat format))
                throw new VulkanException(VkResult.VK_ERROR_FORMAT_NOT_SUPPORTED, $"amd: format {info->format}");
            Gfx11Surfaces surfaces = Backend.Surfaces;
            uint width = info->extent.width, height = info->extent.height, layers = info->arrayLayers;
            AddrSwizzleMode mode = AmdImage.Choose(surfaces, format, info->tiling, info->usage, width, height, layers);
            SurfaceLayout layout = surfaces.Layout(mode, format.BytesPerElement, width, height, layers);
            return new AmdImage(handle, format, width, height, layers, info->usage, layout);
        }

        /// <summary>addrlib's size and base alignment; either memory type, as RADV offers both on an APU.</summary>
        public void GetImageMemoryRequirements(IGpuObject image, VkMemoryRequirements* requirements)
        {
            SurfaceLayout layout = ((AmdImage)image).Layout;
            *requirements = new VkMemoryRequirements { size = layout.SizeBytes, alignment = layout.BaseAlignment, memoryTypeBits = 0b11 };
        }

        public void BindImageMemory(IGpuObject image, IGpuMemory memory, ulong offset)
        {
            var i = (AmdImage)image;
            if (offset % i.Layout.BaseAlignment != 0)
                throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, $"amd: an image bound at offset 0x{offset:x}, not {i.Layout.BaseAlignment}-aligned");
            i.Memory = (AmdMemory)memory;
            i.Offset = offset;
        }

        /// <summary>A linear image's rows: the layer's slice, rows aligned to 256 bytes (addrlib's linear pitch).</summary>
        public void GetImageSubresourceLayout(IGpuObject image, VkImageSubresource* subresource, VkSubresourceLayout* layout)
        {
            var i = (AmdImage)image;
            if (!i.Layout.IsLinear)
                throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: the layout of an optimal-tiling image");
            *layout = new VkSubresourceLayout
            {
                offset = i.Layout.SliceBytes * subresource->arrayLayer,
                size = i.Layout.SliceBytes,
                rowPitch = i.RowPitch,
                arrayPitch = i.Layout.SliceBytes,
                depthPitch = i.Layout.SliceBytes,
            };
        }

        /// <summary>A 2D or 2D-array view of the image's format; its T# built once (<see cref="ImageDescriptor.Build"/>).</summary>
        public IGpuObject CreateImageView(VkImageViewCreateInfo* info, ulong handle)
        {
            var image = Find<AmdImage>(info->image);
            if (info->viewType is not (VkImageViewType.VK_IMAGE_VIEW_TYPE_2D or VkImageViewType.VK_IMAGE_VIEW_TYPE_2D_ARRAY) || (uint)info->format != image.Format.VkFormat
                || info->subresourceRange.baseMipLevel != 0 || (info->subresourceRange.levelCount != 1 && info->subresourceRange.levelCount != VkConstants.VK_REMAINING_MIP_LEVELS))
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: a {info->viewType} view of format {info->format}, level {info->subresourceRange.baseMipLevel}");
            uint baseLayer = info->subresourceRange.baseArrayLayer;
            uint layerCount = info->subresourceRange.layerCount == VkConstants.VK_REMAINING_ARRAY_LAYERS ? image.Layers - baseLayer : info->subresourceRange.layerCount;
            if (image.Memory == null)
                throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: a view of an image without memory");
            uint[] words = new uint[ImageDescriptor.Dwords];
            ImageDescriptor.Build(Description(image, info, baseLayer, layerCount), words);
            return new AmdImageView(handle, image, baseLayer, layerCount, words);
        }

        private static ImageViewDescription Description(AmdImage image, VkImageViewCreateInfo* info, uint baseLayer, uint layerCount) => new()
        {
            Address = image.Address,
            SwizzleMode = image.Layout.Mode,
            Format = image.Format.VkFormat,
            Width = image.Width,
            Height = image.Height,
            ArrayLayers = image.Layers,
            ViewType = (uint)info->viewType,
            BaseLayer = baseLayer,
            LayerCount = layerCount,
            Components = new ComponentMapping((uint)info->components.r, (uint)info->components.g, (uint)info->components.b, (uint)info->components.a),
        };

        public IGpuObject CreateSampler(VkSamplerCreateInfo* info, ulong handle)
        {
            var description = new SamplerDescription
            {
                Flags = info->flags,
                MagFilter = (uint)info->magFilter,
                MinFilter = (uint)info->minFilter,
                MipmapMode = (uint)info->mipmapMode,
                AddressModeU = (uint)info->addressModeU,
                AddressModeV = (uint)info->addressModeV,
                AddressModeW = (uint)info->addressModeW,
                MipLodBias = info->mipLodBias,
                AnisotropyEnable = info->anisotropyEnable != 0,
                MaxAnisotropy = info->maxAnisotropy,
                CompareEnable = info->compareEnable != 0,
                CompareOp = (uint)info->compareOp,
                MinLod = info->minLod,
                MaxLod = info->maxLod,
                BorderColor = (uint)info->borderColor,
                UnnormalizedCoordinates = info->unnormalizedCoordinates != 0,
            };
            uint[] words = new uint[SamplerDescriptor.Dwords];
            try
            {
                SamplerDescriptor.Build(description, words);
            }
            catch (NotSupportedException e)
            {
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, "amd: " + e.Message);
            }
            return new AmdSampler(handle, description, words);
        }
    }
}

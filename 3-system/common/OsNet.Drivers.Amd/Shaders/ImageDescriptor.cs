using System;
using OsNet.Drivers.Amd.Gfx;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>A view's <c>VkComponentMapping</c>: one <c>VkComponentSwizzle</c> (0 identity, 1 zero, 2 one, 3-6 R-A) per component.</summary>
    public readonly record struct ComponentMapping(uint R, uint G, uint B, uint A)
    {
        public const uint Identity = 0, Zero = 1, One = 2, Red = 3, Green = 4, Blue = 5, Alpha = 6;
    }

    /// <summary>A view of a 2D image with one mip level and one sample, and where its image lies.</summary>
    public readonly struct ImageViewDescription
    {
        /// <summary>The image's GPU address, 256-byte aligned (a tiled mode's <c>SurfaceLayout.BaseAlignment</c> for its tiles to line up).</summary>
        public ulong Address { get; init; }
        /// <summary>The image's swizzle mode, as <see cref="Gfx11Surfaces"/> lays it out; the value is the hardware's.</summary>
        public AddrSwizzleMode SwizzleMode { get; init; }
        /// <summary>The image's pipe-bank XOR in addrlib's units; GFX11's addrlib always chooses 0 (<c>Gfx11Lib::HwlComputePipeBankXor()</c>).</summary>
        public uint PipeBankXor { get; init; }
        /// <summary>The view's <c>VkFormat</c> (<see cref="ImageFormats"/>).</summary>
        public uint Format { get; init; }
        public uint Width { get; init; }
        public uint Height { get; init; }
        /// <summary>The image's layers, not the view's: they choose between 2D and 2D_ARRAY.</summary>
        public uint ArrayLayers { get; init; }
        /// <summary>A <c>VkImageViewType</c>: <see cref="ImageDescriptor.ViewType2D"/> or <see cref="ImageDescriptor.ViewType2DArray"/>.</summary>
        public uint ViewType { get; init; }
        public uint BaseLayer { get; init; }
        public uint LayerCount { get; init; }
        public ComponentMapping Components { get; init; }
    }

    /// <summary>
    /// GFX11's image resource descriptor (T#, eight dwords), as RADV writes a sampled or storage image view
    /// (<c>radv_image_view_make_descriptor()</c> → <c>gfx10_make_texture_descriptor()</c>, <c>ac_build_gfx10_texture_descriptor()</c>,
    /// <c>ac_set_mutable_tex_desc_fields()</c> in Mesa 26.2.6) for an uncompressed 2D image of one mip level and one
    /// sample. The layout is <c>src/amd/registers/gfx11-rsrc.json</c>'s <c>SQ_IMG_RSRC_WORD0</c>-<c>7</c>, ported by hand
    /// as <see cref="BufferDescriptor"/>'s is; tested against RADV's own descriptors (<c>AmdDescriptors.txt</c>).
    /// </summary>
    /// <remarks>
    /// <para>RADV writes the same words for a storage view as for a sampled one unless the image is compressed (DCC,
    /// TC-compatible HTILE), which the backend's images never are: the descriptor's compression fields stay zero.</para>
    /// <para>The T# carries no pitch: the texture unit derives a linear image's from its width as addrlib does (rows
    /// aligned to 256 bytes). GFX10.3+ can take a custom one in DEPTH and PITCH_MSB, which RADV writes only for an image
    /// laid out by someone else (<c>uses_custom_pitch</c>, <c>ac_surface_override_offset_stride()</c>); not built here.</para>
    /// <para>The type is RADV's <c>radv_tex_dim()</c>: an image of several layers is 2D_ARRAY whatever its view, a 2D view
    /// of one layer included, with BASE_ARRAY its layer and DEPTH its last.</para>
    /// </remarks>
    public static class ImageDescriptor
    {
        public const int Dwords = 8;

        /// <summary><c>VK_IMAGE_VIEW_TYPE_2D</c>, <c>VK_IMAGE_VIEW_TYPE_2D_ARRAY</c>.</summary>
        public const uint ViewType2D = 1, ViewType2DArray = 5;

        /// <summary><c>SQ_RSRC_IMG_2D</c>, <c>SQ_RSRC_IMG_2D_ARRAY</c>: WORD3.TYPE.</summary>
        public const uint Type2D = 9, Type2DArray = 13;

        /// <summary><c>SQ_SEL_0</c>, <c>SQ_SEL_1</c>, <c>SQ_SEL_X</c> (<c>ac_map_swizzle()</c>; Y, Z, W follow X).</summary>
        public const uint SqSel0 = 0, SqSel1 = 1, SqSelX = 4;

        public const uint Word1BaseAddressHiMask = 0xFF;
        public const int Word1MaxMipShift = 16, Word1FormatShift = 20, Word1WidthLoShift = 30;
        public const uint Word2WidthHiMask = 0xFFF;
        public const int Word2HeightShift = 14;
        public const int Word3DstSelXShift = 0, Word3DstSelYShift = 3, Word3DstSelZShift = 6, Word3DstSelWShift = 9;
        public const int Word3SwModeShift = 20, Word3BcSwizzleShift = 25, Word3TypeShift = 28;
        public const uint Word3SwModeMask = 0x01F00000;
        public const int Word4BaseArrayShift = 16;
        public const int Word5PerfModShift = 20;
        /// <summary><c>ac_build_gfx10_texture_descriptor()</c>'s PERF_MOD.</summary>
        public const uint PerfMod = 4;

        /// <summary>
        /// WORD6's fields RADV fills only for a compressed image (ITERATE_256, MAX_UNCOMPRESSED_BLOCK_SIZE through
        /// META_DATA_ADDRESS_LO, COMPRESSION_EN among them); WORD7 is then the metadata's address. The backend's are zero.
        /// </summary>
        public const uint Word6CompressionMask = 0xFFFF_8400;
        public const uint Word6CompressionEnable = 1u << 21;

        /// <summary>
        /// Writes <paramref name="view"/>'s descriptor into the first <see cref="Dwords"/> of <paramref name="words"/>;
        /// refuses (<see cref="ArgumentException"/>, <see cref="NotSupportedException"/>) what RADV would not write or the
        /// backend does not make.
        /// </summary>
        public static void Build(in ImageViewDescription view, Span<uint> words)
        {
            ImageFormat format = ImageFormats.Get(view.Format);
            if ((view.Address & 0xFF) != 0)
                throw new ArgumentException($"image address 0x{view.Address:x}: the T# takes 256-byte units", nameof(view));
            ulong high = view.Address >> 47;
            if (high != 0 && high != 0x1_FFFF)
                throw new ArgumentException($"image address 0x{view.Address:x} is not a canonical 48-bit address", nameof(view));
            if ((uint)view.SwizzleMode > 0x1F)
                throw new ArgumentException($"swizzle mode {(uint)view.SwizzleMode} is no SW_MODE", nameof(view));
            // tile_swizzle is a byte, GFX11's shifted left by 2 (ac_surface.c, "Gfx11 should shift it by 10 bits").
            if (view.PipeBankXor > 0x3F || (view.PipeBankXor != 0 && view.SwizzleMode == AddrSwizzleMode.ADDR_SW_LINEAR))
                throw new ArgumentException($"pipe-bank XOR {view.PipeBankXor} with swizzle mode {(uint)view.SwizzleMode}", nameof(view));
            if (view.Width is 0 or > 16384 || view.Height is 0 or > 16384)
                throw new ArgumentException($"a {view.Width}x{view.Height} image: GFX11's T# takes 1 to 16384 each way", nameof(view));
            if (view.ArrayLayers is 0 or > 8192 || view.LayerCount == 0 || view.BaseLayer + view.LayerCount > view.ArrayLayers
                || (view.ViewType == ViewType2D && view.LayerCount != 1))
                throw new ArgumentException($"layers {view.BaseLayer}+{view.LayerCount} of {view.ArrayLayers} in a view of type {view.ViewType}", nameof(view));
            if (view.ViewType is not (ViewType2D or ViewType2DArray))
                throw new NotSupportedException($"VkImageViewType {view.ViewType}: the AMD backend's views are 2D and 2D_ARRAY");

            uint lastLayer = view.BaseLayer + view.LayerCount - 1;
            uint type = view.ArrayLayers > 1 ? Type2DArray : Type2D;
            words[0] = (uint)(view.Address >> 8) | view.PipeBankXor << 2;
            words[1] = (uint)(view.Address >> 40) & Word1BaseAddressHiMask
                       | format.TextureFormat << Word1FormatShift
                       | ((view.Width - 1) & 3) << Word1WidthLoShift;
            words[2] = ((view.Width - 1) >> 2) & Word2WidthHiMask | (view.Height - 1) << Word2HeightShift;
            words[3] = Select(view.Components.R, ComponentMapping.Red, format) << Word3DstSelXShift
                       | Select(view.Components.G, ComponentMapping.Green, format) << Word3DstSelYShift
                       | Select(view.Components.B, ComponentMapping.Blue, format) << Word3DstSelZShift
                       | Select(view.Components.A, ComponentMapping.Alpha, format) << Word3DstSelWShift
                       | (uint)view.SwizzleMode << Word3SwModeShift
                       | format.BorderColorSwizzle << Word3BcSwizzleShift
                       | type << Word3TypeShift;
            words[4] = lastLayer | view.BaseLayer << Word4BaseArrayShift;
            words[5] = PerfMod << Word5PerfModShift;
            words[6] = 0;
            words[7] = 0;
        }

        /// <summary>
        /// One DST_SEL: the view's swizzle for a component composed with the format's (<c>radv_swizzle_conv()</c>), then
        /// as the hardware's selector (<c>ac_map_swizzle()</c>).
        /// </summary>
        private static uint Select(uint swizzle, uint own, in ImageFormat format)
        {
            if (swizzle == ComponentMapping.Identity)
                swizzle = own;
            ImageSwizzle source = swizzle switch
            {
                ComponentMapping.Zero => ImageSwizzle.Zero,
                ComponentMapping.One => ImageSwizzle.One,
                ComponentMapping.Red => format.R,
                ComponentMapping.Green => format.G,
                ComponentMapping.Blue => format.B,
                ComponentMapping.Alpha => format.A,
                _ => throw new ArgumentException($"VkComponentSwizzle {swizzle} is no component swizzle"),
            };
            return source switch
            {
                ImageSwizzle.Zero => SqSel0,
                ImageSwizzle.One => SqSel1,
                _ => SqSelX + (uint)source,
            };
        }
    }
}

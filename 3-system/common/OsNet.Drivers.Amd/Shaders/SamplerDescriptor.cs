using System;
using System.Numerics;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>
    /// GFX11's sampler descriptor (S#, four dwords), as RADV writes it (<c>radv_make_sampler_descriptor()</c> →
    /// <c>ac_build_sampler_descriptor()</c> in Mesa 26.2.6) with RADV's defaults: no forced anisotropy, coordinate
    /// truncation and single-level anisotropy left on. The layout is <c>src/amd/registers/gfx11-rsrc.json</c>'s
    /// <c>SQ_IMG_SAMP_WORD0</c>-<c>3</c>, the enum values Mesa's <c>amdgfxregs.h</c>'s <c>V_008F30_*</c>-<c>V_008F3C_*</c>,
    /// ported by hand as <see cref="BufferDescriptor"/>'s is; tested against RADV's own descriptors (<c>AmdDescriptors.txt</c>)
    /// and the bundle's immutable samplers.
    /// </summary>
    /// <remarks>
    /// TRUNC_COORD is always set: RADV sets it for every sampler when the kernel reports conformant coordinate
    /// truncation (<c>AMDGPU_IDS_FLAGS_CONFORMANT_TRUNC_COORD</c>, which amdgpu takes from <c>TA_CNTL2.TRUNCATE_COORD_MODE</c>),
    /// as Mesa's phoenix does, and the bundle's shaders were compiled for it (<c>lower_array_layer_round_even</c> off).
    /// </remarks>
    public static class SamplerDescriptor
    {
        public const int Dwords = 4;

        public const int Word0ClampXShift = 0, Word0ClampYShift = 3, Word0ClampZShift = 6, Word0MaxAnisoRatioShift = 9;
        public const int Word0DepthCompareFuncShift = 12, Word0ForceUnnormalizedShift = 15, Word0AnisoThresholdShift = 16;
        public const int Word0AnisoBiasShift = 21, Word0TruncCoordShift = 27;
        public const uint Word1LodMask = 0xFFF;
        public const int Word1MaxLodShift = 12, Word1PerfMipShift = 24;
        public const uint Word2LodBiasMask = 0x3FFF;
        public const int Word2XyMagFilterShift = 20, Word2XyMinFilterShift = 22, Word2MipFilterShift = 26;
        public const int Word3BorderColorTypeShift = 30;

        /// <summary><c>SQ_TEX_WRAP</c>, <c>_MIRROR</c>, <c>_CLAMP_LAST_TEXEL</c>, <c>_MIRROR_ONCE_LAST_TEXEL</c>, <c>_CLAMP_BORDER</c>.</summary>
        public const uint TexWrap = 0, TexMirror = 1, TexClampLastTexel = 2, TexMirrorOnceLastTexel = 3, TexClampBorder = 6;
        /// <summary><c>SQ_TEX_XY_FILTER_POINT</c>, <c>_BILINEAR</c>, <c>_ANISO_POINT</c>, <c>_ANISO_BILINEAR</c>.</summary>
        public const uint XyFilterPoint = 0, XyFilterBilinear = 1, XyFilterAnisoPoint = 2, XyFilterAnisoBilinear = 3;
        /// <summary><c>SQ_TEX_Z_FILTER_POINT</c>, <c>_LINEAR</c> (RADV's MIP_FILTER values).</summary>
        public const uint MipFilterPoint = 1, MipFilterLinear = 2;
        /// <summary><c>SQ_TEX_BORDER_COLOR_TRANS_BLACK</c>, <c>_OPAQUE_BLACK</c>, <c>_OPAQUE_WHITE</c>.</summary>
        public const uint BorderTransparentBlack = 0, BorderOpaqueBlack = 1, BorderOpaqueWhite = 2;

        /// <summary><c>VkSamplerAddressMode</c>'s CLAMP_TO_BORDER, <c>VkBorderColor</c>'s INT_OPAQUE_WHITE (the last standard one).</summary>
        private const uint AddressClampToBorder = 3, BorderColorIntOpaqueWhite = 5;

        /// <summary>
        /// Writes <paramref name="sampler"/>'s descriptor into the first <see cref="Dwords"/> of <paramref name="words"/>;
        /// refuses (<see cref="NotSupportedException"/>) create flags, custom border colours, cubic filtering and values
        /// Vulkan does not define.
        /// </summary>
        public static void Build(SamplerDescription sampler, Span<uint> words)
        {
            ArgumentNullException.ThrowIfNull(sampler);
            if (sampler.Flags != 0)
                throw new NotSupportedException($"sampler create flags 0x{sampler.Flags:x}: the AMD backend's samplers take none");

            // radv_get_max_anisotropy(), radv_tex_aniso_filter(): util_logbase2(0) is 0.
            uint maxAniso = sampler.AnisotropyEnable && sampler.MaxAnisotropy > 1 ? (uint)sampler.MaxAnisotropy : 0;
            uint anisoRatio = Math.Min((uint)BitOperations.Log2(maxAniso), 4);
            uint perfMip = anisoRatio == 0 ? 0 : anisoRatio + 6;
            uint compare = sampler.CompareEnable ? CompareFunc(sampler.CompareOp) : 0;

            // radv_get_border_color(): only a clamp-to-border address mode uses it, else transparent black.
            bool usesBorder = sampler.AddressModeU == AddressClampToBorder || sampler.AddressModeV == AddressClampToBorder
                              || sampler.AddressModeW == AddressClampToBorder;
            uint border = usesBorder ? BorderColorType(sampler.BorderColor) : BorderTransparentBlack;

            words[0] = Wrap(sampler.AddressModeU) << Word0ClampXShift
                       | Wrap(sampler.AddressModeV) << Word0ClampYShift
                       | Wrap(sampler.AddressModeW) << Word0ClampZShift
                       | anisoRatio << Word0MaxAnisoRatioShift
                       | compare << Word0DepthCompareFuncShift
                       | (sampler.UnnormalizedCoordinates ? 1u : 0) << Word0ForceUnnormalizedShift
                       | (anisoRatio >> 1) << Word0AnisoThresholdShift
                       | anisoRatio << Word0AnisoBiasShift
                       | 1u << Word0TruncCoordShift;
            words[1] = UnsignedFixed8(Math.Clamp(sampler.MinLod, 0, 15))
                       | UnsignedFixed8(Math.Clamp(sampler.MaxLod, 0, 15)) << Word1MaxLodShift
                       | perfMip << Word1PerfMipShift;
            words[2] = (uint)(int)(Math.Clamp(sampler.MipLodBias, -32, 31) * 256) & Word2LodBiasMask
                       | Filter(sampler.MagFilter, maxAniso) << Word2XyMagFilterShift
                       | Filter(sampler.MinFilter, maxAniso) << Word2XyMinFilterShift
                       | MipFilter(sampler.MipmapMode) << Word2MipFilterShift;
            words[3] = border << Word3BorderColorTypeShift;
        }

        /// <summary><c>util_unsigned_fixed(value, 8)</c>, the value already clamped to [0, 15].</summary>
        private static uint UnsignedFixed8(float value) => (uint)(value * 256);

        /// <summary><c>radv_tex_wrap()</c>.</summary>
        private static uint Wrap(uint mode) => mode switch
        {
            0 => TexWrap,
            1 => TexMirror,
            2 => TexClampLastTexel,
            AddressClampToBorder => TexClampBorder,
            4 => TexMirrorOnceLastTexel,
            _ => throw new NotSupportedException($"VkSamplerAddressMode {mode}"),
        };

        /// <summary><c>radv_tex_filter()</c>: NEAREST 0, LINEAR 1; anisotropic above a ratio of 1.</summary>
        private static uint Filter(uint filter, uint maxAniso) => filter switch
        {
            0 => maxAniso > 1 ? XyFilterAnisoPoint : XyFilterPoint,
            1 => maxAniso > 1 ? XyFilterAnisoBilinear : XyFilterBilinear,
            _ => throw new NotSupportedException($"VkFilter {filter}: the AMD backend's samplers filter NEAREST or LINEAR"),
        };

        /// <summary><c>radv_tex_mipfilter()</c>.</summary>
        private static uint MipFilter(uint mode) => mode switch
        {
            0 => MipFilterPoint,
            1 => MipFilterLinear,
            _ => throw new NotSupportedException($"VkSamplerMipmapMode {mode}"),
        };

        /// <summary><c>radv_tex_compare()</c>: <c>SQ_TEX_DEPTH_COMPARE_*</c> numbers <c>VkCompareOp</c>'s NEVER to ALWAYS alike.</summary>
        private static uint CompareFunc(uint op) => op <= 7 ? op : throw new NotSupportedException($"VkCompareOp {op}");

        /// <summary><c>radv_tex_bordercolor()</c>: float and integer alike.</summary>
        private static uint BorderColorType(uint color) => color switch
        {
            0 or 1 => BorderTransparentBlack,
            2 or 3 => BorderOpaqueBlack,
            4 or BorderColorIntOpaqueWhite => BorderOpaqueWhite,
            _ => throw new NotSupportedException($"VkBorderColor {color}: custom border colours need RADV's border colour table, which the AMD backend has not"),
        };
    }
}

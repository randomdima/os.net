using System;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>
    /// GFX11's buffer resource descriptor (V#, four dwords): the layout of Mesa's <c>src/amd/registers/gfx11-rsrc.json</c>
    /// (<c>SQ_BUF_RSRC_WORD0</c>-<c>3</c>), ported by hand as the PSP's and SMU's structures are, since it is a memory
    /// structure, not a register, and the JSON carries no licence notice AmdGen could check; it is tested against the
    /// descriptors RADV writes (<c>AmdDescriptors.txt</c>, made by <c>amd-shaders descriptors</c>).
    /// </summary>
    public static class BufferDescriptor
    {
        public const int Dwords = 4;

        public const uint Word1BaseAddressHiMask = 0x0000FFFF;
        public const int Word1StrideShift = 16;
        public const uint Word1StrideMask = 0x3FFF0000;
        public const int Word3DstSelXShift = 0, Word3DstSelYShift = 3, Word3DstSelZShift = 6, Word3DstSelWShift = 9;
        public const int Word3FormatShift = 12;
        public const uint Word3FormatMask = 0x0003F000;
        public const int Word3OobSelectShift = 28;
        public const uint Word3OobSelectMask = 0x30000000;

        /// <summary><c>SQ_SEL_X</c>…<c>SQ_SEL_W</c> (<c>ac_map_swizzle()</c>): the identity swizzle's selectors.</summary>
        public const uint SqSelX = 4, SqSelY = 5, SqSelZ = 6, SqSelW = 7;

        /// <summary><c>GFX11_FORMAT_32_FLOAT</c>: a raw buffer's format (<c>ac_build_raw_buffer_descriptor()</c>'s R32_FLOAT).</summary>
        public const uint Format32Float = 22;

        /// <summary><c>OOB_SELECT_RAW</c>: out of bounds when offset + payload &gt; NUM_RECORDS (GFX11, stride 0).</summary>
        public const uint OobSelectRaw = 3;

        /// <summary>
        /// <c>radv_write_buffer_descriptor()</c> → <c>ac_build_raw_buffer_descriptor()</c> on GFX11: a raw buffer at
        /// <paramref name="address"/> of <paramref name="range"/> bytes, rounded up to 4 as RADV rounds it; no resource level
        /// (GFX11 has none). A null address writes zeros, RADV's null descriptor.
        /// </summary>
        public static void Raw(Span<uint> words, ulong address, ulong range)
        {
            if (address == 0)
            {
                words[..Dwords].Clear();
                return;
            }
            words[0] = (uint)address;
            words[1] = (uint)(address >> 32) & Word1BaseAddressHiMask;
            words[2] = (uint)Math.Min((range + 3) & ~3UL, uint.MaxValue);
            words[3] = SqSelX << Word3DstSelXShift | SqSelY << Word3DstSelYShift | SqSelZ << Word3DstSelZShift | SqSelW << Word3DstSelWShift
                       | Format32Float << Word3FormatShift | OobSelectRaw << Word3OobSelectShift;
        }

        public const int Word1SwizzleEnableShift = 30;
        public const int Word3IndexStrideShift = 21;

        /// <summary><c>GFX11_FORMAT_32_UINT</c>, a vertex buffer's; <c>GFX11_FORMAT_32_32_32_32_FLOAT</c>, the attribute ring's.</summary>
        public const uint Format32Uint = 20, Format32x4Float = 63;

        /// <summary><c>OOB_SELECT_STRUCTURED</c> (index ≥ NUM_RECORDS), <c>OOB_SELECT_STRUCTURED_WITH_OFFSET</c>.</summary>
        public const uint OobSelectStructured = 1, OobSelectStructuredWithOffset = 0;

        /// <summary>
        /// <c>radv_write_vertex_descriptor()</c> for static vertex input on GFX11: the binding's buffer from its offset,
        /// <paramref name="stride"/>, its size in whole vertices (bytes when the stride is 0), <c>32_UINT</c> with the
        /// identity swizzle (the shader formats the data itself), structured bounds, raw without a stride.
        /// </summary>
        public static void Vertex(Span<uint> words, ulong address, ulong size, uint stride)
        {
            if (address == 0)
            {
                words[..Dwords].Clear();
                return;
            }
            uint records = stride != 0 ? (uint)Math.Min((size + stride - 1) / stride, uint.MaxValue) : (uint)Math.Min(size, uint.MaxValue);
            words[0] = (uint)address;
            words[1] = (uint)(address >> 32) & Word1BaseAddressHiMask | stride << Word1StrideShift & Word1StrideMask;
            words[2] = records;
            words[3] = SqSelX << Word3DstSelXShift | SqSelY << Word3DstSelYShift | SqSelZ << Word3DstSelZShift | SqSelW << Word3DstSelWShift
                       | Format32Uint << Word3FormatShift | (stride != 0 ? OobSelectStructured : OobSelectRaw) << Word3OobSelectShift;
        }

        /// <summary>
        /// <c>ac_build_attr_ring_descriptor()</c>: GFX11's attribute ring of <paramref name="bytes"/>, <c>32_32_32_32_FLOAT</c>,
        /// structured with offset, 16-byte swizzle (<c>SWIZZLE_ENABLE</c> 3), index stride 32 elements (2), no stride.
        /// </summary>
        public static void AttributeRing(Span<uint> words, ulong address, uint bytes)
        {
            const uint swizzle16Bytes = 3, indexStride32 = 2;
            words[0] = (uint)address;
            words[1] = (uint)(address >> 32) & Word1BaseAddressHiMask | swizzle16Bytes << Word1SwizzleEnableShift;
            words[2] = bytes;
            words[3] = SqSelX << Word3DstSelXShift | SqSelY << Word3DstSelYShift | SqSelZ << Word3DstSelZShift | SqSelW << Word3DstSelWShift
                       | Format32x4Float << Word3FormatShift | indexStride32 << Word3IndexStrideShift | OobSelectStructuredWithOffset << Word3OobSelectShift;
        }

        /// <summary>The 48-bit base address, sign-extended from bit 47 as shaders form addresses.</summary>
        public static ulong Base(ReadOnlySpan<uint> words)
        {
            ulong address = words[0] | (ulong)(words[1] & Word1BaseAddressHiMask) << 32;
            return (address & (1UL << 47)) != 0 ? address | 0xFFFF_0000_0000_0000 : address;
        }

        public static uint Stride(ReadOnlySpan<uint> words) => (words[1] & Word1StrideMask) >> Word1StrideShift;

        public static uint OobSelect(ReadOnlySpan<uint> words) => (words[3] & Word3OobSelectMask) >> Word3OobSelectShift;
    }
}

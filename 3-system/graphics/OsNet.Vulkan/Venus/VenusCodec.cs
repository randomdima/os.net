using System;
using System.Buffers.Binary;
using System.Threading;

namespace OsNet.Vulkan.Venus
{
    /// <summary>
    /// Writes a Venus command stream into memory the caller owns (venus-protocol's <c>vn_cs_encoder</c>): 32-bit words,
    /// little-endian; padding is zeroed, so a stream is byte for byte reproducible.
    /// </summary>
    /// <remarks>
    /// Running out of room sets <see cref="Overflowed"/> and drops the rest of the command instead of throwing: the
    /// caller grows its buffer and encodes the command again, so the generated code needs no size pass.
    /// </remarks>
    public unsafe struct VnEncoder
    {
        public byte* Start;
        public byte* Cursor;
        public byte* End;
        public bool Overflowed;

        public VnEncoder(byte* start, int length)
        {
            Start = start;
            Cursor = start;
            End = start + length;
            Overflowed = false;
        }

        public readonly int Length => (int)(Cursor - Start);

        public void Write(ulong size, void* data, ulong dataSize)
        {
            if (Overflowed || size > (ulong)(End - Cursor) || dataSize > size)
            {
                Overflowed = true;
                return;
            }
            Buffer.MemoryCopy(data, Cursor, (long)size, (long)dataSize);
            new Span<byte>(Cursor + dataSize, (int)(size - dataSize)).Clear();
            Cursor += size;
        }
    }

    /// <summary>
    /// Reads a Venus reply stream (<c>vn_cs_decoder</c>). Reading past its end, or a reply that contradicts what was
    /// asked (another command type, an array of another length), makes it fatal: nothing more is read, and what was
    /// not read stays as the caller left it.
    /// </summary>
    public unsafe struct VnDecoder
    {
        public byte* Cursor;
        public byte* End;
        public bool Fatal;

        public VnDecoder(byte* start, int length)
        {
            Cursor = start;
            End = start + length;
            Fatal = false;
        }

        public void Read(ulong size, void* data, ulong dataSize)
        {
            if (Fatal || size > (ulong)(End - Cursor) || dataSize > size)
            {
                Fatal = true;
                return;
            }
            Buffer.MemoryCopy(Cursor, data, (long)dataSize, (long)dataSize);
            Cursor += size;
        }

        public readonly bool Peek(ulong size, void* data)
        {
            if (Fatal || size > (ulong)(End - Cursor))
                return false;
            Buffer.MemoryCopy(Cursor, data, (long)size, (long)size);
            return true;
        }
    }

    /// <summary>The scalar and array primitives the generated encoder is written in (venus-protocol's vn_protocol_driver_types.h).</summary>
    public static unsafe partial class VenusProtocol
    {
        /// <summary>The renderer's protocol: its vk.xml version and the extensions it knows (the Venus capset), as Mesa's <c>vn_cs_renderer_protocol_info</c>.</summary>
        private static uint s_apiVersion = uint.MaxValue;
        private static uint[] s_extensions;

        /// <summary>
        /// What the renderer's capset says it speaks; until set, every structure is assumed known. Bit 0 clear in
        /// <paramref name="extensionMask"/> means every extension (Mesa's rule).
        /// </summary>
        public static void SetRendererProtocol(uint vkXmlVersion, ReadOnlySpan<uint> extensionMask)
        {
            uint[] extensions = null;
            if (extensionMask.Length > 0 && (extensionMask[0] & 1) != 0)
                extensions = extensionMask.ToArray();
            Volatile.Write(ref s_extensions, extensions);
            s_apiVersion = vkXmlVersion;
        }

        public static bool vn_cs_renderer_protocol_has_api_version(uint apiVersion) => s_apiVersion >= apiVersion;

        public static bool vn_cs_renderer_protocol_has_extension(uint number)
        {
            uint[] extensions = Volatile.Read(ref s_extensions);
            return extensions == null || (number / 32 < extensions.Length && (extensions[number / 32] & (1u << (int)(number % 32))) != 0);
        }

        public static void vn_cs_decoder_set_fatal(VnDecoder* dec) => dec->Fatal = true;

        /// <summary>A member the protocol cannot carry (an allocator's callbacks): the front end never passes one.</summary>
        public static void vn_unsupported() => throw new NotSupportedException("venus: a value the protocol cannot encode");

        private static ulong Padded(ulong size) => (size + 3) & ~3ul;

        public static void vn_encode_VkCommandTypeEXT(VnEncoder* enc, VkCommandTypeEXT* val) => vn_encode_int32_t(enc, (int*)val);
        public static void vn_decode_VkCommandTypeEXT(VnDecoder* dec, VkCommandTypeEXT* val) => vn_decode_int32_t(dec, (int*)val);

        public static void vn_encode_uint32_t(VnEncoder* enc, uint* val) => enc->Write(4, val, 4);
        public static void vn_decode_uint32_t(VnDecoder* dec, uint* val) => dec->Read(4, val, 4);
        public static void vn_encode_int32_t(VnEncoder* enc, int* val) => enc->Write(4, val, 4);
        public static void vn_decode_int32_t(VnDecoder* dec, int* val) => dec->Read(4, val, 4);
        public static void vn_encode_uint64_t(VnEncoder* enc, ulong* val) => enc->Write(8, val, 8);
        public static void vn_decode_uint64_t(VnDecoder* dec, ulong* val) => dec->Read(8, val, 8);
        public static void vn_encode_int64_t(VnEncoder* enc, long* val) => enc->Write(8, val, 8);
        public static void vn_decode_int64_t(VnDecoder* dec, long* val) => dec->Read(8, val, 8);
        public static void vn_encode_float(VnEncoder* enc, float* val) => enc->Write(4, val, 4);
        public static void vn_decode_float(VnDecoder* dec, float* val) => dec->Read(4, val, 4);

        /// <summary>A single byte still takes a word.</summary>
        public static void vn_encode_uint8_t(VnEncoder* enc, byte* val) => enc->Write(4, val, 1);
        public static void vn_decode_uint8_t(VnDecoder* dec, byte* val) => dec->Read(4, val, 1);

        public static void vn_encode_size_t(VnEncoder* enc, nuint* val)
        {
            ulong value = *val;
            vn_encode_uint64_t(enc, &value);
        }

        public static void vn_decode_size_t(VnDecoder* dec, nuint* val)
        {
            ulong value = 0;
            vn_decode_uint64_t(dec, &value);
            *val = (nuint)value;
        }

        public static void vn_encode_uint32_t_array(VnEncoder* enc, uint* val, ulong count) => enc->Write(count * 4, val, count * 4);
        public static void vn_decode_uint32_t_array(VnDecoder* dec, uint* val, ulong count) => dec->Read(count * 4, val, count * 4);
        public static void vn_encode_int32_t_array(VnEncoder* enc, int* val, ulong count) => enc->Write(count * 4, val, count * 4);
        public static void vn_decode_int32_t_array(VnDecoder* dec, int* val, ulong count) => dec->Read(count * 4, val, count * 4);
        public static void vn_encode_uint64_t_array(VnEncoder* enc, ulong* val, ulong count) => enc->Write(count * 8, val, count * 8);
        public static void vn_decode_uint64_t_array(VnDecoder* dec, ulong* val, ulong count) => dec->Read(count * 8, val, count * 8);
        public static void vn_encode_float_array(VnEncoder* enc, float* val, ulong count) => enc->Write(count * 4, val, count * 4);
        public static void vn_decode_float_array(VnDecoder* dec, float* val, ulong count) => dec->Read(count * 4, val, count * 4);
        public static void vn_encode_uint8_t_array(VnEncoder* enc, byte* val, ulong count) => enc->Write(Padded(count), val, count);
        public static void vn_decode_uint8_t_array(VnDecoder* dec, byte* val, ulong count) => dec->Read(Padded(count), val, count);
        public static void vn_encode_size_t_array(VnEncoder* enc, nuint* val, ulong count) => vn_encode_uint64_t_array(enc, (ulong*)val, count);
        public static void vn_decode_size_t_array(VnDecoder* dec, nuint* val, ulong count) => vn_decode_uint64_t_array(dec, (ulong*)val, count);

        public static void vn_encode_blob_array(VnEncoder* enc, void* val, ulong size) => enc->Write(Padded(size), val, size);
        public static void vn_decode_blob_array(VnDecoder* dec, void* val, ulong size) => dec->Read(Padded(size), val, size);

        public static void vn_encode_char_array(VnEncoder* enc, byte* val, ulong size) => vn_encode_blob_array(enc, val, size);

        public static void vn_decode_char_array(VnDecoder* dec, byte* val, ulong size)
        {
            vn_decode_blob_array(dec, val, size);
            if (size != 0)
                val[size - 1] = 0;
            else
                dec->Fatal = true;
        }

        public static void vn_encode_array_size(VnEncoder* enc, ulong size) => vn_encode_uint64_t(enc, &size);

        public static ulong vn_decode_array_size(VnDecoder* dec, ulong expectedSize)
        {
            ulong size = 0;
            vn_decode_uint64_t(dec, &size);
            if (size != expectedSize)
            {
                dec->Fatal = true;
                size = 0;
            }
            return size;
        }

        public static ulong vn_decode_array_size_unchecked(VnDecoder* dec)
        {
            ulong size = 0;
            vn_decode_uint64_t(dec, &size);
            return size;
        }

        /// <summary>Whether an array follows (its size is not 0), without consuming the size.</summary>
        public static bool vn_peek_array_size(VnDecoder* dec)
        {
            ulong size = 0;
            return dec->Peek(8, &size) && size != 0;
        }

        public static bool vn_encode_simple_pointer(VnEncoder* enc, void* val)
        {
            vn_encode_array_size(enc, val != null ? 1ul : 0ul);
            return val != null;
        }

        public static bool vn_decode_simple_pointer(VnDecoder* dec) => vn_decode_array_size_unchecked(dec) != 0;

        /// <summary>Byte by byte: a vectorised search could read past the terminator into an unmapped page.</summary>
        public static nuint strlen(byte* text)
        {
            nuint length = 0;
            while (text[length] != 0)
                length++;
            return length;
        }
    }
}

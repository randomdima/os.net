using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OsNet.Kernel.Console
{
    /// <summary>Bitmap console font in PSF1 or PSF2 format (Linux console fonts), embedded by 1-boot/machine/boot/entry.S.</summary>
    internal static unsafe class PsfFont
    {
        private const ushort Psf1Magic = 0x0436;
        private const byte Psf1Mode512 = 0x01;
        private const byte Psf1ModeHasTable = 0x02;
        private const ushort Psf1Separator = 0xFFFF;
        private const ushort Psf1StartSequence = 0xFFFE;

        private const uint Psf2Magic = 0x864A_B572;
        private const uint Psf2HasTable = 0x01;
        private const byte Psf2Separator = 0xFF;
        private const byte Psf2StartSequence = 0xFE;

        /// <summary>Code points covered by the lookup table; others fall back to the replacement glyph.</summary>
        private const int MappedCodePoints = 0x800;

        [RuntimeImport("osnet_console_font"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void FontStart();
        [RuntimeImport("osnet_console_font_end"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void FontEnd();

        [StructLayout(LayoutKind.Sequential)]
        private struct GlyphMap { public fixed ushort Index[MappedCodePoints]; }

#pragma warning disable CS0169 // accessed through `fixed`
        private static GlyphMap s_map;
#pragma warning restore CS0169

        private static byte* s_glyphs;
        private static uint s_glyphCount;
        private static uint s_bytesPerGlyph;
        private static uint s_replacement;

        public static uint Width { get; private set; }
        public static uint Height { get; private set; }
        public static uint BytesPerRow { get; private set; }

        public static bool Initialize()
        {
            byte* data = (byte*)(delegate*<void>)&FontStart;
            byte* end = (byte*)(delegate*<void>)&FontEnd;
            byte* table;

            if (*(ushort*)data == Psf1Magic)
            {
                byte mode = data[2];
                s_bytesPerGlyph = data[3];
                s_glyphCount = (mode & Psf1Mode512) != 0 ? 512u : 256u;
                Width = 8;
                Height = s_bytesPerGlyph;
                s_glyphs = data + 4;
                table = (mode & Psf1ModeHasTable) != 0 ? s_glyphs + s_glyphCount * s_bytesPerGlyph : null;
            }
            else if (*(uint*)data == Psf2Magic)
            {
                uint headerSize = ((uint*)data)[2];
                uint flags = ((uint*)data)[3];
                s_glyphCount = ((uint*)data)[4];
                s_bytesPerGlyph = ((uint*)data)[5];
                Height = ((uint*)data)[6];
                Width = ((uint*)data)[7];
                s_glyphs = data + headerSize;
                table = (flags & Psf2HasTable) != 0 ? s_glyphs + s_glyphCount * s_bytesPerGlyph : null;
            }
            else
            {
                return false;
            }
            BytesPerRow = (Width + 7) / 8;

            fixed (ushort* map = s_map.Index)
            {
                // Without a table, glyph n is code point n (CP437-style fonts).
                for (uint c = 0; c < MappedCodePoints; c++)
                    map[c] = (ushort)(c < s_glyphCount ? c : 0);
                if (table != null)
                    ReadUnicodeTable(map, table, end, *(ushort*)data == Psf1Magic);
                s_replacement = map['?'];
            }
            return true;
        }

        /// <summary>Glyph bitmap for <paramref name="codePoint"/>: <see cref="Height"/> rows of <see cref="BytesPerRow"/> bytes, MSB first.</summary>
        public static byte* Glyph(char codePoint)
        {
            uint index;
            fixed (ushort* map = s_map.Index)
                index = codePoint < MappedCodePoints ? map[codePoint] : s_replacement;
            return s_glyphs + index * s_bytesPerGlyph;
        }

        private static void ReadUnicodeTable(ushort* map, byte* table, byte* end, bool psf1)
        {
            for (uint c = 0; c < MappedCodePoints; c++)
                map[c] = 0;

            byte* p = table;
            for (uint glyph = 0; glyph < s_glyphCount && p < end; glyph++)
            {
                if (psf1)
                {
                    // uint16 code points; 0xFFFE starts combining sequences (skipped); 0xFFFF ends the glyph's entry.
                    bool inSequence = false;
                    for (; p + 1 < end; p += 2)
                    {
                        ushort value = *(ushort*)p;
                        if (value == Psf1Separator) { p += 2; break; }
                        if (value == Psf1StartSequence) { inSequence = true; continue; }
                        if (!inSequence && value < MappedCodePoints && map[value] == 0)
                            map[value] = (ushort)glyph;
                    }
                }
                else
                {
                    // UTF-8 code points; 0xFE starts sequences (skipped); 0xFF ends the glyph's entry.
                    bool inSequence = false;
                    while (p < end)
                    {
                        byte b = *p;
                        if (b == Psf2Separator) { p++; break; }
                        if (b == Psf2StartSequence) { inSequence = true; p++; continue; }
                        uint codePoint = DecodeUtf8(ref p);
                        if (!inSequence && codePoint < MappedCodePoints && map[codePoint] == 0)
                            map[codePoint] = (ushort)glyph;
                    }
                }
            }
        }

        private static uint DecodeUtf8(ref byte* p)
        {
            byte b = *p++;
            if (b < 0x80) return b;
            int extra = b >= 0xF0 ? 3 : b >= 0xE0 ? 2 : 1;
            uint value = (uint)(b & (0x3F >> extra));
            for (int i = 0; i < extra; i++)
                value = (value << 6) | (uint)(*p++ & 0x3F);
            return value;
        }
    }
}

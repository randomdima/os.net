using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace OsNet.Drivers.Display
{
    /// <summary>A PSF1 or PSF2 bitmap font (Linux console fonts), with its Unicode table when it has one.</summary>
    internal sealed class PsfFont
    {
        private const ushort Psf1Magic = 0x0436;
        private const uint Psf2Magic = 0x864A_B572;

        private readonly byte[] _glyphs;
        private readonly int _bytesPerGlyph;
        private readonly int _bytesPerRow;
        private readonly Dictionary<int, int> _map;
        private readonly int _glyphCount;
        private readonly int _replacement;

        private PsfFont(byte[] glyphs, int glyphCount, int bytesPerGlyph, int width, int height, Dictionary<int, int> map)
        {
            _glyphs = glyphs;
            _glyphCount = glyphCount;
            _bytesPerGlyph = bytesPerGlyph;
            Width = width;
            Height = height;
            _bytesPerRow = (width + 7) / 8;
            _map = map;
            int replacement = Index(0xFFFD);
            _replacement = replacement >= 0 ? replacement : Index('?');
        }

        public int Width { get; }
        public int Height { get; }

        public static PsfFont Parse(ReadOnlySpan<byte> data)
        {
            if (data.Length >= 4 && BinaryPrimitives.ReadUInt16LittleEndian(data) == Psf1Magic)
            {
                byte mode = data[2];
                int bytesPerGlyph = data[3];
                int count = (mode & 0x01) != 0 ? 512 : 256;
                ReadOnlySpan<byte> glyphs = data.Slice(4, count * bytesPerGlyph);
                Dictionary<int, int> map = (mode & 0x02) != 0 ? Psf1Table(data.Slice(4 + count * bytesPerGlyph), count) : null;
                return new PsfFont(glyphs.ToArray(), count, bytesPerGlyph, 8, bytesPerGlyph, map);
            }
            if (data.Length >= 32 && BinaryPrimitives.ReadUInt32LittleEndian(data) == Psf2Magic)
            {
                int headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8));
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12));
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16));
                int bytesPerGlyph = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20));
                int height = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24));
                int width = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(28));
                ReadOnlySpan<byte> glyphs = data.Slice(headerSize, count * bytesPerGlyph);
                Dictionary<int, int> map = (flags & 1) != 0 ? Psf2Table(data.Slice(headerSize + count * bytesPerGlyph), count) : null;
                return new PsfFont(glyphs.ToArray(), count, bytesPerGlyph, width, height, map);
            }
            return null;
        }

        /// <summary>Row <paramref name="y"/> of the glyph for <paramref name="c"/>, one bit per pixel, most significant first.</summary>
        public ReadOnlySpan<byte> GlyphRow(char c, int y)
            => _glyphs.AsSpan(GlyphFor(c) * _bytesPerGlyph + y * _bytesPerRow, _bytesPerRow);

        private int GlyphFor(char c)
        {
            int index = Index(c);
            return index >= 0 ? index : _replacement < 0 ? 0 : _replacement;
        }

        private int Index(int codePoint)
        {
            if (_map == null)
                return codePoint < _glyphCount ? codePoint : -1;
            return _map.TryGetValue(codePoint, out int glyph) ? glyph : -1;
        }

        /// <summary>PSF1: per glyph, UCS-2 code points, 0xFFFE starting sequences (skipped), 0xFFFF ending the entry.</summary>
        private static Dictionary<int, int> Psf1Table(ReadOnlySpan<byte> table, int count)
        {
            var map = new Dictionary<int, int>();
            int glyph = 0;
            bool inSequence = false;
            for (int i = 0; i + 1 < table.Length && glyph < count; i += 2)
            {
                ushort unit = BinaryPrimitives.ReadUInt16LittleEndian(table.Slice(i));
                if (unit == 0xFFFF)
                {
                    glyph++;
                    inSequence = false;
                }
                else if (unit == 0xFFFE)
                    inSequence = true;
                else if (!inSequence)
                    map.TryAdd(unit, glyph);
            }
            return map;
        }

        /// <summary>PSF2: per glyph, UTF-8 code points, 0xFE starting sequences (skipped), 0xFF ending the entry.</summary>
        private static Dictionary<int, int> Psf2Table(ReadOnlySpan<byte> table, int count)
        {
            var map = new Dictionary<int, int>();
            int glyph = 0;
            int start = 0;
            bool inSequence = false;
            for (int i = 0; i < table.Length && glyph < count; i++)
            {
                byte b = table[i];
                if (b != 0xFF && b != 0xFE)
                    continue;
                if (!inSequence && i > start)
                {
                    foreach (Rune rune in Encoding.UTF8.GetString(table.Slice(start, i - start)).EnumerateRunes())
                        map.TryAdd(rune.Value, glyph);
                }
                if (b == 0xFF)
                {
                    glyph++;
                    inSequence = false;
                }
                else
                {
                    inSequence = true;
                }
                start = i + 1;
            }
            return map;
        }
    }
}

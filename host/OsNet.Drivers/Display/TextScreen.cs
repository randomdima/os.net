using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Display
{
    /// <summary>
    /// The boot framebuffer as a text screen (Tech-Debt R12): a grid of character cells, drawn with a PSF console font.
    /// A write changes the grid and marks the rows it touched; once it is done, only those rows are drawn, so scrolling
    /// costs one redraw per write instead of one copy of the screen per line.
    /// </summary>
    /// <remarks>
    /// The framebuffer is mapped write-combining and only ever written. While this screen holds it, the nucleus log stays
    /// on serial; disposing gives it back.
    /// </remarks>
    public sealed unsafe class FramebufferScreen : ITextScreen, IDisposable
    {
        private const uint Foreground = 0xD0D0D0;
        private const uint Background = 0x101418;
        private const int TabWidth = 8;

        private readonly byte* _framebuffer;
        private readonly int _pitch;
        private readonly uint _foreground;
        private readonly uint _background;
        private readonly PsfFont _font;
        private readonly char[] _cells;
        private readonly bool[] _dirty;
        private readonly uint[] _line;
        private readonly Lock _lock = new Lock();
        private int _column;
        private int _row;
        private bool _released;

        private FramebufferScreen(FramebufferInfo info, PsfFont font)
        {
            _framebuffer = (byte*)info.Address;
            _pitch = (int)info.Pitch;
            _font = font;
            PixelWidth = (int)info.Width;
            PixelHeight = (int)info.Height;
            Columns = PixelWidth / font.Width;
            Rows = PixelHeight / font.Height;
            _foreground = Pack(info, Foreground);
            _background = Pack(info, Background);
            _cells = new char[Columns * Rows];
            _cells.AsSpan().Fill(' ');
            _dirty = new bool[Rows];
            _dirty.AsSpan().Fill(true);
            _line = new uint[PixelWidth];
            Flush();
        }

        /// <summary>Takes the framebuffer from the nucleus; null if there is none (or it is held), or the font is unusable.</summary>
        /// <param name="font">A PSF1 or PSF2 font file.</param>
        public static FramebufferScreen Claim(ReadOnlySpan<byte> font)
        {
            PsfFont parsed = PsfFont.Parse(font);
            if (parsed == null)
                return null;
            FramebufferInfo info;
            if (Nucleus.FramebufferClaim(&info) != 0)
                return null;
            if (info.BitsPerPixel != 32)
            {
                Nucleus.FramebufferRelease();
                return null;
            }
            return new FramebufferScreen(info, parsed);
        }

        public int Columns { get; }
        public int Rows { get; }
        public int PixelWidth { get; }
        public int PixelHeight { get; }

        public void Write(ReadOnlySpan<char> text)
        {
            lock (_lock)
            {
                if (_released)
                    return;
                foreach (char c in text)
                    Put(c);
                Flush();
            }
        }

        private void Put(char c)
        {
            switch (c)
            {
                case '\n':
                    _column = 0;
                    NextRow();
                    return;
                case '\r':
                    _column = 0;
                    return;
                case '\b':
                    if (_column > 0)
                        _column--;
                    return;
                case '\t':
                    do
                        Put(' ');
                    while (_column % TabWidth != 0);
                    return;
            }
            if (c < ' ')
                return;
            if (_column == Columns)
            {
                _column = 0;
                NextRow();
            }
            _cells[_row * Columns + _column++] = c;
            _dirty[_row] = true;
        }

        private void NextRow()
        {
            if (_row + 1 < Rows)
            {
                _row++;
                return;
            }
            _cells.AsSpan(Columns).CopyTo(_cells);
            _cells.AsSpan((Rows - 1) * Columns).Fill(' ');
            _dirty.AsSpan().Fill(true);
        }

        /// <summary>Draws the dirty rows: each pixel line is built in memory, then copied to the framebuffer in one go.</summary>
        private void Flush()
        {
            for (int row = 0; row < Rows; row++)
            {
                if (!_dirty[row])
                    continue;
                _dirty[row] = false;
                ReadOnlySpan<char> cells = _cells.AsSpan(row * Columns, Columns);
                for (int y = 0; y < _font.Height; y++)
                {
                    Span<uint> line = _line;
                    for (int column = 0; column < cells.Length; column++)
                    {
                        ReadOnlySpan<byte> bits = _font.GlyphRow(cells[column], y);
                        Span<uint> cell = line.Slice(column * _font.Width, _font.Width);
                        for (int x = 0; x < cell.Length; x++)
                            cell[x] = (bits[x >> 3] & (0x80 >> (x & 7))) != 0 ? _foreground : _background;
                    }
                    line.Slice(Columns * _font.Width).Fill(_background);
                    line.CopyTo(new Span<uint>(_framebuffer + (long)(row * _font.Height + y) * _pitch, PixelWidth));
                }
            }
        }

        private static uint Pack(FramebufferInfo info, uint rgb)
        {
            uint r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
            return Scale(r, info.RedSize) << info.RedShift | Scale(g, info.GreenSize) << info.GreenShift | Scale(b, info.BlueSize) << info.BlueShift;

            static uint Scale(uint value, byte bits) => bits >= 8 ? value << (bits - 8) : value >> (8 - bits);
        }

        /// <summary>Gives the framebuffer back to the nucleus, which clears it and draws its log there again.</summary>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_released)
                    return;
                _released = true;
            }
            Nucleus.FramebufferRelease();
        }
    }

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

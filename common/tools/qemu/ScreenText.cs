using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OsNet.Qemu
{
    /// <summary>
    /// The text on the guest's screen, read back from a QEMU screendump with the console font: the transcript of a
    /// machine without a serial port. Both of os.net's consoles draw the font's glyphs at whole-pixel scales in a grid
    /// from the top left, light on dark (1-boot's FramebufferConsole, 3-system's TextScreen); the scale is the one that
    /// recognises the most cells. Anything else on the screen (firmware, Limine) reads as '?'.
    /// </summary>
    public sealed class ScreenText
    {
        private const int GlyphWidth = 8;
        private const int MaxScale = 3;
        /// <summary>Between the consoles' background (green 0x14) and text (0xD0).</summary>
        private const int LitGreen = 0x70;

        private readonly int glyphHeight;
        private readonly Dictionary<string, char> glyphs = [];

        /// <param name="fontPath">The PSF1 font both consoles draw with (common/third_party/fonts/terminus/ter-v16n.psf).</param>
        public ScreenText(string fontPath)
        {
            byte[] font = File.ReadAllBytes(fontPath);
            if (font.Length < 4 || font[0] != 0x36 || font[1] != 0x04)
                throw new FormatException($"{fontPath}: not a PSF1 font");
            int count = (font[2] & 0x01) != 0 ? 512 : 256;
            glyphHeight = font[3];
            int table = 4 + count * glyphHeight;
            var firstCodePoint = new char[count];
            if ((font[2] & 0x02) == 0)
            {
                for (int glyph = 0; glyph < count; glyph++)
                    firstCodePoint[glyph] = (char)glyph;
            }
            for (int glyph = 0, at = table; (font[2] & 0x02) != 0 && glyph < count && at + 1 < font.Length; glyph++)
            {
                for (ushort code; at + 1 < font.Length && (code = BitConverter.ToUInt16(font, at)) != 0xFFFF; at += 2)
                {
                    if (firstCodePoint[glyph] == '\0' && code != 0xFFFE)
                        firstCodePoint[glyph] = (char)code;
                }
                at += 2;
            }
            // Glyphs drawn alike (a space and a no-break space) read as the ASCII one.
            foreach (int glyph in Enumerable.Range(0, count).OrderBy(g => firstCodePoint[g] is > '\0' and < '\x80' ? 0 : 1))
            {
                if (firstCodePoint[glyph] != '\0')
                    glyphs.TryAdd(Convert.ToHexString(font, 4 + glyph * glyphHeight, glyphHeight), firstCodePoint[glyph]);
            }
        }

        /// <summary>The screen in <paramref name="ppmPath"/>, a binary PPM as QEMU's screendump writes it: one line per row, trailing spaces cut.</summary>
        public string Read(string ppmPath)
        {
            (int width, int height, byte[] pixels, int offset) = ReadPpm(ppmPath);
            string best = "";
            int bestRecognised = -1;
            for (int scale = 1; scale <= MaxScale; scale++)
            {
                (string text, int recognised) = Decode(width, height, pixels, offset, scale);
                if (recognised > bestRecognised)
                    (best, bestRecognised) = (text, recognised);
            }
            return best;
        }

        private (string Text, int Recognised) Decode(int width, int height, byte[] pixels, int offset, int scale)
        {
            int cellWidth = GlyphWidth * scale, cellHeight = glyphHeight * scale;
            int columns = width / cellWidth, rows = height / cellHeight;
            var text = new StringBuilder();
            var line = new StringBuilder();
            var bits = new byte[glyphHeight];
            int recognised = 0;
            for (int row = 0; row < rows; row++)
            {
                line.Clear();
                for (int column = 0; column < columns; column++)
                {
                    for (int y = 0; y < glyphHeight; y++)
                    {
                        byte rowBits = 0;
                        int pixelRow = offset + ((row * cellHeight + y * scale) * width + column * cellWidth) * 3;
                        for (int x = 0; x < GlyphWidth; x++)
                        {
                            if (pixels[pixelRow + x * scale * 3 + 1] > LitGreen)
                                rowBits |= (byte)(0x80 >> x);
                        }
                        bits[y] = rowBits;
                    }
                    if (glyphs.TryGetValue(Convert.ToHexString(bits), out char c))
                    {
                        if (c != ' ')
                            recognised++;
                        line.Append(c);
                    }
                    else
                        line.Append('?');
                }
                text.Append(line.ToString().TrimEnd()).Append('\n');
            }
            return (text.ToString().TrimEnd('\n') + "\n", recognised);
        }

        private static (int Width, int Height, byte[] Pixels, int Offset) ReadPpm(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            int at = 0;
            string Token()
            {
                while (at < data.Length && char.IsWhiteSpace((char)data[at]))
                    at++;
                int start = at;
                while (at < data.Length && !char.IsWhiteSpace((char)data[at]))
                    at++;
                return Encoding.ASCII.GetString(data, start, at - start);
            }
            if (Token() != "P6")
                throw new FormatException($"{path}: not a binary PPM");
            int width = int.Parse(Token(), CultureInfo.InvariantCulture), height = int.Parse(Token(), CultureInfo.InvariantCulture);
            if (Token() != "255")
                throw new FormatException($"{path}: not 8 bits per channel");
            at++;                                               // the one whitespace byte before the pixels
            if (data.Length - at < width * height * 3)
                throw new FormatException($"{path}: truncated");
            return (width, height, data, at);
        }
    }
}

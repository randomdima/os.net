using System;
using System.Collections.Generic;

namespace OsNet.Ui.Text
{
    /// <summary>
    /// A shaped glyph: the glyph, the UTF-16 index of the first character it came from (its cluster), its advance and its
    /// offset, in font units (y up).
    /// </summary>
    public readonly record struct ShapedGlyph(int Glyph, int Cluster, int Advance, int OffsetX = 0, int OffsetY = 0);

    /// <summary>
    /// U1's shaper (UI-Engine-Plan.md §4.6): a run of one font, Latin, left to right, shaped as HarfBuzz shapes it with
    /// its default features for the vendored fonts: characters to glyphs, advances, then pair kerning. Complex scripts
    /// come later through a HarfBuzz or HarfRust port.
    /// </summary>
    public static class Shaper
    {
        public static void Shape(Font font, ReadOnlySpan<char> text, List<ShapedGlyph> glyphs)
        {
            glyphs.Clear();
            for (int i = 0; i < text.Length;)
            {
                int start = i;
                int codePoint = text[i++];
                if (char.IsHighSurrogate((char)codePoint) && i < text.Length && char.IsLowSurrogate(text[i]))
                    codePoint = char.ConvertToUtf32((char)codePoint, text[i++]);
                int glyph = font.GlyphFor(codePoint);
                glyphs.Add(new ShapedGlyph(glyph, start, font.Advance(glyph)));
            }
            font.Kerning.Apply(glyphs);
        }
    }
}

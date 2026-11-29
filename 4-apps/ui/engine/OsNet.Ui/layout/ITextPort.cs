using System;
using System.Collections.Generic;
using OsNet.Ui.Css;

namespace OsNet.Ui.Layout
{
    /// <summary>A font's vertical metrics at a size, in px, rounded as Chromium rounds them (ascent and descent to whole pixels).</summary>
    public readonly record struct FontMetrics(float Ascent, float Descent, float LineGap)
    {
        /// <summary>The height of a lower-case x in px, unrounded.</summary>
        public float XHeight { get; init; }
    }

    /// <summary>A shaped glyph as layout sees it: the glyph, the UTF-16 index it came from, and its advance in px.</summary>
    public readonly record struct TextGlyph(int Glyph, int Cluster, float Advance);

    /// <summary>
    /// The text port (UI-Engine-Plan.md §4.6): what layout and paint need of fonts and text, implemented by the text
    /// library. Called per run, never per glyph.
    /// </summary>
    public interface ITextPort
    {
        /// <summary>The font for a style's family list, weight and slant: an id the other calls take.</summary>
        int MatchFont(FontFamily[] families, int weight, bool italic);

        FontMetrics Metrics(int font, float size);

        /// <summary>A font's family, weight and slant, as dumps name it: ids depend on the order fonts were first matched.</summary>
        string FontName(int font);

        /// <summary>Shapes <paramref name="text"/> in <paramref name="font"/> at <paramref name="size"/> px into <paramref name="glyphs"/> (cleared first).</summary>
        void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs);

        /// <summary>The positions in <paramref name="text"/> before which a line may break (cleared first); mandatory ones are flagged.</summary>
        void FindBreaks(ReadOnlySpan<char> text, List<(int Position, bool Mandatory)> breaks);
    }
}

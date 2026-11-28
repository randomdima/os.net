using System;
using System.Collections.Generic;
using OsNet.Ui.Layout;

namespace OsNet.Ui.Text
{
    /// <summary>The text port (UI-Engine-Plan.md §4.6) over a <see cref="FontSet"/>: matching, metrics, shaping and line breaks.</summary>
    public sealed class TextPort : ITextPort
    {
        private readonly FontSet _fonts;
        private readonly List<Font> _byId = new List<Font>();
        private readonly List<ShapedGlyph> _shaped = new List<ShapedGlyph>();
        private readonly List<BreakOpportunity> _breaks = new List<BreakOpportunity>();
        private string[] _names = new string[8];

        public TextPort(FontSet fonts) => _fonts = fonts;

        public static TextPort Load(string directory)
        {
            var errors = new List<string>();
            FontSet fonts = FontSet.Load(directory, errors);
            if (errors.Count > 0)
                throw new InvalidOperationException("fonts the reader refuses: " + string.Join("; ", errors));
            return new TextPort(fonts);
        }

        public Font Font(int id) => _byId[id];

        public int MatchFont(Css.FontFamily[] families, int weight, bool italic)
        {
            if (_names.Length < families.Length)
                _names = new string[families.Length];
            for (int i = 0; i < families.Length; i++)
                _names[i] = families[i].Name;
            Font font = _fonts.Match(_names.AsSpan(0, families.Length), weight, italic).Font;
            int id = _byId.IndexOf(font);
            if (id < 0)
            {
                id = _byId.Count;
                _byId.Add(font);
            }
            return id;
        }

        /// <summary>
        /// Ascent, descent and line gap rounded to whole pixels, as Chromium's SimpleFontData rounds Skia's metrics; a
        /// descent rounded down takes a pixel from the ascent, so the glyphs below the baseline fit (found by probing).
        /// </summary>
        public FontMetrics Metrics(int font, float size)
        {
            Font f = _byId[font];
            float scale = size / f.UnitsPerEm;
            float ascent = MathF.Round(f.Ascender * scale), descent = -f.Descender * scale, roundedDescent = MathF.Round(descent);
            if (roundedDescent < descent && ascent >= 1)
            {
                ascent--;
                roundedDescent++;
            }
            return new FontMetrics(ascent, roundedDescent, MathF.Round(f.LineGap * scale));
        }

        public string FontName(int font)
        {
            Font f = _byId[font];
            return $"{f.FamilyName} {f.Weight}{(f.IsItalic ? " italic" : "")}";
        }

        public void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs)
        {
            Font f = _byId[font];
            Shaper.Shape(f, text, _shaped);
            glyphs.Clear();
            float scale = size / f.UnitsPerEm;
            foreach (ShapedGlyph glyph in _shaped)
                glyphs.Add(new TextGlyph(glyph.Glyph, glyph.Cluster, glyph.Advance * scale));
        }

        public void FindBreaks(ReadOnlySpan<char> text, List<(int Position, bool Mandatory)> breaks)
        {
            LineBreaker.FindBreaks(text, _breaks);
            breaks.Clear();
            foreach (BreakOpportunity opportunity in _breaks)
                breaks.Add((opportunity.Position, opportunity.Mandatory));
        }
    }
}

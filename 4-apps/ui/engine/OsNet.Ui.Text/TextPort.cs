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

        /// <summary>Matches by family list, weight and slant, remembered per list (computed styles share their lists, so a reference identifies one).</summary>
        public int MatchFont(Css.FontFamily[] families, int weight, bool italic)
        {
            var key = (families, weight, italic);
            if (_matched.TryGetValue(key, out int known))
                return known;
            return _matched[key] = Match(families, weight, italic);
        }

        private readonly Dictionary<(Css.FontFamily[], int, bool), int> _matched = new Dictionary<(Css.FontFamily[], int, bool), int>(new MatchKeyComparer());

        /// <summary>Family lists by reference: equal lists in different styles only cost a second match.</summary>
        private sealed class MatchKeyComparer : IEqualityComparer<(Css.FontFamily[] Families, int Weight, bool Italic)>
        {
            public bool Equals((Css.FontFamily[] Families, int Weight, bool Italic) a, (Css.FontFamily[] Families, int Weight, bool Italic) b)
                => ReferenceEquals(a.Families, b.Families) && a.Weight == b.Weight && a.Italic == b.Italic;

            public int GetHashCode((Css.FontFamily[] Families, int Weight, bool Italic) key)
                => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Families), key.Weight, key.Italic);
        }

        private int Match(Css.FontFamily[] families, int weight, bool italic)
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
            if (_metrics.TryGetValue((font, size), out FontMetrics known))
                return known;
            return _metrics[(font, size)] = ComputeMetrics(font, size);
        }

        private readonly Dictionary<(int, float), FontMetrics> _metrics = new Dictionary<(int, float), FontMetrics>();

        private FontMetrics ComputeMetrics(int font, float size)
        {
            Font f = _byId[font];
            float scale = size / f.UnitsPerEm;
            float ascent = MathF.Round(f.Ascender * scale), descent = -f.Descender * scale, roundedDescent = MathF.Round(descent);
            if (roundedDescent < descent && ascent >= 1)
            {
                ascent--;
                roundedDescent++;
            }
            return new FontMetrics(ascent, roundedDescent, MathF.Round(f.LineGap * scale)) { XHeight = f.XHeight * scale };
        }

        public string FontName(int font)
        {
            Font f = _byId[font];
            return $"{f.FamilyName} {f.Weight}{(f.IsItalic ? " italic" : "")}";
        }

        /// <summary>Shapes through a cache per font keyed by the text (a layout shapes the same runs every pass); a hit allocates nothing.</summary>
        public void Shape(int font, float size, ReadOnlySpan<char> text, List<TextGlyph> glyphs)
        {
            Font f = _byId[font];
            while (_shapeCaches.Count <= font)
                _shapeCaches.Add(new Dictionary<string, ShapedGlyph[]>());
            Dictionary<string, ShapedGlyph[]> cache = _shapeCaches[font];
            Dictionary<string, ShapedGlyph[]>.AlternateLookup<ReadOnlySpan<char>> lookup = cache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(text, out ShapedGlyph[] shaped))
            {
                Shaper.Shape(f, text, _shaped);
                shaped = _shaped.ToArray();
                if (cache.Count >= MaxCachedRuns)
                    cache.Clear();
                lookup[text] = shaped;
            }
            glyphs.Clear();
            float scale = size / f.UnitsPerEm;
            foreach (ShapedGlyph glyph in shaped)
                glyphs.Add(new TextGlyph(glyph.Glyph, glyph.Cluster, glyph.Advance * scale));
        }

        /// <summary>Runs kept per font; past this the cache starts again (a page's distinct runs number in the thousands).</summary>
        private const int MaxCachedRuns = 16384;

        private readonly List<Dictionary<string, ShapedGlyph[]>> _shapeCaches = new List<Dictionary<string, ShapedGlyph[]>>();

        /// <summary>Breaks through a cache keyed by the text, as <see cref="Shape"/>: they depend on nothing else.</summary>
        public void FindBreaks(ReadOnlySpan<char> text, List<(int Position, bool Mandatory)> breaks)
        {
            Dictionary<string, (int, bool)[]>.AlternateLookup<ReadOnlySpan<char>> lookup = _breakCache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(text, out (int Position, bool Mandatory)[] found))
            {
                LineBreaker.FindBreaks(text, _breaks);
                found = new (int, bool)[_breaks.Count];
                for (int i = 0; i < found.Length; i++)
                    found[i] = (_breaks[i].Position, _breaks[i].Mandatory);
                if (_breakCache.Count >= MaxCachedRuns)
                    _breakCache.Clear();
                lookup[text] = found;
            }
            breaks.Clear();
            breaks.AddRange(found);
        }

        private readonly Dictionary<string, (int, bool)[]> _breakCache = new Dictionary<string, (int, bool)[]>();
    }
}

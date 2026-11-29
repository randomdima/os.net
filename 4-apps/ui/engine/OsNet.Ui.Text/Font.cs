using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace OsNet.Ui.Text
{
    /// <summary>One drawing step of a glyph outline, in font units: move, line, quadratic curve (through a control point), close.</summary>
    public readonly record struct OutlineStep(OutlineStepKind Kind, float X, float Y, float ControlX = 0, float ControlY = 0);

    public enum OutlineStepKind : byte
    {
        Move,
        Line,
        Quadratic,
        Close,
    }

    /// <summary>A glyph's ink box in font units, y up: left, top, width, and height (negative, downwards), as HarfBuzz reports extents.</summary>
    public readonly record struct GlyphExtents(int Left, int Top, int Width, int Height);

    /// <summary>
    /// A TrueType font (UI-Engine-Plan.md §4.6): its metrics, its character map, advances, and glyph outlines, read
    /// from the tables in place. Our own reader; stb_truetype and HarfBuzz are references (OS-Plan.md §5.4).
    /// </summary>
    /// <remarks>
    /// The character map is format 12 or format 4 (Unicode); composite glyphs may offset and scale their components, but
    /// not match points, which U1's fonts do not use. Outlines are drawn as HarfBuzz draws them, so they compare step
    /// for step with its output.
    /// </remarks>
    public sealed class Font
    {
        private static readonly uint Head = FontTable.TagOf("head"), Hhea = FontTable.TagOf("hhea"), Hmtx = FontTable.TagOf("hmtx"), Maxp = FontTable.TagOf("maxp"),
            Cmap = FontTable.TagOf("cmap"), Loca = FontTable.TagOf("loca"), Glyf = FontTable.TagOf("glyf"), Os2 = FontTable.TagOf("OS/2");

        private readonly FontFile _file;
        private readonly bool _longLoca;
        private readonly int _horizontalMetrics;
        private readonly int _cmapOffset;               // the chosen subtable, within the cmap table
        private readonly ushort _cmapFormat;
        private readonly ReadOnlyMemory<byte> _cmap, _hmtx, _loca, _glyf;

        /// <summary>The glyphs of the first code points, looked up once each (-1: not yet).</summary>
        private readonly int[] _latin = new int[0x250];

        private Font(FontFile file)
        {
            _file = file;
            ReadOnlySpan<byte> head = file.Table(Head), hhea = file.Table(Hhea), maxp = file.Table(Maxp);
            UnitsPerEm = U16(head, 18);
            _longLoca = I16(head, 50) != 0;
            GlyphCount = U16(maxp, 4);
            _horizontalMetrics = U16(hhea, 34);
            (Ascender, Descender, LineGap) = VerticalMetrics(file, hhea);
            (_cmapOffset, _cmapFormat) = ChooseCmap(file.Table(Cmap));
            _cmap = file.TableMemory(Cmap)[_cmapOffset..];
            (_hmtx, _loca, _glyf) = (file.TableMemory(Hmtx), file.TableMemory(Loca), file.TableMemory(Glyf));
            Array.Fill(_latin, -1);
            Kerning = Kerning.For(file);
            ReadOnlySpan<byte> os2 = file.Table(Os2);
            Weight = os2.Length >= 6 ? U16(os2, 4) : 400;
            XHeight = os2.Length >= 88 && U16(os2, 0) >= 2 && I16(os2, 86) > 0 ? I16(os2, 86) : UnitsPerEm / 2;
            IsItalic = os2.Length >= 64 ? (U16(os2, 62) & 1) != 0 : (U16(head, 44) & 2) != 0;
            FamilyName = Name(file.Table(FontTable.TagOf("name")), 16) ?? Name(file.Table(FontTable.TagOf("name")), 1) ?? "";
        }

        /// <summary>The typographic family (name ID 16), else the family (name ID 1), as Windows' English names have them.</summary>
        public string FamilyName { get; }

        /// <summary>OS/2's usWeightClass (400 regular, 700 bold).</summary>
        public int Weight { get; }

        /// <summary>OS/2's sxHeight in font units (version 2 on), else half an em: what <c>vertical-align: middle</c> centres on.</summary>
        public int XHeight { get; }

        public bool IsItalic { get; }

        /// <summary>A name record (platform 3, encoding 1, English US) as UTF-16BE text, or null.</summary>
        private static string Name(ReadOnlySpan<byte> table, int nameId)
        {
            if (table.Length < 6)
                return null;
            int count = U16(table, 2), strings = U16(table, 4);
            for (int i = 0; i < count; i++)
            {
                int record = 6 + i * 12;
                if (U16(table, record) == 3 && U16(table, record + 2) == 1 && U16(table, record + 4) == 0x409 && U16(table, record + 6) == nameId)
                {
                    int length = U16(table, record + 8), offset = strings + U16(table, record + 10);
                    return System.Text.Encoding.BigEndianUnicode.GetString(table.Slice(offset, length));
                }
            }
            return null;
        }

        internal Kerning Kerning { get; }

        public int UnitsPerEm { get; }
        public int GlyphCount { get; }

        /// <summary>The line metrics in font units, y up (Descender is negative): OS/2's typographic ones when the font asks for them, else hhea's.</summary>
        public int Ascender { get; }
        public int Descender { get; }
        public int LineGap { get; }

        /// <summary>The font in <paramref name="data"/>, or null with <paramref name="error"/> when it is not one the reader handles.</summary>
        public static Font Load(byte[] data, out string error)
        {
            FontFile file = FontFile.Parse(data, out error);
            if (file == null)
                return null;
            foreach (uint tag in new[] { Head, Hhea, Hmtx, Maxp, Cmap, Loca, Glyf })
            {
                if (!file.Has(tag))
                {
                    error = $"no '{(char)(tag >> 24)}{(char)(tag >> 16 & 0xFF)}{(char)(tag >> 8 & 0xFF)}{(char)(tag & 0xFF)}' table";
                    return null;
                }
            }
            (int offset, _) = ChooseCmap(file.Table(Cmap));
            if (offset < 0)
            {
                error = "no Unicode character map of format 4 or 12";
                return null;
            }
            return new Font(file);
        }

        private static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
        private static short I16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt16BigEndian(data[at..]);
        private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data[at..]);

        private static (int Ascender, int Descender, int LineGap) VerticalMetrics(FontFile file, ReadOnlySpan<byte> hhea)
        {
            ReadOnlySpan<byte> os2 = file.Table(Os2);
            const int UseTypoMetrics = 1 << 7;
            if (os2.Length >= 74 && (U16(os2, 62) & UseTypoMetrics) != 0)
                return (I16(os2, 68), I16(os2, 70), I16(os2, 72));
            return (I16(hhea, 4), I16(hhea, 6), I16(hhea, 8));
        }

        /// <summary>A Unicode subtable: (3, 10) or (0, 4+) of format 12 first, then (3, 1) or (0, 3) of format 4.</summary>
        private static (int Offset, ushort Format) ChooseCmap(ReadOnlySpan<byte> cmap)
        {
            int count = U16(cmap, 2), best = -1;
            ushort bestFormat = 0;
            for (int i = 0; i < count; i++)
            {
                int record = 4 + i * 8;
                ushort platform = U16(cmap, record), encoding = U16(cmap, record + 2);
                int offset = (int)U32(cmap, record + 4);
                if (offset + 2 > cmap.Length)
                    continue;
                ushort format = U16(cmap, offset);
                bool unicode = platform == 0 || (platform == 3 && encoding is 1 or 10);
                if (unicode && format == 12)
                    return (offset, format);
                if (unicode && format == 4 && best < 0)
                    (best, bestFormat) = (offset, format);
            }
            return (best, bestFormat);
        }

        // ---- characters, advances ----

        /// <summary>The glyph for <paramref name="codePoint"/>; 0 (.notdef) when the font has none.</summary>
        public int GlyphFor(int codePoint)
        {
            if ((uint)codePoint < (uint)_latin.Length)
            {
                int known = _latin[codePoint];
                if (known >= 0)
                    return known;
                return _latin[codePoint] = Lookup(codePoint);
            }
            return Lookup(codePoint);
        }

        private int Lookup(int codePoint) => _cmapFormat == 12 ? Format12(_cmap.Span, codePoint) : Format4(_cmap.Span, codePoint);

        private static int Format12(ReadOnlySpan<byte> table, int codePoint)
        {
            uint groups = U32(table, 12);
            int low = 0, high = (int)groups - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                int group = 16 + middle * 12;
                uint start = U32(table, group), end = U32(table, group + 4);
                if ((uint)codePoint < start)
                    high = middle - 1;
                else if ((uint)codePoint > end)
                    low = middle + 1;
                else
                    return (int)(U32(table, group + 8) + ((uint)codePoint - start));
            }
            return 0;
        }

        private static int Format4(ReadOnlySpan<byte> table, int codePoint)
        {
            if (codePoint > 0xFFFF)
                return 0;
            int segments = U16(table, 6) / 2;
            int ends = 14, starts = ends + segments * 2 + 2, deltas = starts + segments * 2, ranges = deltas + segments * 2;
            int low = 0, high = segments - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                ushort end = U16(table, ends + middle * 2);
                if (codePoint > end)
                {
                    low = middle + 1;
                    continue;
                }
                ushort start = U16(table, starts + middle * 2);
                if (codePoint < start)
                {
                    high = middle - 1;
                    continue;
                }
                ushort delta = U16(table, deltas + middle * 2), rangeOffset = U16(table, ranges + middle * 2);
                if (rangeOffset == 0)
                    return (codePoint + delta) & 0xFFFF;
                int at = ranges + middle * 2 + rangeOffset + (codePoint - start) * 2;
                ushort glyph = U16(table, at);
                return glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
            }
            return 0;
        }

        /// <summary>The glyph's advance width in font units (the last long metric's for glyphs past them, as hmtx defines).</summary>
        public int Advance(int glyph)
        {
            ReadOnlySpan<byte> hmtx = _hmtx.Span;
            int index = Math.Min(glyph, _horizontalMetrics - 1);
            return U16(hmtx, index * 4);
        }

        // ---- outlines ----

        private ReadOnlySpan<byte> GlyphData(int glyph)
        {
            if ((uint)glyph >= (uint)GlyphCount)
                return ReadOnlySpan<byte>.Empty;
            ReadOnlySpan<byte> loca = _loca.Span;
            int start = _longLoca ? (int)U32(loca, glyph * 4) : U16(loca, glyph * 2) * 2;
            int end = _longLoca ? (int)U32(loca, glyph * 4 + 4) : U16(loca, glyph * 2 + 2) * 2;
            return end > start ? _glyf.Span[start..end] : ReadOnlySpan<byte>.Empty;
        }

        /// <summary>The ink box from the glyph's header; zero for a glyph without outline.</summary>
        public GlyphExtents Extents(int glyph)
        {
            ReadOnlySpan<byte> data = GlyphData(glyph);
            if (data.IsEmpty)
                return default;
            short xMin = I16(data, 2), yMin = I16(data, 4), xMax = I16(data, 6), yMax = I16(data, 8);
            return new GlyphExtents(xMin, yMax, xMax - xMin, yMin - yMax);
        }

        /// <summary>Appends the glyph's outline to <paramref name="steps"/>, components of a composite placed and scaled.</summary>
        public void Outline(int glyph, List<OutlineStep> steps)
        {
            var points = new List<(float X, float Y, bool OnCurve, bool EndOfContour)>();
            CollectPoints(glyph, Transform.Identity, points, depth: 0);
            DrawContours(points, steps);
        }

        private readonly record struct Transform(float A, float B, float C, float D, float Dx, float Dy)
        {
            public static readonly Transform Identity = new Transform(1, 0, 0, 1, 0, 0);

            public (float X, float Y) Apply(float x, float y) => (A * x + C * y + Dx, B * x + D * y + Dy);

            /// <summary>This transform applied after <paramref name="inner"/>.</summary>
            public Transform After(Transform inner) => new Transform(
                A * inner.A + C * inner.B, B * inner.A + D * inner.B, A * inner.C + C * inner.D, B * inner.C + D * inner.D,
                A * inner.Dx + C * inner.Dy + Dx, B * inner.Dx + D * inner.Dy + Dy);
        }

        private void CollectPoints(int glyph, Transform transform, List<(float, float, bool, bool)> points, int depth)
        {
            ReadOnlySpan<byte> data = GlyphData(glyph);
            if (data.IsEmpty)
                return;
            if (depth > 8)
                throw new InvalidOperationException("composite glyphs nested too deep");
            short contours = I16(data, 0);
            if (contours >= 0)
                SimplePoints(data, contours, transform, points);
            else
                CompositePoints(data, transform, points, depth);
        }

        private static void SimplePoints(ReadOnlySpan<byte> data, int contours, Transform transform, List<(float, float, bool, bool)> points)
        {
            const byte OnCurve = 1, XShort = 2, YShort = 4, Repeat = 8, XSame = 16, YSame = 32;
            Span<ushort> ends = contours <= 64 ? stackalloc ushort[contours] : new ushort[contours];
            for (int c = 0; c < contours; c++)
                ends[c] = U16(data, 10 + c * 2);
            int count = contours == 0 ? 0 : ends[contours - 1] + 1;
            int at = 10 + contours * 2;
            at += 2 + U16(data, at);                        // skip the instructions
            var flags = new byte[count];
            for (int i = 0; i < count;)
            {
                byte flag = data[at++];
                flags[i++] = flag;
                if ((flag & Repeat) != 0)
                {
                    for (int r = data[at++]; r > 0; r--)
                        flags[i++] = flag;
                }
            }
            var xs = new int[count];
            int x = 0;
            for (int i = 0; i < count; i++)
            {
                byte flag = flags[i];
                if ((flag & XShort) != 0)
                    x += (flag & XSame) != 0 ? data[at++] : -data[at++];
                else if ((flag & XSame) == 0)
                {
                    x += I16(data, at);
                    at += 2;
                }
                xs[i] = x;
            }
            int y = 0, contour = 0;
            for (int i = 0; i < count; i++)
            {
                byte flag = flags[i];
                if ((flag & YShort) != 0)
                    y += (flag & YSame) != 0 ? data[at++] : -data[at++];
                else if ((flag & YSame) == 0)
                {
                    y += I16(data, at);
                    at += 2;
                }
                (float px, float py) = transform.Apply(xs[i], y);
                bool end = i == ends[contour];
                points.Add((px, py, (flag & OnCurve) != 0, end));
                if (end)
                    contour++;
            }
        }

        private void CompositePoints(ReadOnlySpan<byte> data, Transform transform, List<(float, float, bool, bool)> points, int depth)
        {
            const ushort WordArguments = 1, XyValues = 2, Scale = 8, MoreComponents = 32, XyScale = 64, TwoByTwo = 128;
            int at = 10;
            ushort flags;
            do
            {
                flags = U16(data, at);
                int component = U16(data, at + 2);
                at += 4;
                int dx, dy;
                if ((flags & WordArguments) != 0)
                {
                    dx = I16(data, at);
                    dy = I16(data, at + 2);
                    at += 4;
                }
                else
                {
                    dx = (sbyte)data[at];
                    dy = (sbyte)data[at + 1];
                    at += 2;
                }
                if ((flags & XyValues) == 0)
                    throw new NotSupportedException("composite glyphs that match points are not supported");
                float a = 1, b = 0, c = 0, d = 1;
                if ((flags & Scale) != 0)
                {
                    a = d = F2Dot14(data, at);
                    at += 2;
                }
                else if ((flags & XyScale) != 0)
                {
                    a = F2Dot14(data, at);
                    d = F2Dot14(data, at + 2);
                    at += 4;
                }
                else if ((flags & TwoByTwo) != 0)
                {
                    a = F2Dot14(data, at);
                    b = F2Dot14(data, at + 2);
                    c = F2Dot14(data, at + 4);
                    d = F2Dot14(data, at + 6);
                    at += 8;
                }
                CollectPoints(component, transform.After(new Transform(a, b, c, d, dx, dy)), points, depth + 1);
            }
            while ((flags & MoreComponents) != 0);
        }

        private static float F2Dot14(ReadOnlySpan<byte> data, int at) => I16(data, at) / 16384f;

        /// <summary>
        /// TrueType contours as move, line and quadratic steps, the way HarfBuzz's glyf path builder walks them: a contour
        /// starts at its first on-curve point (or the midpoint of two leading off-curve points), two off-curve points in a
        /// row imply an on-curve one between them, and the contour is closed back to its start.
        /// </summary>
        private static void DrawContours(List<(float X, float Y, bool OnCurve, bool EndOfContour)> points, List<OutlineStep> steps)
        {
            (float X, float Y)? firstOn = null, firstOff = null, lastOff = null;
            foreach ((float x, float y, bool onCurve, bool end) in points)
            {
                if (firstOn == null)
                {
                    if (onCurve)
                    {
                        firstOn = (x, y);
                        steps.Add(new OutlineStep(OutlineStepKind.Move, x, y));
                    }
                    else if (firstOff is var (fx, fy))
                    {
                        var middle = ((fx + x) / 2, (fy + y) / 2);
                        firstOn = middle;
                        lastOff = (x, y);
                        steps.Add(new OutlineStep(OutlineStepKind.Move, middle.Item1, middle.Item2));
                    }
                    else
                        firstOff = (x, y);
                }
                else if (lastOff is var (lx, ly))
                {
                    if (onCurve)
                    {
                        steps.Add(new OutlineStep(OutlineStepKind.Quadratic, x, y, lx, ly));
                        lastOff = null;
                    }
                    else
                    {
                        float mx = (lx + x) / 2, my = (ly + y) / 2;
                        steps.Add(new OutlineStep(OutlineStepKind.Quadratic, mx, my, lx, ly));
                        lastOff = (x, y);
                    }
                }
                else if (onCurve)
                    steps.Add(new OutlineStep(OutlineStepKind.Line, x, y));
                else
                    lastOff = (x, y);

                if (!end)
                    continue;
                if (firstOff is var (ox, oy) && lastOff is var (lx2, ly2))
                {
                    float mx = (lx2 + ox) / 2, my = (ly2 + oy) / 2;
                    steps.Add(new OutlineStep(OutlineStepKind.Quadratic, mx, my, lx2, ly2));
                    lastOff = null;
                }
                if (firstOff is var (fox, foy) && firstOn is var (fnx, fny))
                    steps.Add(new OutlineStep(OutlineStepKind.Quadratic, fnx, fny, fox, foy));
                else if (lastOff is var (lox, loy) && firstOn is var (snx, sny))
                    steps.Add(new OutlineStep(OutlineStepKind.Quadratic, snx, sny, lox, loy));
                else if (firstOn is var (onx, ony))
                    steps.Add(new OutlineStep(OutlineStepKind.Line, onx, ony));
                else if (firstOff is var (sx, sy))
                {
                    steps.Add(new OutlineStep(OutlineStepKind.Move, sx, sy));
                    steps.Add(new OutlineStep(OutlineStepKind.Quadratic, sx, sy, sx, sy));
                }
                steps.Add(new OutlineStep(OutlineStepKind.Close, 0, 0));
                firstOn = firstOff = lastOff = null;
            }
        }
    }
}

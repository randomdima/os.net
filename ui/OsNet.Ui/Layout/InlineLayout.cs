using System;
using System.Collections.Generic;
using System.Text;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Style;

namespace OsNet.Ui.Layout
{
    /// <summary>
    /// A piece of a text node on one line: where it lies in the page, which characters of the node it shows, and the
    /// glyphs that show them, in <see cref="Font"/> at <see cref="Size"/> px from the left of <see cref="Rect"/> on a
    /// baseline <see cref="Ascent"/> below its top.
    /// </summary>
    public readonly record struct TextFragment(LayoutRect Rect, int Start, int End)
    {
        public int Font { get; init; }
        public float Size { get; init; }
        public int Ascent { get; init; }
        public ArraySegment<TextGlyph> Glyphs { get; init; }
    }

    /// <summary>
    /// Inline formatting (CSS 2.1 §10.8, CSS Text 3; UI-Engine-Plan.md §4.7): white space processed, runs shaped once,
    /// lines broken greedily at UAX #14 opportunities, line boxes from each inline box's ascent, descent and leading,
    /// text aligned. Geometry follows Chromium's rounding: text widths round up to 1/64 px, half-leading down to whole pixels.
    /// </summary>
    internal sealed class InlineLayout(LayoutEngine engine)
    {
        private enum ItemKind : byte
        {
            Text,
            Open,
            Close,
            Atomic,
            ForcedBreak,
        }

        /// <summary>
        /// One item of a container's inline content. A text item covers [Start, End) of the container's processed text,
        /// with each character's offset into its text node, and the advance before each character (shaped once).
        /// </summary>
        private sealed class Item
        {
            public ItemKind Kind;
            public LayoutBox Box;               // the text run, inline box or atomic inline
            public ComputedStyle Style;
            public int Start, End;
            public int[] SourceOffsets;
            public float[] Prefix;              // Prefix[i]: advance of characters Start..Start+i
            public FontMetrics Metrics;
            public int Font;
            public TextGlyph[] Glyphs;          // clusters relative to Start
            public int InlineStart, InlineEnd;  // an inline box's margin, border and padding at its start and end
        }

        private readonly List<Item> _items = new List<Item>();
        private readonly StringBuilder _text = new StringBuilder();
        private readonly List<int> _sourceOffsets = new List<int>();
        private readonly List<TextGlyph> _glyphs = new List<TextGlyph>();
        private readonly List<(int Position, bool Mandatory)> _breaks = new List<(int, bool)>();

        /// <summary>Lays out <paramref name="box"/>'s inline content <paramref name="width"/> wide; returns the content height.</summary>
        /// <remarks>Each call works on state of its own: an inline-block's content is laid out while its line is.</remarks>
        public int Layout(LayoutBox box, int width)
        {
            var work = new InlineLayout(engine);
            string text = work.Prepare(box);
            foreach (Item item in work._items)
            {
                item.Box.Fragments.Clear();
                item.Box.Pieces.Clear();
            }
            return work.BreakLines(box, text, width);
        }

        private string Prepare(LayoutBox box)
        {
            _items.Clear();
            _text.Clear();
            _sourceOffsets.Clear();
            bool collapseSpace = true;
            Collect(box, ref collapseSpace);
            string text = _text.ToString();
            Shape(text);
            engine.Text.FindBreaks(text, _breaks);
            return text;
        }

        /// <summary>
        /// The content's min-content width (its widest piece between break opportunities) and max-content width (its widest
        /// line with only forced breaks), trailing spaces hanging, inline box edges and atomic inlines included.
        /// </summary>
        public (int Min, int Max) IntrinsicWidths(LayoutBox box) => new InlineLayout(engine).Intrinsic(box);

        private (int Min, int Max) Intrinsic(LayoutBox box)
        {
            string text = Prepare(box);
            Item[] items = _items.ToArray();
            int max = 0, line = 0, min = 0, piece = 0;
            int nextBreak = 0;
            foreach (Item item in items)
            {
                switch (item.Kind)
                {
                    case ItemKind.Open:
                        line += item.InlineStart;
                        piece += item.InlineStart;
                        continue;
                    case ItemKind.Close:
                        line += item.InlineEnd;
                        piece += item.InlineEnd;
                        continue;
                    case ItemKind.ForcedBreak:
                        max = Math.Max(max, line);
                        min = Math.Max(min, piece);
                        line = piece = 0;
                        continue;
                    case ItemKind.Atomic:
                    {
                        (int atomMin, int atomMax) = engine.Block.OuterIntrinsicWidths(item.Box);
                        line += atomMax;
                        piece += atomMin;
                        continue;
                    }
                }
                int from = item.Start;
                while (nextBreak < _breaks.Count && _breaks[nextBreak].Position <= from)
                    nextBreak++;
                for (; nextBreak < _breaks.Count && _breaks[nextBreak].Position <= item.End; nextBreak++)
                {
                    int position = _breaks[nextBreak].Position;
                    piece += TextWidth(item, from, position);
                    min = Math.Max(min, piece - TrailingSpaces(item, from, position, text));
                    piece = 0;
                    from = position;
                }
                piece += TextWidth(item, from, item.End);
                line += TextWidth(item, item.Start, item.End);
                if (item == items[^1] || items[Array.IndexOf(items, item) + 1].Kind == ItemKind.ForcedBreak)
                    line -= TrailingSpaces(item, item.Start, item.End, text);
            }
            max = Math.Max(max, line);
            min = Math.Max(min, piece);
            return (Math.Min(min, max), max);
        }

        // ---- items and white space ----

        private void Collect(LayoutBox container, ref bool afterSpace)
        {
            foreach (LayoutBox child in container.Children)
            {
                switch (child.Kind)
                {
                    case BoxKind.Text:
                        AddText(child, ref afterSpace);
                        break;
                    case BoxKind.Inline:
                        BlockLayout.BoxModel(child, 0);
                        var open = new Item { Kind = ItemKind.Open, Box = child, Style = child.Style, Start = _text.Length, End = _text.Length };
                        open.InlineStart = child.MarginLeft + child.BorderLeft + child.PaddingLeft;
                        _items.Add(open);
                        if (child.Element?.Tag == KnownAtoms.Br)
                        {
                            _items.Add(new Item { Kind = ItemKind.ForcedBreak, Box = child, Style = child.Style, Start = _text.Length, End = _text.Length + 1, SourceOffsets = [0] });
                            _text.Append('\n');
                            _sourceOffsets.Add(-1);
                            afterSpace = true;
                        }
                        Collect(child, ref afterSpace);
                        _items.Add(new Item { Kind = ItemKind.Close, Box = child, Style = child.Style, Start = _text.Length, End = _text.Length,
                                              InlineEnd = child.PaddingRight + child.BorderRight + child.MarginRight });
                        break;
                    default:
                        // An atomic inline (inline-block): a replaced character in the text for breaking, laid out as a block.
                        _items.Add(new Item { Kind = ItemKind.Atomic, Box = child, Style = child.Style, Start = _text.Length, End = _text.Length + 1 });
                        _text.Append('￼');
                        _sourceOffsets.Add(-1);
                        afterSpace = false;
                        break;
                }
            }
        }

        /// <summary>CSS Text 3 §4.1: in normal, nowrap and pre-line, runs of spaces (and line breaks, except in pre-line) become one space, dropped after another.</summary>
        private void AddText(LayoutBox run, ref bool afterSpace)
        {
            int whiteSpace = run.Style[CssProperty.WhiteSpace].Keyword;
            bool preserveSpaces = whiteSpace is CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces;
            bool preserveBreaks = preserveSpaces || whiteSpace == CssKeywords.PreLine;
            var item = new Item { Kind = ItemKind.Text, Box = run, Style = run.Style, Start = _text.Length };
            string data = run.Text.Data;
            for (int i = 0; i < data.Length; i++)
            {
                char c = data[i];
                if (c == '\n' && preserveBreaks)
                {
                    // A preserved line break ends the line: the text so far is one item, the break another.
                    Close(item);
                    _items.Add(new Item { Kind = ItemKind.ForcedBreak, Box = run, Style = run.Style, Start = _text.Length, End = _text.Length + 1, SourceOffsets = [i] });
                    _text.Append('\n');
                    _sourceOffsets.Add(i);
                    item = new Item { Kind = ItemKind.Text, Box = run, Style = run.Style, Start = _text.Length };
                    afterSpace = true;
                    continue;
                }
                if (!preserveSpaces && c is ' ' or '\t' or '\n')
                {
                    if (afterSpace)
                        continue;
                    c = ' ';
                    afterSpace = true;
                }
                else
                    afterSpace = false;
                _text.Append(c);
                _sourceOffsets.Add(i);
            }
            Close(item);
        }

        private void Close(Item item)
        {
            item.End = _text.Length;
            if (item.End > item.Start)
            {
                item.SourceOffsets = _sourceOffsets.GetRange(item.Start, item.End - item.Start).ToArray();
                _items.Add(item);
            }
        }

        // ---- shaping ----

        private int FontOf(ComputedStyle style)
            => engine.Text.MatchFont((FontFamily[])style[CssProperty.FontFamily].Data, (int)style[CssProperty.FontWeight].Number,
                style[CssProperty.FontStyle].Keyword != CssKeywords.Normal);

        private void Shape(string text)
        {
            foreach (Item item in _items)
            {
                ComputedStyle style = item.Style;
                int font = FontOf(style);
                float size = style.FontSize;
                item.Metrics = engine.Text.Metrics(font, size);
                item.Font = font;
                if (item.Kind != ItemKind.Text)
                    continue;
                engine.Text.Shape(font, size, text.AsSpan(item.Start, item.End - item.Start), _glyphs);
                item.Glyphs = _glyphs.ToArray();
                var prefix = new float[item.End - item.Start + 1];
                foreach (TextGlyph glyph in _glyphs)
                    prefix[glyph.Cluster + 1] += glyph.Advance;
                for (int i = 1; i < prefix.Length; i++)
                    prefix[i] += prefix[i - 1];
                item.Prefix = prefix;
            }
        }

        /// <summary>The width of characters [from, to) of a text item, rounded up to the layout unit as Chromium snaps a text fragment's width.</summary>
        private static int TextWidth(Item item, int from, int to)
        {
            float width = item.Prefix[to - item.Start] - item.Prefix[from - item.Start];
            return (int)MathF.Ceiling(width * LayoutUnits.PerPixel - 0.001f);
        }

        // ---- lines ----

        private sealed class Placed
        {
            public Item Item;
            public int From, To;                // characters of a text item on this line
            public int X, Width;
        }

        /// <summary>
        /// Breaks the content into lines: positions in the container's text, an atomic inline being one character and a
        /// forced break a line feed. A line ends at the furthest break opportunity whose content (trailing spaces hanging)
        /// fits, else at the first, or at a forced break.
        /// </summary>
        private int BreakLines(LayoutBox box, string text, int available)
        {
            int whiteSpace = box.Style[CssProperty.WhiteSpace].Keyword;
            bool wrap = whiteSpace is not (CssKeywords.Nowrap or CssKeywords.Pre);
            foreach (Item item in _items)
            {
                if (item.Kind == ItemKind.Atomic)
                    engine.Block.Layout(item.Box, available, -1, shrinkToFit: true);
            }
            var line = new List<Placed>();
            int y = 0, start = SkipSpaces(0, text), breakIndex = 0;
            while (start < text.Length || (start == text.Length && HasEdgesAt(start) && y == 0))
            {
                int end = -1;
                // The opportunities after the start, then the text's end; without wrapping only forced breaks and the end count.
                for (int b = breakIndex; b <= _breaks.Count; b++)
                {
                    (int position, bool mandatory) = b < _breaks.Count ? _breaks[b] : (text.Length, true);
                    if (position <= start && b < _breaks.Count)
                        continue;
                    if (!wrap && !mandatory)
                        continue;
                    if (wrap && end >= 0 && Width(start, position, text, trimTrailing: true) > available)
                        break;
                    end = position;
                    if (mandatory)
                        break;
                }
                if (end < 0)
                    end = text.Length;
                while (breakIndex < _breaks.Count && _breaks[breakIndex].Position <= end)
                    breakIndex++;
                y += PlaceLine(box, Line(line, start, end, text), y, Offset(box, available, TrimTrailingSpaces(line, text)));
                start = SkipSpaces(end, text);
                if (end == text.Length)
                    break;
            }
            return y;
        }


        private bool HasEdgesAt(int position) => _items.Exists(i => i.Kind is ItemKind.Open or ItemKind.Close && i.Start == position);

        /// <summary>Past the collapsible spaces at a line's start.</summary>
        private int SkipSpaces(int position, string text)
        {
            while (position < text.Length && text[position] == ' ' && ItemAt(position) is Item item && item.Kind == ItemKind.Text && Collapsible(item))
                position++;
            return position;
        }

        private Item ItemAt(int position)
        {
            foreach (Item item in _items)
            {
                if (item.End > item.Start && position >= item.Start && position < item.End)
                    return item;
            }
            return null;
        }

        /// <summary>
        /// The width of positions [start, end): text, atomic inlines, and the edges of inline boxes that open at a position
        /// inside it or close at one after its start; trailing spaces left out when asked.
        /// </summary>
        private int Width(int start, int end, string text, bool trimTrailing)
        {
            int width = 0;
            foreach (Item item in _items)
            {
                switch (item.Kind)
                {
                    case ItemKind.Open when item.Start >= start && item.Start < end:
                        width += item.InlineStart;
                        break;
                    case ItemKind.Close when item.Start > start && item.Start <= end:
                        width += item.InlineEnd;
                        break;
                    case ItemKind.Atomic when item.Start >= start && item.Start < end:
                        width += item.Box.MarginLeft + item.Box.Width + item.Box.MarginRight;
                        break;
                    case ItemKind.Text when item.End > start && item.Start < end:
                    {
                        int from = Math.Max(start, item.Start), to = Math.Min(end, item.End);
                        width += TextWidth(item, from, to);
                        if (trimTrailing && to == end)
                            width -= TrailingSpaces(item, from, to, text);
                        break;
                    }
                }
            }
            return width;
        }

        /// <summary>The items of positions [start, end), placed left to right.</summary>
        private List<Placed> Line(List<Placed> line, int start, int end, string text)
        {
            line.Clear();
            int x = 0;
            foreach (Item item in _items)
            {
                switch (item.Kind)
                {
                    case ItemKind.Open when item.Start >= start && item.Start < end || (item.Start == end && end == text.Length && item.Start == start):
                        line.Add(new Placed { Item = item, X = x });
                        x += item.InlineStart;
                        break;
                    case ItemKind.Close when item.Start > start && item.Start <= end || (item.Start == start && start == end):
                        x += item.InlineEnd;
                        line.Add(new Placed { Item = item, X = x });
                        break;
                    case ItemKind.Atomic when item.Start >= start && item.Start < end:
                        line.Add(new Placed { Item = item, X = x + item.Box.MarginLeft, Width = item.Box.Width });
                        x += item.Box.MarginLeft + item.Box.Width + item.Box.MarginRight;
                        break;
                    case ItemKind.ForcedBreak when item.Start >= start && item.Start < end:
                        if (item.Box.Kind == BoxKind.Text)
                            line.Add(new Placed { Item = item, From = item.Start, To = item.Start, X = x, Width = 0 });
                        break;
                    case ItemKind.Text when item.End > start && item.Start < end:
                    {
                        int from = Math.Max(start, item.Start), to = Math.Min(end, item.End);
                        int width = TextWidth(item, from, to);
                        line.Add(new Placed { Item = item, From = from, To = to, X = x, Width = width });
                        x += width;
                        break;
                    }
                }
            }
            return line;
        }

        private static int TrailingSpaces(Item item, int from, int to, string text)
        {
            if (item.Kind != ItemKind.Text || !Collapsible(item))
                return 0;
            int end = to;
            while (end > from && text[end - 1] == ' ')
                end--;
            return end == to ? 0 : TextWidth(item, from, to) - TextWidth(item, from, end);
        }

        private static bool Collapsible(Item item) => item.Style[CssProperty.WhiteSpace].Keyword is not (CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces);

        /// <summary>
        /// Removes the collapsible spaces at the line's end (CSS Text 3 §4.1.2): the text fragments that end it lose them,
        /// and a fragment of nothing else goes. Returns the line's width without them.
        /// </summary>
        private static int TrimTrailingSpaces(List<Placed> line, string text)
        {
            for (int i = line.Count - 1; i >= 0; i--)
            {
                Placed placed = line[i];
                if (placed.Item.Kind is ItemKind.Open or ItemKind.Close)
                    continue;
                if (placed.Item.Kind != ItemKind.Text || !Collapsible(placed.Item))
                    break;
                int end = placed.To;
                while (end > placed.From && text[end - 1] == ' ')
                    end--;
                if (end == placed.From)
                {
                    line.RemoveAt(i);
                    continue;
                }
                placed.To = end;
                placed.Width = TextWidth(placed.Item, placed.From, end);
                break;
            }
            int width = 0;
            foreach (Placed placed in line)
                width = Math.Max(width, placed.X + placed.Width);
            return width;
        }

        private static int Offset(LayoutBox box, int available, int lineWidth)
        {
            int free = available - lineWidth;
            return box.Style[CssProperty.TextAlign].Keyword switch
            {
                CssKeywords.Center => free / 2,
                CssKeywords.Right or CssKeywords.End => free,
                _ => 0,
            };
        }

        /// <summary>
        /// The line box (CSS 2.1 §10.8.1): each inline box, the container's strut included, takes its ascent and descent
        /// plus half the leading its line-height leaves (floored to whole pixels, as Chromium does); the line spans them all.
        /// Positions the line's fragments and boxes; returns the line's height.
        /// </summary>
        private int PlaceLine(LayoutBox container, List<Placed> line, int top, int offset)
        {
            (int strutAscent, int strutDescent) = Extents(container.Style, engine.Text.Metrics(FontOf(container.Style), container.Style.FontSize));
            int ascent = strutAscent, descent = strutDescent;
            foreach (Placed placed in line)
            {
                if (placed.Item.Kind == ItemKind.Atomic)
                {
                    (int atomAscent, int atomDescent) = AtomicExtents(placed.Item.Box);
                    ascent = Math.Max(ascent, atomAscent);
                    descent = Math.Max(descent, atomDescent);
                    continue;
                }
                (int a, int d) = Extents(placed.Item.Style, placed.Item.Metrics);
                ascent = Math.Max(ascent, a);
                descent = Math.Max(descent, d);
            }
            int baseline = top + ascent;
            var inlineBoxes = new Dictionary<LayoutBox, (int Left, int Right)>();
            foreach (Placed placed in line)
            {
                Item item = placed.Item;
                int contentAscent = LayoutUnits.FromPixels(item.Metrics.Ascent), contentHeight = LayoutUnits.FromPixels(item.Metrics.Ascent + item.Metrics.Descent);
                switch (item.Kind)
                {
                    case ItemKind.Text:
                    case ItemKind.ForcedBreak:
                        if (item.Box.Kind != BoxKind.Text)
                            break;
                        var rect = new LayoutRect(container.ContentLeft + offset + placed.X, container.ContentTop + baseline - contentAscent, placed.Width, contentHeight);
                        int start = item.Kind == ItemKind.ForcedBreak ? item.SourceOffsets[0] : item.SourceOffsets[placed.From - item.Start];
                        int end = item.Kind == ItemKind.ForcedBreak ? start + 1 : placed.To > placed.From ? item.SourceOffsets[placed.To - 1 - item.Start] + 1 : start;
                        item.Box.Fragments.Add(new TextFragment(rect, start, end)
                        {
                            Font = item.Font, Size = item.Style.FontSize, Ascent = contentAscent,
                            Glyphs = item.Kind == ItemKind.Text ? GlyphsOf(item, placed.From, placed.To) : default,
                        });
                        break;
                    case ItemKind.Open:
                        inlineBoxes[item.Box] = (offset + placed.X + item.Box.MarginLeft, int.MinValue);
                        break;
                    case ItemKind.Close:
                        if (inlineBoxes.TryGetValue(item.Box, out var span))
                            inlineBoxes[item.Box] = (span.Left, offset + placed.X - item.Box.MarginRight);
                        else
                            inlineBoxes[item.Box] = (offset, offset + placed.X - item.Box.MarginRight);
                        break;
                    case ItemKind.Atomic:
                    {
                        (int atomAscent, _) = AtomicExtents(item.Box);
                        item.Box.X = container.ContentLeft + offset + placed.X;
                        item.Box.Y = container.ContentTop + baseline - atomAscent + item.Box.MarginTop;
                        break;
                    }
                }
            }
            // Inline boxes: their content area around the baseline, border and padding outside it; open at the line's end if they continue.
            int lineEnd = offset + (line.Count > 0 ? line[^1].X + line[^1].Width : 0);
            foreach ((LayoutBox inline, (int left, int right)) in inlineBoxes)
            {
                FontMetrics metrics = engine.Text.Metrics(FontOf(inline.Style), inline.Style.FontSize);
                int contentAscent = LayoutUnits.FromPixels(metrics.Ascent), contentHeight = LayoutUnits.FromPixels(metrics.Ascent + metrics.Descent);
                int r = right == int.MinValue ? lineEnd : right;
                var rect = new LayoutRect(container.ContentLeft + left, container.ContentTop + baseline - contentAscent - inline.PaddingTop - inline.BorderTop,
                    r - left, contentHeight + inline.PaddingTop + inline.BorderTop + inline.PaddingBottom + inline.BorderBottom);
                inline.Pieces.Add(rect);
            }
            container.LastBaseline = container.ContentTop + baseline;
            return ascent + descent;
        }

        /// <summary>The glyphs of characters [from, to) of a text item, which is shaped left to right (UI-Engine-Plan.md §4.6).</summary>
        private static ArraySegment<TextGlyph> GlyphsOf(Item item, int from, int to)
        {
            TextGlyph[] glyphs = item.Glyphs;
            int first = 0;
            while (first < glyphs.Length && glyphs[first].Cluster < from - item.Start)
                first++;
            int last = first;
            while (last < glyphs.Length && glyphs[last].Cluster < to - item.Start)
                last++;
            return new ArraySegment<TextGlyph>(glyphs, first, last - first);
        }

        /// <summary>An atomic inline's ascent and descent: about its last line's baseline, or its bottom margin edge when it has no lines.</summary>
        private static (int Ascent, int Descent) AtomicExtents(LayoutBox atom)
        {
            int outer = atom.MarginTop + atom.Height + atom.MarginBottom;
            if (atom.LastBaseline < 0)
                return (outer, 0);
            int ascent = atom.MarginTop + atom.LastBaseline;
            return (ascent, outer - ascent);
        }

        /// <summary>An inline box's ascent and descent in the line: its font's, plus half the leading its line-height leaves, floored to whole pixels.</summary>
        private static (int Ascent, int Descent) Extents(ComputedStyle style, FontMetrics metrics)
        {
            float content = metrics.Ascent + metrics.Descent;
            CssValue lineHeight = style[CssProperty.LineHeight];
            float height = lineHeight.Kind switch
            {
                CssValueKind.Length => lineHeight.Number,
                CssValueKind.Number => lineHeight.Number * style.FontSize,
                _ => content + metrics.LineGap,
            };
            float halfLeading = MathF.Floor((height - content) / 2);
            int ascent = LayoutUnits.FromPixels(metrics.Ascent + halfLeading);
            return (ascent, LayoutUnits.FromPixels(height) - ascent);
        }
    }
}

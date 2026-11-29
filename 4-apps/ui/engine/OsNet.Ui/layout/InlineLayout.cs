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
            public int BreakSource;              // a forced break's offset in its text node
            public float[] Prefix;              // Prefix[PrefixStart + i]: advance of characters Start..Start+i
            public int PrefixStart;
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
            InlineLayout work = Rent();
            try
            {
                string text = work.Prepare(box);
                foreach (Item item in work._items)
                {
                    item.Box.Fragments.Clear();
                    item.Box.Pieces.Clear();
                }
                return work.BreakLines(box, text, width);
            }
            finally
            {
                _free.Add(work);
            }
        }

        // Workers, one per level of nesting (an inline-block's content is laid out while its line is), reused with their buffers.
        private readonly List<InlineLayout> _free = new List<InlineLayout>();

        private InlineLayout Rent()
        {
            if (_free.Count == 0)
                return new InlineLayout(engine);
            InlineLayout work = _free[^1];
            _free.RemoveAt(_free.Count - 1);
            return work;
        }

        private readonly List<Item> _itemPool = new List<Item>();
        private int _itemsUsed;
        private readonly List<Placed> _placedPool = new List<Placed>();
        private int _placedUsed;
        private float[] _prefix = new float[1024];
        private int _prefixUsed;
        private readonly List<Placed> _line = new List<Placed>();
        private readonly Dictionary<LayoutBox, (int Left, int Right)> _inlineBoxes = new Dictionary<LayoutBox, (int, int)>();

        private Item NewItem(ItemKind kind, LayoutBox box, int start, int end)
        {
            if (_itemsUsed == _itemPool.Count)
                _itemPool.Add(new Item());
            Item item = _itemPool[_itemsUsed++];
            (item.Kind, item.Box, item.Style, item.Start, item.End) = (kind, box, box.Style, start, end);
            (item.BreakSource, item.Prefix, item.PrefixStart, item.Glyphs, item.InlineStart, item.InlineEnd) = (0, null, 0, null, 0, 0);
            return item;
        }

        private Placed NewPlaced(Item item, int from, int to, int x, int width)
        {
            if (_placedUsed == _placedPool.Count)
                _placedPool.Add(new Placed());
            Placed placed = _placedPool[_placedUsed++];
            (placed.Item, placed.From, placed.To, placed.X, placed.Width) = (item, from, to, x, width);
            return placed;
        }

        private string Prepare(LayoutBox box)
        {
            _items.Clear();
            _text.Clear();
            _sourceOffsets.Clear();
            _itemsUsed = _placedUsed = _prefixUsed = 0;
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
        public (int Min, int Max) IntrinsicWidths(LayoutBox box)
        {
            InlineLayout work = Rent();
            try
            {
                return work.Intrinsic(box);
            }
            finally
            {
                _free.Add(work);
            }
        }

        private (int Min, int Max) Intrinsic(LayoutBox box)
        {
            string text = Prepare(box);
            List<Item> items = _items;
            int max = 0, line = 0, min = 0, piece = 0;
            int nextBreak = 0;
            for (int index = 0; index < items.Count; index++)
            {
                Item item = items[index];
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
                if (index == items.Count - 1 || items[index + 1].Kind == ItemKind.ForcedBreak)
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
                        Item open = NewItem(ItemKind.Open, child, _text.Length, _text.Length);
                        open.InlineStart = child.MarginLeft + child.BorderLeft + child.PaddingLeft;
                        _items.Add(open);
                        if (child.Element?.Tag == KnownAtoms.Br)
                        {
                            _items.Add(NewItem(ItemKind.ForcedBreak, child, _text.Length, _text.Length + 1));
                            _text.Append('\n');
                            _sourceOffsets.Add(-1);
                            afterSpace = true;
                        }
                        Collect(child, ref afterSpace);
                        Item close = NewItem(ItemKind.Close, child, _text.Length, _text.Length);
                        close.InlineEnd = child.PaddingRight + child.BorderRight + child.MarginRight;
                        _items.Add(close);
                        break;
                    default:
                        // An atomic inline (inline-block): a replaced character in the text for breaking, laid out as a block.
                        _items.Add(NewItem(ItemKind.Atomic, child, _text.Length, _text.Length + 1));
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
            int whiteSpace = run.WhiteSpace;
            bool preserveSpaces = whiteSpace is CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces;
            bool preserveBreaks = preserveSpaces || whiteSpace == CssKeywords.PreLine;
            Item item = NewItem(ItemKind.Text, run, _text.Length, _text.Length);
            string data = run.Text.Data;
            for (int i = 0; i < data.Length; i++)
            {
                char c = data[i];
                if (c == '\n' && preserveBreaks)
                {
                    // A preserved line break ends the line: the text so far is one item, the break another.
                    Close(item);
                    Item forced = NewItem(ItemKind.ForcedBreak, run, _text.Length, _text.Length + 1);
                    forced.BreakSource = i;
                    _items.Add(forced);
                    _text.Append('\n');
                    _sourceOffsets.Add(i);
                    item = NewItem(ItemKind.Text, run, _text.Length, _text.Length);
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
                _items.Add(item);
        }

        // ---- shaping ----

        /// <summary>The advance of "0" in the style's font, in px: CSS's <c>ch</c>, what form controls size their columns by.</summary>
        internal float ZeroAdvance(ComputedStyle style)
        {
            var glyphs = new List<TextGlyph>(1);
            engine.Text.Shape(FontOf(style), style.FontSize, "0", glyphs);
            return glyphs.Count > 0 ? glyphs[0].Advance : style.FontSize / 2;
        }

        /// <summary>The height of one line of the style's text, in layout units, as a line box of it alone would be.</summary>
        internal int LineHeight(ComputedStyle style)
        {
            (int ascent, int descent) = Extents(style, engine.Text.Metrics(FontOf(style), style.FontSize));
            return ascent + descent;
        }

        private int FontOf(ComputedStyle style)
            => engine.Text.MatchFont(style.FontFamilies, (int)style.FontWeight.Number,
                style.FontStyle.Keyword != CssKeywords.Normal);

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
                int length = item.End - item.Start + 1;
                if (_prefixUsed + length > _prefix.Length)
                    _prefix = new float[Math.Max(_prefix.Length * 2, length)];     // earlier items keep the old array, which holds their sums
                Span<float> prefix = _prefix.AsSpan(_prefixUsed, length);
                prefix.Clear();
                foreach (TextGlyph glyph in _glyphs)
                    prefix[glyph.Cluster + 1] += glyph.Advance;
                for (int i = 1; i < prefix.Length; i++)
                    prefix[i] += prefix[i - 1];
                (item.Prefix, item.PrefixStart) = (_prefix, _prefixUsed);
                _prefixUsed += length;
            }
        }

        /// <summary>The width of characters [from, to) of a text item, rounded up to the layout unit as Chromium snaps a text fragment's width.</summary>
        private static int TextWidth(Item item, int from, int to)
        {
            float width = item.Prefix[item.PrefixStart + to - item.Start] - item.Prefix[item.PrefixStart + from - item.Start];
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
            int whiteSpace = box.WhiteSpace;
            bool wrap = whiteSpace is not (CssKeywords.Nowrap or CssKeywords.Pre);
            foreach (Item item in _items)
            {
                if (item.Kind == ItemKind.Atomic)
                    engine.Block.Layout(item.Box, available, -1, shrinkToFit: true);
            }
            List<Placed> line = _line;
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


        private bool HasEdgesAt(int position)
        {
            foreach (Item item in _items)
            {
                if (item.Kind is ItemKind.Open or ItemKind.Close && item.Start == position)
                    return true;
            }
            return false;
        }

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
            _placedUsed = 0;
            int x = 0;
            foreach (Item item in _items)
            {
                switch (item.Kind)
                {
                    case ItemKind.Open when item.Start >= start && item.Start < end || (item.Start == end && end == text.Length && item.Start == start):
                        line.Add(NewPlaced(item, 0, 0, x, 0));
                        x += item.InlineStart;
                        break;
                    case ItemKind.Close when item.Start > start && item.Start <= end || (item.Start == start && start == end):
                        x += item.InlineEnd;
                        line.Add(NewPlaced(item, 0, 0, x, 0));
                        break;
                    case ItemKind.Atomic when item.Start >= start && item.Start < end:
                        line.Add(NewPlaced(item, 0, 0, x + item.Box.MarginLeft, item.Box.Width));
                        x += item.Box.MarginLeft + item.Box.Width + item.Box.MarginRight;
                        break;
                    case ItemKind.ForcedBreak when item.Start >= start && item.Start < end:
                        if (item.Box.Kind == BoxKind.Text)
                            line.Add(NewPlaced(item, item.Start, item.Start, x, 0));
                        break;
                    case ItemKind.Text when item.End > start && item.Start < end:
                    {
                        int from = Math.Max(start, item.Start), to = Math.Min(end, item.End);
                        int width = TextWidth(item, from, to);
                        line.Add(NewPlaced(item, from, to, x, width));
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

        private static bool Collapsible(Item item) => item.Box.WhiteSpace is not (CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces);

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
            return box.Style.TextAlign.Keyword switch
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
            FontMetrics strut = engine.Text.Metrics(FontOf(container.Style), container.Style.FontSize);
            (int strutAscent, int strutDescent) = Extents(container.Style, strut);
            int ascent = strutAscent, descent = strutDescent;
            foreach (Placed placed in line)
            {
                if (placed.Item.Kind == ItemKind.Atomic)
                {
                    (int atomAscent, int atomDescent) = AlignedExtents(placed.Item.Box, strut);
                    ascent = Math.Max(ascent, atomAscent);
                    descent = Math.Max(descent, atomDescent);
                    continue;
                }
                (int a, int d) = Extents(placed.Item.Style, placed.Item.Metrics);
                ascent = Math.Max(ascent, a);
                descent = Math.Max(descent, d);
            }
            int baseline = top + ascent;
            Dictionary<LayoutBox, (int Left, int Right)> inlineBoxes = _inlineBoxes;
            inlineBoxes.Clear();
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
                        int start = item.Kind == ItemKind.ForcedBreak ? item.BreakSource : _sourceOffsets[placed.From];
                        int end = item.Kind == ItemKind.ForcedBreak ? start + 1 : placed.To > placed.From ? _sourceOffsets[placed.To - 1] + 1 : start;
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
                        (int atomAscent, _) = AlignedExtents(item.Box, strut);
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

        /// <summary>
        /// An atomic inline's ascent and descent: about its last line's baseline, or its bottom margin edge when it has no
        /// lines or clips its overflow (CSS 2.1 §10.8.1). A text field keeps its text's baseline, as browsers do.
        /// </summary>
        private static (int Ascent, int Descent) AtomicExtents(LayoutBox atom)
        {
            int outer = atom.MarginTop + atom.Height + atom.MarginBottom;
            bool clips = atom.Element != null && atom.Style.OverflowX.Keyword != CssKeywords.Visible && atom.Control != Dom.ControlKind.TextField;
            if (atom.LastBaseline < 0 || clips)
                return (outer, 0);
            int ascent = atom.MarginTop + atom.LastBaseline;
            return (ascent, outer - ascent);
        }

        /// <summary>
        /// An atomic inline's ascent and descent once its <c>vertical-align</c> moves it (CSS 2.1 §10.8.1), against the font of
        /// the line's container: <c>middle</c> puts its midpoint half an x-height above the baseline; <c>text-top</c> and
        /// <c>text-bottom</c> line its edge up with the font's content area; a length raises it. <c>top</c>, <c>bottom</c>,
        /// <c>sub</c> and <c>super</c> stay on the baseline.
        /// </summary>
        private static (int Ascent, int Descent) AlignedExtents(LayoutBox atom, FontMetrics parent)
        {
            (int ascent, int descent) = AtomicExtents(atom);
            int outer = ascent + descent;
            CompactValue align = atom.Style.VerticalAlign;
            if (align.Kind == CssValueKind.Length)
                ascent += LayoutUnits.FromPixels(align.Number);
            else if (align.Kind == CssValueKind.Keyword)
            {
                ascent = align.Keyword switch
                {
                    CssKeywords.Middle => outer / 2 + (int)MathF.Round(parent.XHeight / 2 * LayoutUnits.PerPixel),   // rounded, as Chromium does
                    CssKeywords.TextTop => LayoutUnits.FromPixels(parent.Ascent),
                    CssKeywords.TextBottom => outer - LayoutUnits.FromPixels(parent.Descent),
                    _ => ascent,
                };
            }
            return (ascent, outer - ascent);
        }

        /// <summary>An inline box's ascent and descent in the line: its font's, plus half the leading its line-height leaves, floored to whole pixels.</summary>
        private static (int Ascent, int Descent) Extents(ComputedStyle style, FontMetrics metrics)
        {
            float content = metrics.Ascent + metrics.Descent;
            CompactValue lineHeight = style.LineHeight;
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

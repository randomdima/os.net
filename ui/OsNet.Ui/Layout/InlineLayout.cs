using System;
using System.Collections.Generic;
using System.Text;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Style;

namespace OsNet.Ui.Layout
{
    /// <summary>A piece of a text node on one line: where it lies in the page, and which characters of the node it shows.</summary>
    public readonly record struct TextFragment(LayoutRect Rect, int Start, int End);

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
            public int InlineStart, InlineEnd;  // an inline box's margin, border and padding at its start and end
        }

        private readonly List<Item> _items = new List<Item>();
        private readonly StringBuilder _text = new StringBuilder();
        private readonly List<int> _sourceOffsets = new List<int>();
        private readonly List<TextGlyph> _glyphs = new List<TextGlyph>();
        private readonly List<(int Position, bool Mandatory)> _breaks = new List<(int, bool)>();

        /// <summary>Lays out <paramref name="box"/>'s inline content <paramref name="width"/> wide; returns the content height.</summary>
        public int Layout(LayoutBox box, int width)
        {
            _items.Clear();
            _text.Clear();
            _sourceOffsets.Clear();
            bool collapseSpace = true;
            Collect(box, ref collapseSpace);
            string text = _text.ToString();
            Shape(text);
            engine.Text.FindBreaks(text, _breaks);
            return BreakLines(box, text, width);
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
                            _items.Add(new Item { Kind = ItemKind.ForcedBreak, Box = child, Style = child.Style, Start = _text.Length, End = _text.Length });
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
                if (item.Kind != ItemKind.Text)
                    continue;
                engine.Text.Shape(font, size, text.AsSpan(item.Start, item.End - item.Start), _glyphs);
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

        private int BreakLines(LayoutBox box, string text, int available)
        {
            int whiteSpace = box.Style[CssProperty.WhiteSpace].Keyword;
            bool wrap = whiteSpace is not (CssKeywords.Nowrap or CssKeywords.Pre);
            var line = new List<Placed>();
            int y = 0, itemIndex = 0, position = 0;
            int breakIndex = 0;
            while (itemIndex < _items.Count)
            {
                line.Clear();
                // Skip collapsible spaces at the line's start.
                (itemIndex, position) = SkipLeadingSpaces(itemIndex, position, text);
                if (itemIndex >= _items.Count)
                    break;
                int lineStartItem = itemIndex, lineStartPosition = position;
                (int endItem, int endPosition, bool forced) = FindLineEnd(lineStartItem, lineStartPosition, text, available, wrap, ref breakIndex);
                // Place the items of the line.
                int x = 0;
                for (int i = lineStartItem; i <= endItem && i < _items.Count; i++)
                {
                    Item item = _items[i];
                    switch (item.Kind)
                    {
                        case ItemKind.Text:
                        {
                            int from = i == lineStartItem ? lineStartPosition : item.Start;
                            int to = i == endItem ? Math.Min(endPosition, item.End) : item.End;
                            if (to < from)
                                continue;
                            int width = TextWidth(item, from, to);
                            line.Add(new Placed { Item = item, From = from, To = to, X = x, Width = width });
                            x += width;
                            break;
                        }
                        case ItemKind.Open:
                            line.Add(new Placed { Item = item, X = x });
                            x += item.InlineStart;
                            break;
                        case ItemKind.Close:
                            x += item.InlineEnd;
                            line.Add(new Placed { Item = item, X = x });
                            break;
                        case ItemKind.Atomic:
                        {
                            LayoutBox atom = item.Box;
                            engine.Block.Layout(atom, available, -1);
                            line.Add(new Placed { Item = item, X = x + atom.MarginLeft, Width = atom.Width });
                            x += atom.MarginLeft + atom.Width + atom.MarginRight;
                            break;
                        }
                        case ItemKind.ForcedBreak:
                            if (item.Box.Kind == BoxKind.Text)
                                line.Add(new Placed { Item = item, From = item.Start, To = item.Start, X = x, Width = 0 });
                            break;
                    }
                }
                int lineWidth = TrimTrailingSpaces(line, text);
                y += PlaceLine(box, line, y, Offset(box, available, lineWidth));
                itemIndex = endItem;
                position = endPosition;
                if (forced)
                {
                    // Past the break item.
                    itemIndex = endItem + 1;
                    position = itemIndex < _items.Count ? _items[itemIndex].Start : position;
                }
                else if (itemIndex < _items.Count && position >= _items[itemIndex].End && _items[itemIndex].Kind == ItemKind.Text)
                {
                    itemIndex++;
                    position = itemIndex < _items.Count ? _items[itemIndex].Start : position;
                }
                else if (itemIndex < _items.Count && _items[itemIndex].Kind != ItemKind.Text && endPosition >= _items[itemIndex].End)
                    itemIndex++;
            }
            return y;
        }

        private (int Item, int Position) SkipLeadingSpaces(int item, int position, string text)
        {
            while (item < _items.Count)
            {
                Item current = _items[item];
                if (current.Kind != ItemKind.Text)
                    return (item, position);
                if (Collapsible(current))
                {
                    while (position < current.End && text[position] == ' ')
                        position++;
                }
                if (position < current.End)
                    return (item, position);
                item++;
                position = item < _items.Count ? _items[item].Start : position;
            }
            return (item, position);
        }

        private static bool Collapsible(Item item) => item.Style[CssProperty.WhiteSpace].Keyword is not (CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces);

        /// <summary>
        /// Where the line ends: the furthest break opportunity whose content (trailing spaces hanging) fits, else the first
        /// one; a forced break ends it at once. Returns the item and position the next line starts at.
        /// </summary>
        private (int Item, int Position, bool Forced) FindLineEnd(int startItem, int startPosition, string text, int available, bool wrap, ref int breakIndex)
        {
            int width = 0;
            int bestItem = -1, bestPosition = -1;
            for (int i = startItem; i < _items.Count; i++)
            {
                Item item = _items[i];
                switch (item.Kind)
                {
                    case ItemKind.ForcedBreak:
                        return (i, item.Start, true);
                    case ItemKind.Open:
                        width += item.InlineStart;
                        continue;
                    case ItemKind.Close:
                        width += item.InlineEnd;
                        continue;
                }
                int from = i == startItem ? startPosition : item.Start;
                // The break opportunities inside this item, in order.
                int segmentStart = from;
                foreach ((int opportunity, bool mandatory) in _breaks)
                {
                    if (opportunity <= from || opportunity > item.End)
                        continue;
                    int candidate = width + Width(item, segmentStart, opportunity, text);
                    int hanging = candidate - TrailingSpaces(item, segmentStart, opportunity, text);
                    if (wrap && hanging > available && bestItem >= 0)
                        return (bestItem, bestPosition, false);
                    width = candidate;
                    segmentStart = opportunity;
                    {
                        bestItem = i;
                        bestPosition = opportunity;
                    }
                    if (mandatory && opportunity == item.End)
                        break;
                }
                width += Width(item, segmentStart, item.End, text);
                if (wrap && width - TrailingSpaces(item, segmentStart, item.End, text) > available && bestItem >= 0)
                    return (bestItem, bestPosition, false);
            }
            return (_items.Count, int.MaxValue, false);
        }

        private static int Width(Item item, int from, int to, string text) => item.Kind == ItemKind.Atomic
            ? item.Box.MarginLeft + item.Box.Width + item.Box.MarginRight
            : TextWidth(item, from, to);

        private static int TrailingSpaces(Item item, int from, int to, string text)
        {
            if (item.Kind != ItemKind.Text || !Collapsible(item))
                return 0;
            int end = to;
            while (end > from && text[end - 1] == ' ')
                end--;
            return end == to ? 0 : TextWidth(item, from, to) - TextWidth(item, from, end);
        }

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
                    LayoutBox atom = placed.Item.Box;
                    ascent = Math.Max(ascent, atom.MarginTop + atom.Height + atom.MarginBottom);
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
                        container.Fragments.Add((item.Box.Text, new TextFragment(rect, start, end)));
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
                        item.Box.X = container.ContentLeft + offset + placed.X;
                        item.Box.Y = container.ContentTop + baseline - (item.Box.MarginTop + item.Box.Height + item.Box.MarginBottom) + item.Box.MarginTop;
                        break;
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
                container.InlineRects.Add((inline, rect));
            }
            return ascent + descent;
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

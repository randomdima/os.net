using System.Collections.Generic;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Layout;

namespace OsNet.Ui
{
    /// <summary>
    /// Scroll offsets, in whole pixels (Interaction-Plan.md §4.6): kept apart from layout, so a scroll repaints and never
    /// restyles or lays out. The root element's offset is the viewport's. Offsets stay clamped to what the content allows;
    /// a layout that shrinks the content clamps them again.
    /// </summary>
    public sealed class ScrollState(Document document, LayoutEngine layout)
    {
        private readonly Dictionary<Element, (int X, int Y)> _offsets = new Dictionary<Element, (int X, int Y)>();

        public (int X, int Y) Offset(Element element) => element != null && _offsets.TryGetValue(element, out var offset) ? offset : default;

        /// <summary>Whether the user can scroll <paramref name="element"/>: the root (the viewport), or a box with <c>overflow</c> auto or scroll.</summary>
        public bool IsScroller(Element element)
        {
            LayoutBox box = layout.BoxFor(element);
            if (box == null)
                return false;
            if (box == layout.Root)
                return true;
            int x = box.Style.OverflowX.Keyword, y = box.Style.OverflowY.Keyword;
            return x is CssKeywords.Auto or CssKeywords.Scroll || y is CssKeywords.Auto or CssKeywords.Scroll;
        }

        /// <summary>The furthest <paramref name="element"/> scrolls, in pixels.</summary>
        public (int X, int Y) Range(Element element)
        {
            LayoutBox box = layout.BoxFor(element);
            if (box == null)
                return default;
            (int x, int y) = layout.ScrollRange(box);
            return (Pixels(x), Pixels(y));

            static int Pixels(int units) => (units + LayoutUnits.PerPixel - 1) / LayoutUnits.PerPixel;
        }

        /// <summary>Scrolls <paramref name="element"/> to (<paramref name="x"/>, <paramref name="y"/>), clamped; true when that moved it (and a repaint is due).</summary>
        public bool ScrollTo(Element element, int x, int y)
        {
            (int maxX, int maxY) = Range(element);
            (int X, int Y) next = (System.Math.Clamp(x, 0, maxX), System.Math.Clamp(y, 0, maxY));
            if (next == Offset(element))
                return false;
            if (next == default)
                _offsets.Remove(element);
            else
                _offsets[element] = next;
            (document.DocumentElement ?? element).MarkDirty(NodeFlags.PaintDirty);
            return true;
        }

        /// <summary>An overlay scrollbar's thickness and its distance from the scroller's padding edge, in pixels.</summary>
        public const int ThumbSize = 8, ThumbInset = 2;

        /// <summary>The colour of a thumb: translucent black (RGBA).</summary>
        public const uint ThumbColor = 0x00000073;

        /// <summary>
        /// Where a thumb goes along a track of <paramref name="track"/> pixels, for a client of <paramref name="client"/>
        /// pixels scrolled by <paramref name="offset"/> of <paramref name="range"/>: its start and its length (at least 20 px,
        /// in proportion to what shows).
        /// </summary>
        public static (int Start, int Length) Thumb(int track, int client, int range, int offset)
        {
            int length = System.Math.Min(track, System.Math.Max(20, (int)((long)track * client / System.Math.Max(1, client + range))));
            int start = range > 0 ? (int)((long)(track - length) * offset / range) : 0;
            return (start, length);
        }

        /// <summary>After a layout: every offset within its scroller's new range (one whose element lost its box goes).</summary>
        internal void Clamp()
        {
            if (_offsets.Count == 0)
                return;
            foreach (Element element in new List<Element>(_offsets.Keys))
            {
                (int x, int y) = _offsets[element];
                if (layout.BoxFor(element) == null)
                    _offsets.Remove(element);
                else
                    ScrollTo(element, x, y);
            }
        }
    }
}

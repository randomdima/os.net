using System;
using System.Collections.Generic;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Layout
{
    /// <summary>An element's border box in the page, in layout units.</summary>
    public readonly record struct LayoutRect(int X, int Y, int Width, int Height);

    /// <summary>
    /// Lays out a styled document (UI-Engine-Plan.md §4.7): builds the box tree, lays the root out in the viewport (the
    /// initial containing block), and keeps every element's border box in page coordinates.
    /// </summary>
    public sealed class LayoutEngine
    {
        private readonly Dictionary<Element, LayoutRect> _boxes = new Dictionary<Element, LayoutRect>();
        private readonly Dictionary<TextNode, List<TextFragment>> _fragments = new Dictionary<TextNode, List<TextFragment>>();
        private readonly Dictionary<Element, LayoutBox> _principal = new Dictionary<Element, LayoutBox>();

        public LayoutEngine(ITextPort text, Diagnostics diagnostics)
        {
            Text = text;
            Diagnostics = diagnostics;
            Block = new BlockLayout(this);
            Inline = new InlineLayout(this);
            Positioned = new PositionedLayout(this);
            Flex = new FlexLayout(this);
        }

        public ITextPort Text { get; }

        /// <summary>The document's decoded images, for <c>img</c> boxes' intrinsic sizes; none when null.</summary>
        public Images.ImageStore Images { get; set; }
        public Diagnostics Diagnostics { get; }
        internal BlockLayout Block { get; }
        internal InlineLayout Inline { get; }
        internal PositionedLayout Positioned { get; }
        internal FlexLayout Flex { get; }

        public LayoutBox Root { get; private set; }
        public int ViewportWidth { get; private set; }
        public int ViewportHeight { get; private set; }

        public void Layout(Document document, float viewportWidth, float viewportHeight)
        {
            ViewportWidth = LayoutUnits.FromPixels(viewportWidth);
            ViewportHeight = LayoutUnits.FromPixels(viewportHeight);
            _boxes.Clear();
            _fragments.Clear();
            _principal.Clear();
            Root = new BoxTreeBuilder(Diagnostics, Images).Build(document.DocumentElement);
            Positioned.Begin();
            Block.Layout(Root, ViewportWidth, ViewportHeight);
            Positioned.LayoutDeferred();
            Place(Root, 0, 0);
            document.ClearFlags(NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty);
        }

        /// <summary>
        /// Points every box at its element's current style, after a restyle that changed only paint-only properties
        /// (<see cref="Style.StyleChange.Paint"/>): the used values stand, and paint reads the new colours. Text and
        /// anonymous boxes share the style of the box they are in, as BoxTreeBuilder gives it them.
        /// </summary>
        public void RefreshStyles()
        {
            if (Root != null)
                Refresh(Root, Root.Style);
        }

        private static void Refresh(LayoutBox box, Style.ComputedStyle parent)
        {
            box.Style = box.Element?.Style ?? parent;
            foreach (LayoutBox child in box.Children)
                Refresh(child, box.Style);
        }

        /// <summary>The pieces of <paramref name="text"/> on each line, in the page.</summary>
        public IReadOnlyList<TextFragment> FragmentsOf(TextNode text) => _fragments.TryGetValue(text, out List<TextFragment> list) ? list : [];

        /// <summary>The border box of <paramref name="element"/> in the page (an inline element's spans its pieces on every line); empty when it generated no box.</summary>
        public LayoutRect BoxOf(Element element) => _boxes.TryGetValue(element, out LayoutRect rect) ? rect : default;

        /// <summary>The element's block-level or atomic box; null for an inline element or one without a box.</summary>
        public LayoutBox BoxFor(Element element) => _principal.TryGetValue(element, out LayoutBox box) ? box : null;

        /// <summary>
        /// How far <paramref name="box"/>'s content can scroll, in layout units (Interaction-Plan.md §4.6): its scrollable
        /// overflow (CSS Overflow 3 §2.2: the descendants' boxes and text, a clipping descendant counting as its border box,
        /// fixed boxes not at all, with the box's end padding after them) past its padding box. Zero where it fits.
        /// </summary>
        public (int X, int Y) ScrollRange(LayoutBox box)
        {
            if (box == Root)
            {
                // The viewport scrolls the root's margin box and whatever overflows it (CSS Overflow 3 §3.3).
                (int x, int y) = OverflowRange(box, 0, 0);
                int marginRight = box.X + box.Width + box.MarginRight + x, marginBottom = box.Y + box.Height + box.MarginBottom + y;
                return (Math.Max(0, marginRight - ViewportWidth), Math.Max(0, marginBottom - ViewportHeight));
            }
            return OverflowRange(box, box.PaddingRight, box.PaddingBottom);
        }

        /// <summary>How far past its padding box the box's content (with the end padding after it) reaches.</summary>
        private static (int X, int Y) OverflowRange(LayoutBox box, int endPaddingRight, int endPaddingBottom)
        {
            int right = 0, bottom = 0;
            foreach (LayoutBox child in box.Children)
                Extend(child, child.Kind is BoxKind.Inline or BoxKind.Text ? 0 : child.X + child.RelativeX,
                    child.Kind is BoxKind.Inline or BoxKind.Text ? 0 : child.Y + child.RelativeY, 0, 0, ref right, ref bottom);
            int paddingRight = box.Width - box.BorderRight, paddingBottom = box.Height - box.BorderBottom;
            return (Math.Max(0, right + endPaddingRight - paddingRight), Math.Max(0, bottom + endPaddingBottom - paddingBottom));

            static void Extend(LayoutBox b, int x, int y, int containerX, int containerY, ref int right, ref int bottom)
            {
                if (b.Element != null && b.Style.Position.Keyword == Css.CssKeywords.Fixed)
                    return;
                if (b.Kind == BoxKind.Text)
                {
                    foreach (TextFragment fragment in b.Fragments)
                    {
                        right = Math.Max(right, containerX + fragment.Rect.X + fragment.Rect.Width);
                        bottom = Math.Max(bottom, containerY + fragment.Rect.Y + fragment.Rect.Height);
                    }
                    return;
                }
                if (b.Kind == BoxKind.Inline)
                {
                    foreach (LayoutRect piece in b.Pieces)
                    {
                        right = Math.Max(right, containerX + piece.X + piece.Width);
                        bottom = Math.Max(bottom, containerY + piece.Y + piece.Height);
                    }
                    foreach (LayoutBox child in b.Children)
                        Extend(child, containerX + child.X + child.RelativeX, containerY + child.Y + child.RelativeY, containerX, containerY, ref right, ref bottom);
                    return;
                }
                right = Math.Max(right, x + b.Width);
                bottom = Math.Max(bottom, y + b.Height);
                if (b.Style.OverflowX.Keyword != Css.CssKeywords.Visible)
                    return;                                         // it clips its own content
                foreach (LayoutBox child in b.Children)
                {
                    bool inFlow = child.Kind is BoxKind.Inline or BoxKind.Text;
                    Extend(child, inFlow ? x : x + child.X + child.RelativeX, inFlow ? y : y + child.Y + child.RelativeY, x, y, ref right, ref bottom);
                }
            }
        }

        /// <summary>Inline content has no position of its own: text fragments, inline box pieces and atomic inlines are placed relative to the container.</summary>
        private void PlaceInlineContent(LayoutBox box, int containerX, int containerY)
        {
            if (box.Kind == BoxKind.Text)
            {
                if (!_fragments.TryGetValue(box.Text, out List<TextFragment> list))
                    _fragments[box.Text] = list = new List<TextFragment>();
                foreach (TextFragment fragment in box.Fragments)
                {
                    LayoutRect r = fragment.Rect;
                    list.Add(fragment with { Rect = new LayoutRect(containerX + r.X, containerY + r.Y, r.Width, r.Height) });
                }
                return;
            }
            foreach (LayoutRect r in box.Pieces)
            {
                var placed = new LayoutRect(containerX + r.X, containerY + r.Y, r.Width, r.Height);
                _boxes[box.Element] = _boxes.TryGetValue(box.Element, out LayoutRect before) ? Union(before, placed) : placed;
            }
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is BoxKind.Inline or BoxKind.Text)
                    PlaceInlineContent(child, containerX, containerY);
                else
                    Place(child, containerX, containerY);
            }
        }

        private static LayoutRect Union(LayoutRect a, LayoutRect b)
        {
            int left = System.Math.Min(a.X, b.X), top = System.Math.Min(a.Y, b.Y);
            int right = System.Math.Max(a.X + a.Width, b.X + b.Width), bottom = System.Math.Max(a.Y + a.Height, b.Y + b.Height);
            return new LayoutRect(left, top, right - left, bottom - top);
        }

        private void Place(LayoutBox box, int parentX, int parentY)
        {
            int x = parentX + box.X + box.RelativeX, y = parentY + box.Y + box.RelativeY;
            if (box.Element != null && box.Kind != BoxKind.Inline)
            {
                _boxes[box.Element] = new LayoutRect(x, y, box.Width, box.Height);
                _principal[box.Element] = box;
            }
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is not (BoxKind.Inline or BoxKind.Text))
                    Place(child, x, y);
                else
                    PlaceInlineContent(child, x, y);
            }
        }
    }
}

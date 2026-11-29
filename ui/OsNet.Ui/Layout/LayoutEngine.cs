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

        /// <summary>
        /// The element under a point in the page (layout units): the deepest whose border box holds it, a later sibling
        /// before an earlier one, a descendant outside its ancestor's box included; null when none does.
        /// </summary>
        /// <remarks>Document order stands in for paint order: z-index, positioned elements painted later and clipping are U3's (UI-Plan.md).</remarks>
        public Element ElementAt(Document document, int x, int y) => document.DocumentElement is { } root ? ElementAt(root, x, y) : null;

        private Element ElementAt(Element element, int x, int y)
        {
            for (Node child = element.LastChild; child != null; child = child.PreviousSibling)
            {
                if (child is Element childElement && ElementAt(childElement, x, y) is { } hit)
                    return hit;
            }
            return _boxes.TryGetValue(element, out LayoutRect r) && x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height ? element : null;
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
                _boxes[box.Element] = new LayoutRect(x, y, box.Width, box.Height);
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

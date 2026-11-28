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

        public LayoutEngine(ITextPort text, Diagnostics diagnostics)
        {
            Text = text;
            Diagnostics = diagnostics;
            Block = new BlockLayout(this);
            Inline = new InlineLayout(this);
            Positioned = new PositionedLayout(this);
        }

        public ITextPort Text { get; }
        public Diagnostics Diagnostics { get; }
        internal BlockLayout Block { get; }
        internal InlineLayout Inline { get; }
        internal PositionedLayout Positioned { get; }

        public LayoutBox Root { get; private set; }
        public int ViewportWidth { get; private set; }
        public int ViewportHeight { get; private set; }

        public void Layout(Document document, float viewportWidth, float viewportHeight)
        {
            ViewportWidth = LayoutUnits.FromPixels(viewportWidth);
            ViewportHeight = LayoutUnits.FromPixels(viewportHeight);
            _boxes.Clear();
            Root = new BoxTreeBuilder(Diagnostics).Build(document.DocumentElement);
            Positioned.Begin();
            Block.Layout(Root, ViewportWidth, ViewportHeight);
            Positioned.LayoutDeferred();
            Place(Root, 0, 0);
        }

        /// <summary>The border box of <paramref name="element"/> in the page; empty when it generated no box.</summary>
        public LayoutRect BoxOf(Element element) => _boxes.TryGetValue(element, out LayoutRect rect) ? rect : default;

        private void Place(LayoutBox box, int parentX, int parentY)
        {
            int x = parentX + box.X + box.RelativeX, y = parentY + box.Y + box.RelativeY;
            if (box.Element != null)
                _boxes[box.Element] = new LayoutRect(x, y, box.Width, box.Height);
            foreach (LayoutBox child in box.Children)
                Place(child, x, y);
        }
    }
}

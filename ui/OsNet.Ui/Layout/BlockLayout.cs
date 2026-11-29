using System;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Style;

namespace OsNet.Ui.Layout
{
    /// <summary>
    /// Block formatting (CSS 2.1 §10.3.3, §10.6.3, §8.3.1; UI-Engine-Plan.md §4.7): widths from the containing block,
    /// auto margins, min and max sizes; children stacked with their adjoining margins collapsed; heights from content.
    /// </summary>
    internal sealed class BlockLayout(LayoutEngine engine)
    {
        /// <summary>A value of the style in layout units: a length, or a percentage of <paramref name="basis"/> (-1 when the basis is indefinite: the value is then null).</summary>
        public static int? Resolve(CompactValue value, int basis)
        {
            if (value.Kind == CssValueKind.Length)
                return LayoutUnits.FromPixels(value.Number);
            if (value.Kind == CssValueKind.Percentage && basis >= 0)
                return LayoutUnits.FromPixels(LayoutUnits.ToPixels(basis) * value.Number / 100);
            return null;
        }

        public static int? Resolve(CssValue value, int basis)
        {
            if (value.Kind == CssValueKind.Length)
                return LayoutUnits.FromPixels(value.Number);
            if (value.Kind == CssValueKind.Percentage && basis >= 0)
                return LayoutUnits.FromPixels(LayoutUnits.ToPixels(basis) * value.Number / 100);
            return null;
        }

        /// <summary>Margins, borders and padding; percentages of padding and margin refer to the containing block's width.</summary>
        public static void BoxModel(LayoutBox box, int containingWidth)
        {
            ComputedStyle style = box.Style;
            box.MarginTop = Resolve(style.MarginTop, containingWidth) ?? 0;
            box.MarginRight = Resolve(style.MarginRight, containingWidth) ?? 0;
            box.MarginBottom = Resolve(style.MarginBottom, containingWidth) ?? 0;
            box.MarginLeft = Resolve(style.MarginLeft, containingWidth) ?? 0;
            box.PaddingTop = Resolve(style.PaddingTop, containingWidth) ?? 0;
            box.PaddingRight = Resolve(style.PaddingRight, containingWidth) ?? 0;
            box.PaddingBottom = Resolve(style.PaddingBottom, containingWidth) ?? 0;
            box.PaddingLeft = Resolve(style.PaddingLeft, containingWidth) ?? 0;
            box.BorderTop = LayoutUnits.FromPixels(style.BorderTopWidth.Number);
            box.BorderRight = LayoutUnits.FromPixels(style.BorderRightWidth.Number);
            box.BorderBottom = LayoutUnits.FromPixels(style.BorderBottomWidth.Number);
            box.BorderLeft = LayoutUnits.FromPixels(style.BorderLeftWidth.Number);
        }

        public static bool BorderBox(ComputedStyle style) => style.BoxSizing.Keyword == CssKeywords.BorderBox;

        /// <summary>A block establishes a new formatting context: its margins never collapse with its children's.</summary>
        public static bool EstablishesContext(LayoutBox box)
        {
            ComputedStyle style = box.Style;
            return box.Parent == null || box.Kind == BoxKind.InlineBlock
                   || style.OverflowX.Keyword != CssKeywords.Visible
                   || style.Position.Keyword is CssKeywords.Absolute or CssKeywords.Fixed
                   || style.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex
                   || (box.Parent?.Style.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex);
        }

        /// <summary>
        /// Lays out a block-level box in a containing block <paramref name="containingWidth"/> wide (and <paramref name="containingHeight"/>
        /// high, or -1). With <paramref name="shrinkToFit"/> (inline-blocks, absolutely positioned boxes), an auto width is
        /// the content's preferred width within what is available (CSS 2.1 §10.3.5).
        /// </summary>
        public void Layout(LayoutBox box, int containingWidth, int containingHeight, bool shrinkToFit = false)
        {
            ComputedStyle style = box.Style;
            if (box.Element != null)
                BoxModel(box, containingWidth);
            int horizontal = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            int? width = box.Element != null ? Resolve(style.Width, containingWidth) : null;
            if (width != null && BorderBox(style))
                width = Math.Max(0, width.Value - horizontal);
            if (box.Replaced && width == null)
                width = ReplacedWidth(box, containingHeight);
            if (width == null && box.Control is ControlKind.TextField or ControlKind.TextArea)
                width = ControlWidth(box);
            bool autoLeft = box.Element != null && style.MarginLeft.IsKeyword(CssKeywords.Auto);
            bool autoRight = box.Element != null && style.MarginRight.IsKeyword(CssKeywords.Auto);
            int content = width ?? Math.Max(0, containingWidth - box.MarginLeft - box.MarginRight - horizontal);
            if (width == null && shrinkToFit)
            {
                (int min, int max) = IntrinsicContentWidths(box);
                content = Math.Min(Math.Max(min, content), max);
            }
            content = ClampWidth(box, content, containingWidth, horizontal);
            if (width != null || content != containingWidth - box.MarginLeft - box.MarginRight - horizontal)
            {
                // Over-constrained or with auto margins: the auto margins take the rest (centred when both are auto).
                int rest = containingWidth - content - horizontal - (autoLeft ? 0 : box.MarginLeft) - (autoRight ? 0 : box.MarginRight);
                if (autoLeft && autoRight)
                {
                    box.MarginLeft = Math.Max(0, rest / 2);
                    box.MarginRight = rest - box.MarginLeft;
                }
                else if (autoLeft)
                    box.MarginLeft = rest;
                else if (autoRight)
                    box.MarginRight = rest;
            }
            box.Width = content + horizontal;
            box.CollapsedTop = default(CollapsedMargin).With(box.MarginTop);
            box.CollapsedBottom = default(CollapsedMargin).With(box.MarginBottom);

            LayoutContentAndHeight(box, content, containingHeight, forcedHeight: -1);
            if (box.Kind == BoxKind.Block && box.Children.Count == 0 && Resolve(style.Height, containingHeight) == null)
                box.CollapsesThrough = box.Height == 0 && !EstablishesContext(box);
            if (box.CollapsesThrough)
                box.CollapsedTop = box.CollapsedBottom = box.CollapsedTop.With(box.CollapsedBottom);
            Relative(box, containingWidth, containingHeight);
        }

        /// <summary>
        /// Lays out the box's content <paramref name="content"/> wide and sets its height: <paramref name="forcedHeight"/> (a
        /// border-box height a flex container imposes) when not -1, else its own height, else its content's, clamped.
        /// </summary>
        private void LayoutContentAndHeight(LayoutBox box, int content, int containingHeight, int forcedHeight)
        {
            ComputedStyle style = box.Style;
            int vertical = box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom;
            int definite = forcedHeight >= 0 ? forcedHeight - vertical : DefiniteHeight(box, containingHeight);
            bool flex = box.Element != null && style.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex;
            int contentHeight = box.Replaced ? ReplacedHeight(box, content)
                : flex ? engine.Flex.Layout(box, content, definite)
                : box.Kind == BoxKind.InlineContainer || box.InlineContent ? engine.Inline.Layout(box, content)
                : LayoutChildren(box, content, definite);
            if (box.Control == ControlKind.TextArea)
                contentHeight = ControlRows(box);
            if (forcedHeight >= 0)
            {
                box.Height = forcedHeight;
                return;
            }
            int? height = box.Element != null ? Resolve(style.Height, containingHeight) : null;
            if (height != null && BorderBox(style))
                height = Math.Max(0, height.Value - vertical);
            box.Height = ClampHeight(box, height ?? contentHeight, containingHeight, vertical) + vertical;
        }

        /// <summary>
        /// Lays out a flex item at the border-box width the flex algorithm gave it (and height, or -1 to take its content's),
        /// in a container <paramref name="containingWidth"/> wide for its percentages.
        /// </summary>
        public void LayoutAt(LayoutBox box, int width, int height, int containingWidth, int containingHeight)
        {
            if (box.Element != null)
                BoxModel(box, containingWidth);
            box.Width = width;
            box.CollapsedTop = default(CollapsedMargin).With(box.MarginTop);
            box.CollapsedBottom = default(CollapsedMargin).With(box.MarginBottom);
            int content = Math.Max(0, width - box.BorderLeft - box.PaddingLeft - box.PaddingRight - box.BorderRight);
            LayoutContentAndHeight(box, content, containingHeight, height);
            Relative(box, containingWidth, containingHeight);
        }

        /// <summary>
        /// A replaced box's content width when CSS leaves it auto (CSS 2.1 §10.3.2): its width attribute, else its height
        /// (CSS's, else the attribute) times the image's ratio, else the image's width.
        /// </summary>
        /// <summary>
        /// A text control's width when its own is auto: its <c>size</c> (a field) or <c>cols</c> (a text area) columns of
        /// "0", 20 by default. HTML sizes them by the font's average character width; <c>ch</c> is close and the engine's own.
        /// </summary>
        private int ControlWidth(LayoutBox box)
        {
            int columns = Number(box.Element, box.Control == ControlKind.TextArea ? "cols" : "size", 20);
            return LayoutUnits.FromPixels(columns * engine.Inline.ZeroAdvance(box.Style));
        }

        /// <summary>A text area's content height: its <c>rows</c> (2 by default) lines; what it holds beyond them scrolls.</summary>
        private int ControlRows(LayoutBox box) => Number(box.Element, "rows", 2) * engine.Inline.LineHeight(box.Style);

        private static int Number(Element element, string name, int fallback)
        {
            int atom = element.Document.Atoms.Find(name);
            return atom != AtomTable.None && int.TryParse(element.GetAttribute(atom), out int value) && value > 0 ? value : fallback;
        }

        private static int ReplacedWidth(LayoutBox box, int containingHeight)
        {
            if (box.HintWidth >= 0)
                return box.HintWidth;
            int? height = Resolve(box.Style.Height, containingHeight);
            if (height != null && BorderBox(box.Style))
                height = Math.Max(0, height.Value - box.BorderTop - box.PaddingTop - box.PaddingBottom - box.BorderBottom);
            height ??= box.HintHeight >= 0 ? box.HintHeight : null;
            if (height != null && box.IntrinsicWidth > 0 && box.IntrinsicHeight > 0)
                return (int)((long)height.Value * box.IntrinsicWidth / box.IntrinsicHeight);
            return box.IntrinsicWidth;
        }

        /// <summary>Its content height when CSS leaves it auto (§10.6.2): the height attribute, else its width over the image's ratio, else the image's height.</summary>
        private static int ReplacedHeight(LayoutBox box, int contentWidth)
        {
            if (box.HintHeight >= 0)
                return box.HintHeight;
            if (box.IntrinsicWidth > 0 && box.IntrinsicHeight > 0)
                return (int)((long)contentWidth * box.IntrinsicHeight / box.IntrinsicWidth);
            return box.IntrinsicHeight;
        }

        private int DefiniteHeight(LayoutBox box, int containingHeight)
        {
            if (box.Element == null)
                return -1;
            int? height = Resolve(box.Style.Height, containingHeight);
            if (height == null)
                return box.Parent == null ? containingHeight : -1;          // the root fills the viewport's height as its percentages' basis
            return BorderBox(box.Style) ? height.Value - box.BorderTop - box.PaddingTop - box.PaddingBottom - box.BorderBottom : height.Value;
        }

        public static int ClampWidth(LayoutBox box, int content, int containingWidth, int horizontal)
        {
            if (box.Element == null)
                return content;
            int? max = Resolve(box.Style.MaxWidth, containingWidth);
            int? min = Resolve(box.Style.MinWidth, containingWidth);
            bool borderBox = BorderBox(box.Style);
            if (max != null)
                content = Math.Min(content, borderBox ? max.Value - horizontal : max.Value);
            if (min != null)
                content = Math.Max(content, borderBox ? min.Value - horizontal : min.Value);
            return Math.Max(0, content);
        }

        public static int ClampHeight(LayoutBox box, int content, int containingHeight, int vertical)
        {
            if (box.Element == null)
                return content;
            int? max = Resolve(box.Style.MaxHeight, containingHeight);
            int? min = Resolve(box.Style.MinHeight, containingHeight);
            bool borderBox = BorderBox(box.Style);
            if (max != null)
                content = Math.Min(content, borderBox ? max.Value - vertical : max.Value);
            if (min != null)
                content = Math.Max(content, borderBox ? min.Value - vertical : min.Value);
            return Math.Max(0, content);
        }

        /// <summary>
        /// Stacks the in-flow children: a child's top margin collapses with the bottom margin before it, and into this box's
        /// own top (bottom) margin when nothing (border, padding, a formatting context) separates them. Returns the content height.
        /// </summary>
        private int LayoutChildren(LayoutBox box, int contentWidth, int contentHeight)
        {
            bool context = EstablishesContext(box);
            bool topAdjoins = !context && box.BorderTop == 0 && box.PaddingTop == 0;
            bool heightAuto = box.Element == null || box.Style.Height.IsKeyword(CssKeywords.Auto);
            bool bottomAdjoins = !context && box.BorderBottom == 0 && box.PaddingBottom == 0 && heightAuto;
            box.CollapsedTop = default(CollapsedMargin).With(box.MarginTop);
            box.CollapsedBottom = default(CollapsedMargin).With(box.MarginBottom);

            int y = box.ContentTop;
            var pending = default(CollapsedMargin);
            bool first = true;
            foreach (LayoutBox child in box.Children)
            {
                if (engine.Positioned.IsOutOfFlow(child))
                {
                    // Its static position: where the next in-flow box's border edge would start.
                    child.StaticX = box.ContentLeft;
                    child.StaticY = y + (first && topAdjoins ? 0 : pending.Value);
                    engine.Positioned.Defer(child);
                    continue;
                }
                Layout(child, contentWidth, contentHeight);
                child.X = box.ContentLeft + child.MarginLeft;
                if (child.CollapsesThrough)
                {
                    pending = pending.With(child.CollapsedTop);
                    child.Y = y + pending.Value;
                    if (first && topAdjoins)
                        child.Y = y;
                    continue;
                }
                CollapsedMargin before = pending.With(child.CollapsedTop);
                if (first && topAdjoins)
                {
                    box.CollapsedTop = box.CollapsedTop.With(before);
                    child.Y = y;
                }
                else
                    child.Y = y + before.Value;
                y = child.Y + child.Height;
                pending = child.CollapsedBottom;
                first = false;
            }
            if (first)
            {
                // Nothing but boxes margins collapse through: their margins join this box's own, top and bottom.
                if (topAdjoins)
                    box.CollapsedTop = box.CollapsedTop.With(pending);
                box.CollapsesThrough = topAdjoins && bottomAdjoins && box.Element != null
                                       && Resolve(box.Style.MinHeight, contentHeight).GetValueOrDefault() == 0;
                return 0;
            }
            if (bottomAdjoins)
            {
                box.CollapsedBottom = box.CollapsedBottom.With(pending);
                return y - box.ContentTop;
            }
            return y + pending.Value - box.ContentTop;
        }

        /// <summary>
        /// The content's min-content and max-content widths (CSS Sizing 3 §5): of inline content, the widest unbreakable
        /// piece and the widest line unwrapped; of blocks, the widest child with its own edges (or its fixed width).
        /// </summary>
        public (int Min, int Max) IntrinsicContentWidths(LayoutBox box)
        {
            if (box.Control is ControlKind.TextField or ControlKind.TextArea)
            {
                int width = ControlWidth(box);
                return (width, width);
            }
            if (box.Replaced)
            {
                int width = ReplacedWidth(box, -1);
                return (width, width);
            }
            if (box.Element != null && box.Style.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex)
                return engine.Flex.IntrinsicWidths(box);
            if (box.Kind == BoxKind.InlineContainer || box.InlineContent)
                return engine.Inline.IntrinsicWidths(box);
            int min = 0, max = 0;
            foreach (LayoutBox child in box.Children)
            {
                if (engine.Positioned.IsOutOfFlow(child))
                    continue;
                (int childMin, int childMax) = OuterIntrinsicWidths(child);
                min = Math.Max(min, childMin);
                max = Math.Max(max, childMax);
            }
            return (min, max);
        }

        /// <summary>
        /// A box's min-content and max-content contributions (CSS Sizing 3 §5.2): its intrinsic widths, or its fixed width,
        /// clamped by min-width and max-width, with its margins, borders and padding (percentages of an unknown width count as 0).
        /// </summary>
        public (int Min, int Max) OuterIntrinsicWidths(LayoutBox box)
        {
            if (box.Element != null)
                BoxModel(box, 0);
            int horizontal = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            int edges = box.MarginLeft + horizontal + box.MarginRight;
            int? fixedWidth = box.Element != null ? Resolve(box.Style.Width, -1) : null;
            int min, max;
            if (fixedWidth != null)
                min = max = BorderBox(box.Style) ? fixedWidth.Value - horizontal : fixedWidth.Value;
            else
                (min, max) = IntrinsicContentWidths(box);
            return (ClampWidth(box, min, -1, horizontal) + edges, ClampWidth(box, max, -1, horizontal) + edges);
        }

        /// <summary>Relative positioning (CSS 2.1 §9.4.3): an offset from where flow placed the box; left wins over right, top over bottom.</summary>
        public static void Relative(LayoutBox box, int containingWidth, int containingHeight)
        {
            if (box.Element == null || box.Style.Position.Keyword != CssKeywords.Relative)
                return;
            ComputedStyle style = box.Style;
            int? left = Resolve(style.Left, containingWidth), right = Resolve(style.Right, containingWidth);
            int? top = Resolve(style.Top, containingHeight), bottom = Resolve(style.Bottom, containingHeight);
            box.RelativeX = left ?? (right != null ? -right.Value : 0);
            box.RelativeY = top ?? (bottom != null ? -bottom.Value : 0);
        }
    }
}

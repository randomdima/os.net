using System;
using System.Collections.Generic;
using OsNet.Ui.Css;

namespace OsNet.Ui.Layout
{
    /// <summary>
    /// Absolute and fixed positioning (CSS 2.1 §10.3.7, §10.6.4; UI-Engine-Plan.md §4.7): boxes taken out of flow,
    /// laid out once flow is done, in their containing block (the nearest positioned ancestor's padding box, or the
    /// viewport for fixed); insets place them, and without insets they keep their static position.
    /// </summary>
    internal sealed class PositionedLayout(LayoutEngine engine)
    {
        private readonly Queue<LayoutBox> _deferred = new Queue<LayoutBox>();

        public void Begin() => _deferred.Clear();

        public bool IsOutOfFlow(LayoutBox box)
            => box.Element != null && box.Style[CssProperty.Position].Keyword is CssKeywords.Absolute or CssKeywords.Fixed;

        public void Defer(LayoutBox box) => _deferred.Enqueue(box);

        /// <summary>Lays out every deferred box, in tree order; boxes deferred while doing so (positioned inside positioned) follow.</summary>
        public void LayoutDeferred()
        {
            while (_deferred.Count > 0)
                Layout(_deferred.Dequeue());
        }

        private void Layout(LayoutBox box)
        {
            bool fixedToViewport = box.Style[CssProperty.Position].Keyword == CssKeywords.Fixed;
            (int cbX, int cbY, int cbWidth, int cbHeight) = fixedToViewport ? (0, 0, engine.ViewportWidth, engine.ViewportHeight) : ContainingBlock(box);
            var style = box.Style;
            int? left = BlockLayout.Resolve(style[CssProperty.Left], cbWidth), right = BlockLayout.Resolve(style[CssProperty.Right], cbWidth);
            int? top = BlockLayout.Resolve(style[CssProperty.Top], cbHeight), bottom = BlockLayout.Resolve(style[CssProperty.Bottom], cbHeight);
            BlockLayout.BoxModel(box, cbWidth);
            // With both insets and an auto width, the width fills between them; else it shrinks to fit what is available.
            bool stretch = left != null && right != null && style[CssProperty.Width].IsKeyword(CssKeywords.Auto);
            int available = cbWidth - (left ?? 0) - (right ?? 0);
            engine.Block.Layout(box, stretch ? available : Math.Max(0, available), cbHeight, shrinkToFit: !stretch);

            (int parentX, int parentY) = PageOrigin(box.Parent);
            int x = left != null ? cbX + left.Value + box.MarginLeft
                : right != null ? cbX + cbWidth - right.Value - box.MarginRight - box.Width
                : parentX + box.StaticX + box.MarginLeft;
            int y = top != null ? cbY + top.Value + box.MarginTop
                : bottom != null ? cbY + cbHeight - bottom.Value - box.MarginBottom - box.Height
                : parentY + box.StaticY + box.MarginTop;
            box.X = x - parentX;
            box.Y = y - parentY;
            box.RelativeX = box.RelativeY = 0;
        }

        /// <summary>The padding box of the nearest positioned ancestor, else the initial containing block, in page coordinates.</summary>
        private (int X, int Y, int Width, int Height) ContainingBlock(LayoutBox box)
        {
            for (LayoutBox ancestor = box.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor.Element == null || ancestor.Style[CssProperty.Position].Keyword == CssKeywords.Static)
                    continue;
                (int x, int y) = PageOrigin(ancestor);
                return (x + ancestor.BorderLeft, y + ancestor.BorderTop, ancestor.Width - ancestor.BorderLeft - ancestor.BorderRight,
                        ancestor.Height - ancestor.BorderTop - ancestor.BorderBottom);
            }
            return (0, 0, engine.ViewportWidth, engine.ViewportHeight);
        }

        /// <summary>A box's border-box origin in the page: its own and its ancestors' positions and relative offsets.</summary>
        private static (int X, int Y) PageOrigin(LayoutBox box)
        {
            int x = 0, y = 0;
            for (; box != null; box = box.Parent)
            {
                if (box.Kind is BoxKind.Inline or BoxKind.Text)
                    continue;
                x += box.X + box.RelativeX;
                y += box.Y + box.RelativeY;
            }
            return (x, y);
        }
    }
}

using System;
using System.Collections.Generic;
using OsNet.Ui.Css;
using OsNet.Ui.Style;

namespace OsNet.Ui.Layout
{
    /// <summary>
    /// Flex layout (CSS Flexbox 1 §9; UI-Engine-Plan.md §4.7): flex base and hypothetical sizes, lines, flexible lengths
    /// resolved with freezing, cross sizes and stretching, then justify-content, align-content and align-self. Rows and
    /// columns, wrapping and gaps; baseline alignment acts as flex-start in U1.
    /// </summary>
    internal sealed class FlexLayout(LayoutEngine engine)
    {
        private sealed class FlexItem
        {
            public LayoutBox Box;
            public float Grow, Shrink;
            public int Base, Hypothetical, Min, Max;   // inner (content-box) main sizes
            public int MainEdges, CrossEdges;           // margins, borders and padding along each axis
            public int MainBorderPadding, CrossBorderPadding;
            public int Target;                          // the resolved inner main size
            public bool Frozen;
            public int Cross;                           // the border-box cross size
            public int MainPosition, CrossPosition;     // of the margin box, in the container's content box
            public int AlignSelf;
            public bool AutoMainStart, AutoMainEnd;

            public int OuterTarget => Target + MainEdges;
            public int OuterCross => Cross + CrossEdges - CrossBorderPadding;
        }

        /// <summary>Lays out <paramref name="container"/>'s items in a content box <paramref name="contentWidth"/> wide (and <paramref name="definiteHeight"/> high, or -1); returns the content height.</summary>
        public int Layout(LayoutBox container, int contentWidth, int definiteHeight)
        {
            ComputedStyle style = container.Style;
            int direction = style[CssProperty.FlexDirection].Keyword;
            bool row = direction is CssKeywords.Row or CssKeywords.RowReverse;
            bool reverse = direction is CssKeywords.RowReverse or CssKeywords.ColumnReverse;
            bool wrap = style[CssProperty.FlexWrap].Keyword != CssKeywords.Nowrap;
            int mainSize = row ? contentWidth : definiteHeight;
            int crossSize = row ? definiteHeight : contentWidth;
            int mainGap = Gap(style[row ? CssProperty.ColumnGap : CssProperty.RowGap], row ? contentWidth : definiteHeight);
            int crossGap = Gap(style[row ? CssProperty.RowGap : CssProperty.ColumnGap], row ? definiteHeight : contentWidth);

            var items = new List<FlexItem>();
            foreach (LayoutBox child in container.Children)
            {
                if (engine.Positioned.IsOutOfFlow(child))
                {
                    child.StaticX = container.ContentLeft;
                    child.StaticY = container.ContentTop;
                    engine.Positioned.Defer(child);
                    continue;
                }
                items.Add(Item(child, container, row, contentWidth, definiteHeight));
            }

            // Lines: break before the item that would overflow the main size (a single line when nowrap or the size is indefinite).
            var lines = new List<List<FlexItem>>();
            var current = new List<FlexItem>();
            int used = 0;
            foreach (FlexItem item in items)
            {
                int outer = item.Hypothetical + item.MainEdges;
                if (wrap && mainSize >= 0 && current.Count > 0 && used + mainGap + outer > mainSize)
                {
                    lines.Add(current);
                    current = new List<FlexItem>();
                    used = 0;
                }
                used += (current.Count > 0 ? mainGap : 0) + outer;
                current.Add(item);
            }
            if (current.Count > 0)
                lines.Add(current);

            int usedMain = 0;
            foreach (List<FlexItem> line in lines)
            {
                if (mainSize >= 0)
                    ResolveFlexibleLengths(line, mainSize, mainGap);
                else
                {
                    foreach (FlexItem item in line)
                        item.Target = item.Hypothetical;
                }
                usedMain = Math.Max(usedMain, Sum(line, mainGap));
            }
            int main = mainSize >= 0 ? mainSize : usedMain;

            // Cross sizes: each item laid out at its main size, then lines as tall as their tallest item (or the container, if single and definite).
            var lineCross = new int[lines.Count];
            for (int l = 0; l < lines.Count; l++)
            {
                foreach (FlexItem item in lines[l])
                {
                    LayoutItem(item, row, contentWidth, definiteHeight, crossFromLine: -1);
                    lineCross[l] = Math.Max(lineCross[l], item.OuterCross);
                }
            }
            if (lines.Count == 1 && crossSize >= 0 && !wrap)
                lineCross[0] = crossSize;

            // align-content: the lines in the cross axis (stretching them when there is room and nothing else is asked for).
            int totalCross = 0;
            for (int l = 0; l < lines.Count; l++)
                totalCross += lineCross[l] + (l > 0 ? crossGap : 0);
            int containerCross = crossSize >= 0 ? crossSize : totalCross;
            int alignContent = style[CssProperty.AlignContent].Keyword;
            int crossFree = containerCross - totalCross;
            if (wrap && crossFree > 0 && alignContent is CssKeywords.Normal or CssKeywords.Stretch && crossSize >= 0)
            {
                int extra = crossFree / lines.Count;
                for (int l = 0; l < lines.Count; l++)
                    lineCross[l] += extra;
                crossFree = 0;
            }
            (int crossStart, double crossBetween) = wrap ? Distribute(alignContent, crossFree, lines.Count, reverse: false) : (0, 0);
            double crossExtra = 0;

            // Stretch, then place: main axis by justify-content and auto margins, cross axis by align-self.
            int justify = style[CssProperty.JustifyContent].Keyword;
            int crossOffset = 0;
            for (int l = 0; l < lines.Count; l++)
            {
                List<FlexItem> line = lines[l];
                foreach (FlexItem item in line)
                {
                    if (item.AlignSelf is CssKeywords.Stretch or CssKeywords.Normal && CrossSizeAuto(item.Box, row) && !AutoCrossMargins(item.Box, row))
                        LayoutItem(item, row, contentWidth, definiteHeight, crossFromLine: lineCross[l]);
                }
                int free = main - Sum(line, mainGap);
                int autoMargins = 0;
                foreach (FlexItem item in line)
                    autoMargins += (item.AutoMainStart ? 1 : 0) + (item.AutoMainEnd ? 1 : 0);
                (int start, double between) = autoMargins > 0 && free > 0 ? (0, 0) : Distribute(justify, free, line.Count, reverse);
                int perMargin = autoMargins > 0 && free > 0 ? free / autoMargins : 0;
                int position = start;
                double extra = 0;
                int lineOffset = crossStart + crossOffset + Round(crossExtra);
                // Reversed lines are placed from the physical start too, last item first, as Chromium does (it decides which item a rounding favours).
                for (int i = 0; i < line.Count; i++)
                {
                    FlexItem item = line[reverse ? line.Count - 1 - i : i];
                    if (reverse ? item.AutoMainEnd : item.AutoMainStart)
                        position += perMargin;
                    item.MainPosition = position + Round(extra);
                    position += item.OuterTarget + ((reverse ? item.AutoMainStart : item.AutoMainEnd) ? perMargin : 0) + mainGap;
                    extra += between;
                    item.CrossPosition = lineOffset + CrossOffset(item, lineCross[l] - item.OuterCross, row);
                    Place(item, container, row, item.MainPosition);
                }
                crossOffset += lineCross[l] + crossGap;
                crossExtra += crossBetween;
            }
            return row ? containerCross : main;
        }

        /// <summary>
        /// The container's min-content and max-content widths: in a row, the items' contributions side by side (a wrapping
        /// row's min-content is its widest item's); in a column, the widest item's.
        /// </summary>
        public (int Min, int Max) IntrinsicWidths(LayoutBox container)
        {
            ComputedStyle style = container.Style;
            bool row = style[CssProperty.FlexDirection].Keyword is CssKeywords.Row or CssKeywords.RowReverse;
            bool wrap = style[CssProperty.FlexWrap].Keyword != CssKeywords.Nowrap;
            int gap = row ? Gap(style[CssProperty.ColumnGap], -1) : 0;
            int min = 0, max = 0, count = 0;
            foreach (LayoutBox child in container.Children)
            {
                if (engine.Positioned.IsOutOfFlow(child))
                    continue;
                (int childMin, int childMax) = engine.Block.OuterIntrinsicWidths(child);
                count++;
                if (row)
                {
                    min = wrap ? Math.Max(min, childMin) : min + childMin;
                    max += childMax;
                }
                else
                {
                    min = Math.Max(min, childMin);
                    max = Math.Max(max, childMax);
                }
            }
            int gaps = gap * Math.Max(0, count - 1);
            return (wrap ? min : min + gaps, max + gaps);
        }

        private static int Gap(CssValue gap, int basis) => BlockLayout.Resolve(gap, basis) ?? 0;

        private static int Sum(List<FlexItem> line, int gap)
        {
            int sum = 0;
            foreach (FlexItem item in line)
                sum += item.OuterTarget;
            return sum + gap * Math.Max(0, line.Count - 1);
        }

        /// <summary>
        /// justify-content and align-content, items (lines) taken from the physical start: the free space before the first,
        /// truncated to a layout unit, and between each two, kept fractional and rounded per position. That is Chromium's
        /// arithmetic, found by probing: 3 units over 2 gaps go 2 then 1.
        /// </summary>
        private static (int Start, double Between) Distribute(int keyword, int free, int count, bool reverse)
        {
            if (count == 0)
                return (0, 0);
            return keyword switch
            {
                CssKeywords.FlexEnd => (reverse ? 0 : free, 0),
                CssKeywords.End or CssKeywords.Right => (free, 0),
                CssKeywords.Start or CssKeywords.Left => (0, 0),
                CssKeywords.Center => (free / 2, 0),
                CssKeywords.SpaceBetween => free > 0 && count > 1 ? (0, free / (double)(count - 1)) : (0, 0),
                CssKeywords.SpaceAround => free > 0 ? (free / (2 * count), free / (double)count) : (free / 2, 0),
                CssKeywords.SpaceEvenly => free > 0 ? (free / (count + 1), free / (double)(count + 1)) : (free / 2, 0),
                _ => (reverse ? free : 0, 0),
            };
        }

        /// <summary>Where the item's margin box goes in its line's cross size: auto margins take the room first, then align-self.</summary>
        private static int CrossOffset(FlexItem item, int room, bool row)
        {
            ComputedStyle style = item.Box.Style;
            bool autoStart = style[row ? CssProperty.MarginTop : CssProperty.MarginLeft].IsKeyword(CssKeywords.Auto);
            bool autoEnd = style[row ? CssProperty.MarginBottom : CssProperty.MarginRight].IsKeyword(CssKeywords.Auto);
            if ((autoStart || autoEnd) && room > 0)
                return autoStart && autoEnd ? room / 2 : autoStart ? room : 0;
            return item.AlignSelf switch
            {
                CssKeywords.FlexEnd or CssKeywords.End or CssKeywords.SelfEnd => room,
                CssKeywords.Center => room / 2,
                _ => 0,
            };
        }

        /// <summary>To the nearest layout unit, halves away from zero (LayoutUnit::FromFloatRound).</summary>
        private static int Round(double units) => (int)Math.Round(units, MidpointRounding.AwayFromZero);

        private FlexItem Item(LayoutBox box, LayoutBox container, bool row, int contentWidth, int definiteHeight)
        {
            BlockLayout.BoxModel(box, contentWidth);
            ComputedStyle style = box.Style;
            var item = new FlexItem
            {
                Box = box,
                Grow = style[CssProperty.FlexGrow].Number,
                Shrink = style[CssProperty.FlexShrink].Number,
                MainBorderPadding = row ? box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight : box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom,
                CrossBorderPadding = row ? box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom : box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight,
                AutoMainStart = style[row ? CssProperty.MarginLeft : CssProperty.MarginTop].IsKeyword(CssKeywords.Auto),
                AutoMainEnd = style[row ? CssProperty.MarginRight : CssProperty.MarginBottom].IsKeyword(CssKeywords.Auto),
            };
            item.MainEdges = item.MainBorderPadding + (row ? box.MarginLeft + box.MarginRight : box.MarginTop + box.MarginBottom);
            item.CrossEdges = item.CrossBorderPadding + (row ? box.MarginTop + box.MarginBottom : box.MarginLeft + box.MarginRight);
            int alignSelf = style[CssProperty.AlignSelf].Keyword;
            item.AlignSelf = alignSelf == CssKeywords.Auto ? container.Style[CssProperty.AlignItems].Keyword : alignSelf;

            int mainBasis = row ? contentWidth : definiteHeight;
            bool borderBox = BlockLayout.BorderBox(style);
            int? Inner(CssValue value)
            {
                int? size = BlockLayout.Resolve(value, mainBasis);
                return size == null ? null : borderBox ? Math.Max(0, size.Value - item.MainBorderPadding) : size;
            }
            CssValue basis = style[CssProperty.FlexBasis];
            int? baseSize = basis.Kind is CssValueKind.Length or CssValueKind.Percentage ? Inner(basis) : null;
            baseSize ??= basis.IsKeyword(CssKeywords.Auto) ? Inner(style[row ? CssProperty.Width : CssProperty.Height]) : null;
            item.Base = baseSize ?? ContentMainSize(box, row, contentWidth);

            int? specified = Inner(style[row ? CssProperty.Width : CssProperty.Height]);
            int? min = Inner(style[row ? CssProperty.MinWidth : CssProperty.MinHeight]);
            if (min == null)
            {
                // The automatic minimum size (§4.5): the content's min-content size, capped by a specified size, when overflow is visible.
                bool visible = style[row ? CssProperty.OverflowX : CssProperty.OverflowY].Keyword == CssKeywords.Visible;
                int contentMin = visible ? (row ? engine.Block.IntrinsicContentWidths(box).Min : ContentMainSize(box, row, contentWidth)) : 0;
                min = specified != null ? Math.Min(contentMin, specified.Value) : contentMin;
            }
            item.Min = min.Value;
            item.Max = Inner(style[row ? CssProperty.MaxWidth : CssProperty.MaxHeight]) ?? int.MaxValue;
            item.Hypothetical = Math.Clamp(item.Base, item.Min, Math.Max(item.Min, item.Max));
            return item;
        }

        /// <summary>The content's main size: its max-content width in a row; in a column, its height laid out at the container's width.</summary>
        private int ContentMainSize(LayoutBox box, bool row, int contentWidth)
        {
            if (row)
                return engine.Block.IntrinsicContentWidths(box).Max;
            int width = Math.Max(0, contentWidth - box.MarginLeft - box.MarginRight);
            engine.Block.LayoutAt(box, width, -1, contentWidth, -1);
            return box.Height - box.BorderTop - box.PaddingTop - box.PaddingBottom - box.BorderBottom;
        }

        /// <summary>
        /// §9.7: grow or shrink the line's items toward its main size, freezing those that hit their limits, until every item
        /// is frozen. Shrinking is weighted by each item's base size.
        /// </summary>
        private static void ResolveFlexibleLengths(List<FlexItem> line, int mainSize, int gap)
        {
            int hypotheticalSum = gap * Math.Max(0, line.Count - 1);
            foreach (FlexItem item in line)
                hypotheticalSum += item.Hypothetical + item.MainEdges;
            bool growing = hypotheticalSum < mainSize;
            foreach (FlexItem item in line)
            {
                item.Target = item.Hypothetical;
                float factor = growing ? item.Grow : item.Shrink;
                item.Frozen = factor == 0 || (growing && item.Base > item.Hypothetical) || (!growing && item.Base < item.Hypothetical);
            }
            int initialFree = FreeSpace(line, mainSize, gap);
            while (true)
            {
                bool anyUnfrozen = false;
                double factors = 0;
                foreach (FlexItem item in line)
                {
                    if (item.Frozen)
                        continue;
                    anyUnfrozen = true;
                    factors += growing ? item.Grow : item.Shrink;
                }
                if (!anyUnfrozen)
                    break;
                int free = FreeSpace(line, mainSize, gap);
                if (factors < 1 && Math.Abs(initialFree * factors) < Math.Abs(free))
                    free = (int)(initialFree * factors);
                double scaledShrinkSum = 0;
                foreach (FlexItem item in line)
                {
                    if (!item.Frozen && !growing)
                        scaledShrinkSum += (double)item.Shrink * item.Base;
                }
                int totalViolation = 0;
                foreach (FlexItem item in line)
                {
                    if (item.Frozen)
                        continue;
                    double share = growing ? free * (item.Grow / factors)
                        : scaledShrinkSum > 0 ? free * (item.Shrink * item.Base / scaledShrinkSum) : 0;
                    int target = item.Base + Round(share);
                    int clamped = Math.Clamp(target, item.Min, Math.Max(item.Min, item.Max));
                    totalViolation += clamped - target;
                    item.Target = clamped;
                }
                foreach (FlexItem item in line)
                {
                    if (item.Frozen)
                        continue;
                    bool atMin = item.Target == item.Min, atMax = item.Target == item.Max;
                    if (totalViolation == 0 || (totalViolation > 0 && atMin) || (totalViolation < 0 && atMax))
                        item.Frozen = true;
                }
            }
        }

        private static int FreeSpace(List<FlexItem> line, int mainSize, int gap)
        {
            int used = gap * Math.Max(0, line.Count - 1);
            foreach (FlexItem item in line)
                used += (item.Frozen ? item.Target : item.Base) + item.MainEdges;
            return mainSize - used;
        }

        private static bool CrossSizeAuto(LayoutBox box, bool row) => box.Style[row ? CssProperty.Height : CssProperty.Width].IsKeyword(CssKeywords.Auto);

        private static bool AutoCrossMargins(LayoutBox box, bool row)
            => box.Style[row ? CssProperty.MarginTop : CssProperty.MarginLeft].IsKeyword(CssKeywords.Auto)
               || box.Style[row ? CssProperty.MarginBottom : CssProperty.MarginRight].IsKeyword(CssKeywords.Auto);

        /// <summary>Lays the item out at its main size; its cross size from its own height (width), or, stretched, from the line's.</summary>
        private void LayoutItem(FlexItem item, bool row, int contentWidth, int definiteHeight, int crossFromLine)
        {
            LayoutBox box = item.Box;
            int main = item.Target + item.MainBorderPadding;
            int stretched = crossFromLine >= 0 ? crossFromLine - (item.CrossEdges - item.CrossBorderPadding) : -1;
            if (row)
            {
                engine.Block.LayoutAt(box, main, stretched, contentWidth, definiteHeight);
                item.Cross = box.Height;
            }
            else
            {
                int width = stretched >= 0 ? stretched
                    : CrossSizeAuto(box, row) && item.AlignSelf is CssKeywords.Stretch or CssKeywords.Normal ? contentWidth - box.MarginLeft - box.MarginRight
                    : FitContentWidth(box, contentWidth);
                engine.Block.LayoutAt(box, width, main, contentWidth, definiteHeight);
                item.Cross = box.Width;
            }
        }

        /// <summary>A column item's width when not stretched: its own width, or its content's within the container's.</summary>
        private int FitContentWidth(LayoutBox box, int contentWidth)
        {
            int edges = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            int? width = BlockLayout.Resolve(box.Style[CssProperty.Width], contentWidth);
            if (width != null)
                return BlockLayout.BorderBox(box.Style) ? width.Value : width.Value + edges;
            (int min, int max) = engine.Block.IntrinsicContentWidths(box);
            int available = contentWidth - box.MarginLeft - box.MarginRight - edges;
            return Math.Min(Math.Max(min, available), max) + edges;
        }

        private static void Place(FlexItem item, LayoutBox container, bool row, int mainPosition)
        {
            LayoutBox box = item.Box;
            if (row)
            {
                box.X = container.ContentLeft + mainPosition + box.MarginLeft;
                box.Y = container.ContentTop + item.CrossPosition + box.MarginTop;
            }
            else
            {
                box.X = container.ContentLeft + item.CrossPosition + box.MarginLeft;
                box.Y = container.ContentTop + mainPosition + box.MarginTop;
            }
        }
    }
}

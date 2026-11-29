using System;
using OsNet.Ui.Css;

namespace OsNet.Ui.Style
{
    /// <summary>What lengths resolve against: the element's font size, the root's, and the viewport.</summary>
    internal readonly record struct ValueContext(float FontSize, float RootFontSize, float ViewportWidth, float ViewportHeight);

    /// <summary>
    /// Specified values to computed ones (CSS Cascade §4.4 and each property's "computed value" line): lengths to px,
    /// font sizes and weights resolved, currentcolor resolved, border widths snapped; percentages kept for layout.
    /// </summary>
    internal static class ValueComputer
    {
        /// <summary>The absolute-size keywords at a 16 px default, as Chromium's table has them (CSS Fonts §2.5).</summary>
        private static float AbsoluteSize(int keyword) => keyword switch
        {
            CssKeywords.XxSmall => 9,
            CssKeywords.XSmall => 10,
            CssKeywords.Small => 13,
            CssKeywords.Large => 18,
            CssKeywords.XLarge => 24,
            CssKeywords.XxLarge => 32,
            CssKeywords.XxxLarge => 48,
            _ => 16,
        };

        /// <summary>The ratio between neighbouring sizes that smaller and larger step by.</summary>
        private const float SizeStep = 1.2f;

        public static float Pixels(CssValue length, ValueContext context, float emBase) => length.Unit switch
        {
            CssUnit.Em => length.Number * emBase,
            CssUnit.Rem => length.Number * context.RootFontSize,
            CssUnit.Vw => length.Number * context.ViewportWidth / 100,
            CssUnit.Vh => length.Number * context.ViewportHeight / 100,
            _ => length.Number,
        };

        public static float FontSize(CssValue value, float parentFontSize, ValueContext context) => value.Kind switch
        {
            CssValueKind.Length => Pixels(value, context, parentFontSize),       // em on font-size is the parent's
            CssValueKind.Percentage => parentFontSize * value.Number / 100,
            CssValueKind.Keyword when value.Keyword == CssKeywords.Smaller => parentFontSize / SizeStep,
            CssValueKind.Keyword when value.Keyword == CssKeywords.Larger => parentFontSize * SizeStep,
            CssValueKind.Keyword => AbsoluteSize(value.Keyword),
            _ => parentFontSize,
        };

        /// <remarks>currentcolor stays a keyword (CSS Color 4 §6.4: it computes to itself), resolved against color where it is used.</remarks>
        public static CssValue Compute(CssProperty property, CssValue value, ValueContext context, ComputedStyle parent)
        {
            switch (value.Kind)
            {
                case CssValueKind.Length:
                    value = CssValue.Length(Pixels(value, context, context.FontSize), CssUnit.Px);
                    break;
                case CssValueKind.LinearGradient:
                    return CssValue.Gradient(Gradient((LinearGradient)value.Data, context));
                case CssValueKind.Transform:
                case CssValueKind.List when property == CssProperty.TransformOrigin:
                    return Absolute(value, context);
            }
            switch (property)
            {
                case CssProperty.FontWeight:
                    return CssValue.FromNumber(Weight(value, parent?[CssProperty.FontWeight].Number ?? 400));
                case CssProperty.LineHeight when value.Kind == CssValueKind.Percentage:
                    return CssValue.Length(context.FontSize * value.Number / 100, CssUnit.Px);
                case CssProperty.BorderTopWidth or CssProperty.BorderRightWidth or CssProperty.BorderBottomWidth or CssProperty.BorderLeftWidth or CssProperty.OutlineWidth:
                    return CssValue.Length(BorderWidth(value), CssUnit.Px);
            }
            return value;
        }

        /// <summary>
        /// A transform's or an origin's lengths in px (a method of its own: lambdas capturing the context would allocate on
        /// every Compute call, an animation frame's included).
        /// </summary>
        private static CssValue Absolute(CssValue value, ValueContext context)
        {
            if (value.Kind == CssValueKind.Transform)
                return CssValue.Transform(new TransformList(Array.ConvertAll(((TransformList)value.Data).Functions,
                    f => f with { Arguments = Array.ConvertAll(f.Arguments, a => Length(a, context)) })));
            return CssValue.List(new ValueList(Array.ConvertAll(((ValueList)value.Data).Items, a => Length(a, context))));
        }

        private static CssValue Length(CssValue value, ValueContext context)
            => value.Kind == CssValueKind.Length ? CssValue.Length(Pixels(value, context, context.FontSize), CssUnit.Px) : value;

        /// <summary>bolder and lighter step from the parent's weight (CSS Fonts §2.2's table).</summary>
        private static float Weight(CssValue value, float parent)
        {
            if (value.Kind == CssValueKind.Number)
                return value.Number;
            return value.Keyword switch
            {
                CssKeywords.Bold => 700,
                CssKeywords.Bolder => parent < 350 ? 400 : parent < 550 ? 700 : 900,
                CssKeywords.Lighter => parent < 100 ? parent : parent < 550 ? 100 : parent < 750 ? 400 : 700,
                _ => 400,
            };
        }

        /// <summary>thin, medium, thick as 1, 3, 5 px; a width between 0 and 1 px is 1, a larger one floored to whole pixels (CSS Values 4 §6.1).</summary>
        private static float BorderWidth(CssValue value)
        {
            float width = value.Kind == CssValueKind.Keyword ? value.Keyword == CssKeywords.Thin ? 1 : value.Keyword == CssKeywords.Thick ? 5 : 3 : value.Number;
            return width <= 0 ? 0 : width < 1 ? 1 : MathF.Floor(width);
        }

        private static LinearGradient Gradient(LinearGradient gradient, ValueContext context)
        {
            var stops = new ColorStop[gradient.Stops.Length];
            for (int i = 0; i < stops.Length; i++)
            {
                ColorStop stop = gradient.Stops[i];
                CssValue position = stop.Position.Kind == CssValueKind.Length ? CssValue.Length(Pixels(stop.Position, context, context.FontSize), CssUnit.Px) : stop.Position;
                stops[i] = new ColorStop(stop.Color, position);
            }
            return gradient with { Stops = stops };
        }

        /// <summary>The adjustments that look at several properties at once, in the groups <paramref name="groups"/> says were computed.</summary>
        public static void Adjust(CssValue[] computed, ComputedStyle parent, bool isRoot, int groups)
        {
            if ((groups & 1 << (int)CssGroup.Border) != 0)
            {
                // A border whose style is none or hidden has no width (CSS Backgrounds §3.3).
                ZeroWidth(computed, CssProperty.BorderTopStyle, CssProperty.BorderTopWidth);
                ZeroWidth(computed, CssProperty.BorderRightStyle, CssProperty.BorderRightWidth);
                ZeroWidth(computed, CssProperty.BorderBottomStyle, CssProperty.BorderBottomWidth);
                ZeroWidth(computed, CssProperty.BorderLeftStyle, CssProperty.BorderLeftWidth);
            }
            if ((groups & 1 << (int)CssGroup.Box) == 0)
                return;

            // visible and clip pair only with each other: beside anything else, visible becomes auto and clip hidden (CSS Overflow §3.1).
            CssValue x = computed[(int)CssProperty.OverflowX], y = computed[(int)CssProperty.OverflowY];
            if (Plain(x) != Plain(y))
            {
                computed[(int)CssProperty.OverflowX] = Paired(x);
                computed[(int)CssProperty.OverflowY] = Paired(y);
            }

            // Blockification (CSS Display §2.7): the root, absolutely positioned boxes, and flex items.
            int position = computed[(int)CssProperty.Position].Keyword;
            int parentDisplay = parent?[CssProperty.Display].Keyword ?? AtomTable.None;
            if (isRoot || position is CssKeywords.Absolute or CssKeywords.Fixed || parentDisplay is CssKeywords.Flex or CssKeywords.InlineFlex)
            {
                int display = computed[(int)CssProperty.Display].Keyword;
                int blockified = display switch
                {
                    CssKeywords.Inline or CssKeywords.InlineBlock => CssKeywords.Block,
                    CssKeywords.InlineFlex => CssKeywords.Flex,
                    _ => display,
                };
                computed[(int)CssProperty.Display] = CssValue.FromKeyword(blockified);
            }
        }

        private static bool Plain(CssValue overflow) => overflow.Keyword is CssKeywords.Visible or CssKeywords.Clip;

        private static CssValue Paired(CssValue overflow) => overflow.Keyword switch
        {
            CssKeywords.Visible => CssValue.FromKeyword(CssKeywords.Auto),
            CssKeywords.Clip => CssValue.FromKeyword(CssKeywords.Hidden),
            _ => overflow,
        };

        private static void ZeroWidth(CssValue[] computed, CssProperty style, CssProperty width)
        {
            if (computed[(int)style].Keyword is CssKeywords.None or CssKeywords.Hidden)
                computed[(int)width] = CssValue.Length(0, CssUnit.Px);
        }
    }
}

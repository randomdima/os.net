using System;
using System.Collections.Generic;
using OsNet.Ui.Dom;
using OsNet.Ui.Style;

namespace OsNet.Ui.Layout
{
    /// <summary>
    /// Layout's units (UI-Engine-Plan.md §4.7): ints of 1/64 px, Chromium's LayoutUnit, so geometry compares exactly with
    /// the references. A float becomes one by truncation toward zero, as LayoutUnit(float) does.
    /// </summary>
    public static class LayoutUnits
    {
        public const int PerPixel = 64;

        public static int FromPixels(float pixels) => (int)(pixels * PerPixel);

        public static float ToPixels(int units) => units / (float)PerPixel;
    }

    public enum BoxKind : byte
    {
        /// <summary>A block container whose children are blocks.</summary>
        Block,

        /// <summary>A block container that holds inline content (lines).</summary>
        InlineContainer,

        Inline,
        InlineBlock,
        Text,
    }

    /// <summary>Margins that adjoin and collapse into one (CSS 2.1 §8.3.1): the largest positive and the most negative.</summary>
    public readonly record struct CollapsedMargin(int Positive, int Negative)
    {
        public int Value => Positive + Negative;

        public CollapsedMargin With(int margin) => margin >= 0 ? this with { Positive = Math.Max(Positive, margin) } : this with { Negative = Math.Min(Negative, margin) };

        public CollapsedMargin With(CollapsedMargin other) => new CollapsedMargin(Math.Max(Positive, other.Positive), Math.Min(Negative, other.Negative));
    }

    /// <summary>
    /// A box of the box tree (UI-Engine-Plan.md §4.7): what an element (or anonymous content) generates, and its used
    /// values once laid out, in layout units. Positions are of the border box, relative to the parent box's border box.
    /// </summary>
    public sealed class LayoutBox
    {
        internal LayoutBox(BoxKind kind, Element element, ComputedStyle style, TextNode text = null)
        {
            Kind = kind;
            Element = element;
            Style = style;
            Text = text;
        }

        public BoxKind Kind { get; internal set; }

        /// <summary>The element that generated the box; null for an anonymous box or a text run.</summary>
        public Element Element { get; }
        public ComputedStyle Style { get; internal set; }
        public TextNode Text { get; }
        public LayoutBox Parent { get; internal set; }
        public List<LayoutBox> Children { get; } = new List<LayoutBox>();

        public int X { get; internal set; }
        public int Y { get; internal set; }
        public int Width { get; internal set; }
        public int Height { get; internal set; }

        public int MarginTop { get; internal set; }
        public int MarginRight { get; internal set; }
        public int MarginBottom { get; internal set; }
        public int MarginLeft { get; internal set; }
        public int BorderTop { get; internal set; }
        public int BorderRight { get; internal set; }
        public int BorderBottom { get; internal set; }
        public int BorderLeft { get; internal set; }
        public int PaddingTop { get; internal set; }
        public int PaddingRight { get; internal set; }
        public int PaddingBottom { get; internal set; }
        public int PaddingLeft { get; internal set; }

        /// <summary>The box's top and bottom margins with those of its children that adjoin them.</summary>
        internal CollapsedMargin CollapsedTop;
        internal CollapsedMargin CollapsedBottom;

        /// <summary>The baseline of the box's last line box, from its border-box top; -1 when it has none (CSS 2.1 §10.8.1: an inline-block then sits on its bottom margin edge).</summary>
        internal int LastBaseline = -1;

        /// <summary>An inline-block (or other atomic box) whose children are inline content: laid out as lines.</summary>
        internal bool InlineContent;

        /// <summary>Where an out-of-flow box would have been in flow, relative to its parent box (CSS 2.1 §10.3.7's static position).</summary>
        internal int StaticX, StaticY;

        /// <summary>No border, padding, height or content: its top and bottom margins adjoin and collapse through it.</summary>
        internal bool CollapsesThrough;

        /// <summary>A text run's fragments, or an inline box's pieces, one per line it is on, relative to its container's border box.</summary>
        internal List<TextFragment> Fragments => _fragments ??= new List<TextFragment>();
        internal List<LayoutRect> Pieces => _pieces ??= new List<LayoutRect>();
        private List<TextFragment> _fragments;
        private List<LayoutRect> _pieces;

        /// <summary>
        /// A replaced element (<c>img</c>): no children; sized by its image's intrinsic size (0 when it has none), its
        /// <c>width</c> and <c>height</c> attributes as hints under CSS, and the image's ratio (CSS 2.1 §10.3.2, §10.6.2).
        /// </summary>
        internal bool Replaced;

        /// <summary>A form control's box (Interaction-Plan.md U3.4): sized by its attributes where its width or height is auto.</summary>
        internal Dom.ControlKind Control;

        /// <summary>A text box holding a control's placeholder, painted in the placeholder's colour.</summary>
        internal bool Placeholder;

        /// <summary>
        /// The white-space keyword layout uses: a text field's internal text is <c>pre</c> whatever the field's computed
        /// <c>white-space</c> (Chromium's inner editor), else the style's.
        /// </summary>
        internal int WhiteSpace => WhiteSpaceOverride != 0 ? WhiteSpaceOverride : Style.WhiteSpace.Keyword;

        internal int WhiteSpaceOverride;
        internal int ImageId = -1;
        internal int IntrinsicWidth, IntrinsicHeight;
        internal int HintWidth = -1, HintHeight = -1;

        /// <summary>The painter's classification of the box, set at the start of each paint (Paint.Painter's flags).</summary>
        internal byte PaintFlags;

        /// <summary>The offset relative positioning adds to where flow put the box.</summary>
        internal int RelativeX, RelativeY;

        public int ContentLeft => BorderLeft + PaddingLeft;
        public int ContentTop => BorderTop + PaddingTop;
        public int ContentWidth => Width - BorderLeft - PaddingLeft - PaddingRight - BorderRight;
        public int ContentHeight => Height - BorderTop - PaddingTop - PaddingBottom - BorderBottom;

        public override string ToString() => $"{Kind} {Element?.Document.Atoms.Name(Element.Tag) ?? "(anonymous)"} {LayoutUnits.ToPixels(X)},{LayoutUnits.ToPixels(Y)} {LayoutUnits.ToPixels(Width)}x{LayoutUnits.ToPixels(Height)}";
    }
}

using System;

namespace OsNet.Ui.Css
{
    public enum CssValueKind : byte
    {
        None,
        Keyword,
        Length,
        Percentage,
        Number,
        Color,
        LinearGradient,
        FontFamilies,

        /// <summary>The value contains var(): kept as text, parsed after substitution at computed-value time (§4.4).</summary>
        Unresolved,

        /// <summary>The CSS-wide keywords; a shorthand also sets the longhands it leaves out to <see cref="Initial"/>.</summary>
        Initial,
        Inherit,
        Unset,

        /// <summary>A time (Interaction-Plan.md U3.6): <see cref="CssValue.Number"/> in seconds.</summary>
        Time,

        /// <summary>A timing function written as a function: a <see cref="TimingFunction"/> in <see cref="CssValue.Data"/>.</summary>
        Timing,

        /// <summary>A comma-separated list (the transition and animation longhands): a <see cref="ValueList"/> in <see cref="CssValue.Data"/>.</summary>
        List,

        /// <summary>A transform (Interaction-Plan.md §4.8): a <see cref="TransformList"/> in <see cref="CssValue.Data"/>.</summary>
        Transform,
    }

    /// <summary>The 2D transform functions of the subset (CSS Transforms 1 §12).</summary>
    public enum TransformKind : byte
    {
        Translate,
        TranslateX,
        TranslateY,
        Scale,
        ScaleX,
        ScaleY,
        Rotate,
        Matrix,
    }

    /// <summary>
    /// One transform function and its arguments: lengths or percentages for translations (percentages of the border box),
    /// numbers for scales and matrices, and an angle for a rotation as a number of degrees.
    /// </summary>
    public sealed record TransformFunction(TransformKind Kind, CssValue[] Arguments)
    {
        public bool Equals(TransformFunction other) => other != null && Kind == other.Kind && Arguments.AsSpan().SequenceEqual(other.Arguments);

        public override int GetHashCode() => (int)Kind;
    }

    /// <summary>A transform's functions, applied left to right as written (the leftmost outermost).</summary>
    public sealed class TransformList(TransformFunction[] functions) : IEquatable<TransformList>
    {
        public TransformFunction[] Functions { get; } = functions;

        public bool Equals(TransformList other) => other != null && Functions.AsSpan().SequenceEqual(other.Functions);

        public override bool Equals(object obj) => obj is TransformList other && Equals(other);

        public override int GetHashCode() => Functions.Length;
    }

    /// <summary><c>cubic-bezier(x1, y1, x2, y2)</c>, or <c>steps(count, position)</c> with the position a keyword atom (CSS Easing 1).</summary>
    public sealed record TimingFunction(bool Steps, float X1, float Y1, float X2, float Y2, int Count, int Position);

    /// <summary>A list value's items, compared item by item so that equal lists share computed groups.</summary>
    public sealed class ValueList(CssValue[] items) : IEquatable<ValueList>
    {
        public CssValue[] Items { get; } = items;

        public bool Equals(ValueList other) => other != null && Items.AsSpan().SequenceEqual(other.Items);

        public override bool Equals(object obj) => obj is ValueList other && Equals(other);

        public override int GetHashCode() => Items.Length;
    }

    /// <summary>The length units of U1's subset (UI-Plan.md §4.5); percentages are their own kind.</summary>
    public enum CssUnit : byte
    {
        Px,
        Em,
        Rem,
        Vw,
        Vh,
    }

    /// <summary>
    /// A declared value, typed when parsed so the cascade does no parsing (UI-Engine-Plan.md §4.4): a keyword atom, a
    /// length with its unit, a percentage or number, a colour, or a gradient, font list or unresolved text in <see cref="Data"/>.
    /// </summary>
    public readonly struct CssValue : IEquatable<CssValue>
    {
        private CssValue(CssValueKind kind, float number = 0, CssUnit unit = CssUnit.Px, int keyword = AtomTable.None, uint rgba = 0, object data = null)
        {
            Kind = kind;
            Number = number;
            Unit = unit;
            Keyword = keyword;
            Rgba = rgba;
            Data = data;
        }

        public CssValueKind Kind { get; }

        /// <summary>A length's, percentage's (as written: 50 for 50%) or number's value.</summary>
        public float Number { get; }

        public CssUnit Unit { get; }
        public int Keyword { get; }

        /// <summary>A colour as 0xRRGGBBAA, not premultiplied.</summary>
        public uint Rgba { get; }

        public object Data { get; }

        public static readonly CssValue Initial = new CssValue(CssValueKind.Initial);
        public static readonly CssValue Inherit = new CssValue(CssValueKind.Inherit);
        public static readonly CssValue Unset = new CssValue(CssValueKind.Unset);

        public static CssValue FromKeyword(int atom) => new CssValue(CssValueKind.Keyword, keyword: atom);
        public static CssValue Length(float value, CssUnit unit) => new CssValue(CssValueKind.Length, value, unit);
        public static CssValue Percentage(float value) => new CssValue(CssValueKind.Percentage, value);
        public static CssValue FromNumber(float value) => new CssValue(CssValueKind.Number, value);
        public static CssValue Color(uint rgba) => new CssValue(CssValueKind.Color, rgba: rgba);
        public static CssValue Gradient(LinearGradient gradient) => new CssValue(CssValueKind.LinearGradient, data: gradient);
        public static CssValue Families(FontFamily[] families) => new CssValue(CssValueKind.FontFamilies, data: families);
        public static CssValue Pending(UnresolvedValue value) => new CssValue(CssValueKind.Unresolved, data: value);
        public static CssValue Seconds(float seconds) => new CssValue(CssValueKind.Time, seconds);
        public static CssValue Timing(TimingFunction function) => new CssValue(CssValueKind.Timing, data: function);
        public static CssValue List(ValueList list) => new CssValue(CssValueKind.List, data: list);
        public static CssValue Transform(TransformList transform) => new CssValue(CssValueKind.Transform, data: transform);

        public bool IsKeyword(int atom) => Kind == CssValueKind.Keyword && Keyword == atom;

        /// <summary>Equal values, a font list compared family by family (equal values share groups, §4.5).</summary>
        public bool Equals(CssValue other) => Kind == other.Kind && Number.Equals(other.Number) && Unit == other.Unit && Keyword == other.Keyword
                                              && Rgba == other.Rgba
                                              && (Data is FontFamily[] families && other.Data is FontFamily[] others ? families.AsSpan().SequenceEqual(others) : Equals(Data, other.Data));

        public override bool Equals(object obj) => obj is CssValue other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Kind, Number, Unit, Keyword, Rgba, Data is FontFamily[] families ? families.Length : Data);

        public override string ToString() => Kind switch
        {
            CssValueKind.Length => $"{Number}{Unit.ToString().ToLowerInvariant()}",
            CssValueKind.Percentage => $"{Number}%",
            CssValueKind.Number => Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CssValueKind.Color => $"#{Rgba:x8}",
            CssValueKind.Keyword => $"keyword {Keyword}",
            _ => Data?.ToString() ?? Kind.ToString().ToLowerInvariant(),
        };
    }

    /// <summary>A family name, or a generic family (serif, sans-serif, monospace, …) as its keyword atom.</summary>
    public readonly record struct FontFamily(string Name, int Generic = AtomTable.None)
    {
        public bool IsGeneric => Generic != AtomTable.None;
    }

    /// <summary>A colour stop: a colour (or currentcolor) and an optional position (a length or percentage; None when left out).</summary>
    public readonly record struct ColorStop(CssValue Color, CssValue Position);

    /// <summary>
    /// linear-gradient(): an angle in degrees (CSS's: 0 points up, clockwise; "to bottom", the default, is 180), or a
    /// corner, whose angle depends on the box and is found at paint time.
    /// </summary>
    public sealed record LinearGradient(float AngleDegrees, GradientCorner Corner, ColorStop[] Stops)
    {
        public bool Equals(LinearGradient other) => other != null && AngleDegrees.Equals(other.AngleDegrees) && Corner == other.Corner && Stops.AsSpan().SequenceEqual(other.Stops);

        public override int GetHashCode() => HashCode.Combine(AngleDegrees, Corner, Stops.Length);

        public override string ToString() => $"linear-gradient({(Corner != GradientCorner.None ? Corner : AngleDegrees + "deg")}, {Stops.Length} stops)";
    }

    public enum GradientCorner : byte
    {
        None,
        TopLeft,
        TopRight,
        BottomRight,
        BottomLeft,
    }

    /// <summary>
    /// A value that contains var(): its text, substituted and parsed at computed-value time. Set through a shorthand, it
    /// is the shorthand's whole value, and <see cref="Shorthand"/> says which (each longhand takes its part once substituted).
    /// </summary>
    public sealed record UnresolvedValue(string Text, int Shorthand = -1)
    {
        public override string ToString() => Text;
    }
}

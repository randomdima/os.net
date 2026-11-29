using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OsNet.Ui.Css
{
    /// <summary>
    /// A computed value in 8 bytes (UI-Engine-Plan.md U1.10): a number (a colour's RGBA bits for a colour), a keyword
    /// atom, the kind and the unit. Computed-style groups store these, so reading one is a load and comparing groups is a
    /// memory compare; the rare value with an object (a font list, a gradient) keeps it beside the group.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct CompactValue : IEquatable<CompactValue>
    {
        private const ushort NoKeyword = ushort.MaxValue;

        private readonly float _number;
        private readonly ushort _keyword;

        public CompactValue(CssValue value)
        {
            Kind = value.Kind;
            Unit = value.Unit;
            _keyword = value.Keyword == AtomTable.None ? NoKeyword : (ushort)value.Keyword;
            _number = value.Kind == CssValueKind.Color ? BitConverter.UInt32BitsToSingle(value.Rgba) : value.Number;
        }

        public CssValueKind Kind { get; }
        public CssUnit Unit { get; }

        public float Number => Kind == CssValueKind.Color ? 0 : _number;
        public int Keyword => _keyword == NoKeyword ? AtomTable.None : _keyword;
        public uint Rgba => Kind == CssValueKind.Color ? BitConverter.SingleToUInt32Bits(_number) : 0;

        public bool IsKeyword(int atom) => Kind == CssValueKind.Keyword && _keyword == atom;

        /// <summary>The value as a <see cref="CssValue"/>, with <paramref name="data"/> (its object, if it has one).</summary>
        public CssValue ToCssValue(object data) => Kind switch
        {
            CssValueKind.Keyword => CssValue.FromKeyword(Keyword),
            CssValueKind.Length => CssValue.Length(_number, Unit),
            CssValueKind.Percentage => CssValue.Percentage(_number),
            CssValueKind.Number => CssValue.FromNumber(_number),
            CssValueKind.Color => CssValue.Color(Rgba),
            CssValueKind.LinearGradient => CssValue.Gradient((LinearGradient)data),
            CssValueKind.FontFamilies => CssValue.Families((FontFamily[])data),
            CssValueKind.Initial => CssValue.Initial,
            CssValueKind.Inherit => CssValue.Inherit,
            CssValueKind.Unset => CssValue.Unset,
            CssValueKind.Unresolved => CssValue.Pending((UnresolvedValue)data),
            CssValueKind.Time => CssValue.Seconds(_number),
            CssValueKind.Timing => CssValue.Timing((TimingFunction)data),
            CssValueKind.List => CssValue.List((ValueList)data),
            CssValueKind.Transform => CssValue.Transform((TransformList)data),
            _ => default,
        };

        /// <summary>Bit for bit: what the groups' memory compare does.</summary>
        public bool Equals(CompactValue other) => Unsafe.As<CompactValue, ulong>(ref Unsafe.AsRef(in this)) == Unsafe.As<CompactValue, ulong>(ref Unsafe.AsRef(in other));

        public override bool Equals(object obj) => obj is CompactValue other && Equals(other);

        public override int GetHashCode() => Unsafe.As<CompactValue, ulong>(ref Unsafe.AsRef(in this)).GetHashCode();
    }
}

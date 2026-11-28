using System;

namespace OsNet.Ui.Css
{
    /// <summary>The property registry (UI-Engine-Plan.md §4.4), generated from properties.txt into Properties.g.cs.</summary>
    public static partial class CssProperties
    {
        public static string Name(CssProperty property) => LonghandNames[(int)property];
        public static bool IsInherited(CssProperty property) => InheritedFlags[(int)property];
        public static CssGroup Group(CssProperty property) => Groups[(int)property];
        public static CssGrammar Grammar(CssProperty property) => Grammars[(int)property];

        /// <summary>The initial value as CSS text, parsed by the property's own grammar.</summary>
        public static string InitialText(CssProperty property) => InitialTexts[(int)property];

        /// <summary>The keywords a keyword property takes; null for the other grammars.</summary>
        public static int[] Keywords(CssProperty property) => KeywordLists[(int)property];

        public static string ShorthandName(int shorthand) => ShorthandNames[shorthand];
        public static ReadOnlySpan<CssProperty> Longhands(int shorthand) => LonghandLists[shorthand];
        public static CssExpansion Expansion(int shorthand) => Expansions[shorthand];
    }

    /// <summary>CSS Color 4's named colours (generated: NamedColors.g.cs).</summary>
    internal static partial class NamedColors
    {
        /// <summary>The colour named <paramref name="name"/> (any ASCII case) as 0xRRGGBB.</summary>
        public static bool Find(ReadOnlySpan<char> name, out uint rgb)
        {
            Span<char> lower = stackalloc char[Math.Min(name.Length, 32)];
            if (name.Length > lower.Length)
            {
                rgb = 0;
                return false;
            }
            for (int i = 0; i < name.Length; i++)
                lower[i] = char.IsAsciiLetterUpper(name[i]) ? (char)(name[i] | 0x20) : name[i];
            int low = 0, high = Names.Length - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                int order = Names[middle].AsSpan().SequenceCompareTo(lower);
                if (order == 0)
                {
                    rgb = Values[middle];
                    return true;
                }
                if (order < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            rgb = 0;
            return false;
        }
    }
}

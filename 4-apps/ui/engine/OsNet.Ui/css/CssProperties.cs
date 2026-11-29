using System;

namespace OsNet.Ui.Css
{
    /// <summary>The property registry (UI-Engine-Plan.md §4.4), generated from properties.txt into Properties.g.cs.</summary>
    public static partial class CssProperties
    {
        public static string Name(CssProperty property) => LonghandNames[(int)property];
        public static bool IsInherited(CssProperty property) => InheritedFlags[(int)property];
        public static CssGroup Group(CssProperty property) => Groups[(int)property];

        /// <summary>The property's index among its group's values.</summary>
        public static int Slot(CssProperty property) => Slots[(int)property];

        public static int GroupSize(CssGroup group) => GroupSizes[(int)group];

        public static int GroupCount => GroupSizes.Length;

        /// <summary>A change of the property needs only a repaint, never layout (Interaction-Plan.md §3.1).</summary>
        public static bool IsPaintOnly(CssProperty property) => (PaintOnlySlots[(int)Group(property)] >> Slot(property) & 1) != 0;

        /// <summary>A bit per slot of <paramref name="group"/>: set where <see cref="IsPaintOnly"/> is.</summary>
        internal static ulong PaintOnlyMask(CssGroup group) => PaintOnlySlots[(int)group];

        /// <summary>The properties of <paramref name="group"/>, in slot order.</summary>
        public static ReadOnlySpan<CssProperty> PropertiesOf(CssGroup group) => GroupMembers.Table[(int)group];

        /// <summary>Built on first use, after the generated tables it reads: field initialisers of a partial class run in no set order across its files.</summary>
        private static class GroupMembers
        {
            public static readonly CssProperty[][] Table = BuildMembers();
        }

        private static CssProperty[][] BuildMembers()
        {
            var members = new CssProperty[GroupSizes.Length][];
            for (int g = 0; g < members.Length; g++)
                members[g] = new CssProperty[GroupSizes[g]];
            for (int p = 0; p < Count; p++)
                members[(int)Groups[p]][Slots[p]] = (CssProperty)p;
            return members;
        }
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

using System;
using System.Collections.Generic;
using static OsNet.Ui.Text.LineBreakClass;

namespace OsNet.Ui.Text
{
    /// <summary>A place a line may end: before the UTF-16 index <see cref="Position"/>; mandatory after a line break character.</summary>
    public readonly record struct BreakOpportunity(int Position, bool Mandatory);

    /// <summary>The line-break data of one code point (generated: LineBreakData.g.cs).</summary>
    internal static partial class LineBreakData
    {
        public const int EastAsian = 1 << 6, InitialQuote = 1 << 7, FinalQuote = 1 << 8, PictographicUnassigned = 1 << 9, Mark = 1 << 10;

        /// <summary>Below this, a direct table: Latin, Greek, Cyrillic and the common punctuation and symbols.</summary>
        private const int DirectLimit = 0x3000;

        private static readonly ushort[] s_direct = Direct();

        private static ushort[] Direct()
        {
            var direct = new ushort[DirectLimit];
            for (int i = 0; i < direct.Length; i++)
                direct[i] = (ushort)Search(i);
            return direct;
        }

        public static int Of(int codePoint) => (uint)codePoint < DirectLimit ? s_direct[codePoint] : Search(codePoint);

        /// <summary>The last range starting at or before <paramref name="codePoint"/>; written out, as Array.BinarySearch's comparer is not devirtualised under os.net's JIT.</summary>
        private static int Search(int codePoint)
        {
            int[] starts = Starts;
            int low = 0, high = starts.Length - 1;
            while (low < high)
            {
                int middle = (low + high + 1) >>> 1;
                if (starts[middle] <= codePoint)
                    low = middle;
                else
                    high = middle - 1;
            }
            return Values[low];
        }
    }

    /// <summary>
    /// Line-break opportunities by Unicode's line breaking algorithm, UAX #14 (UI-Engine-Plan.md §4.6), its rules LB1 to
    /// LB31 in order, with the data of 4-apps/ui/engine/tools/gen-unicode.py. Checked against ICU, which Chromium breaks lines with.
    /// </summary>
    /// <remarks>
    /// Without tailoring, and without dictionaries: South East Asian scripts (class SA) break only where the rules allow,
    /// not between words, until a dictionary comes with complex scripts.
    /// </remarks>
    public static class LineBreaker
    {
        private const int DottedCircle = 0x25CC;

        /// <summary>The opportunities in <paramref name="text"/>, in order; the start and end of the text are not among them.</summary>
        public static void FindBreaks(ReadOnlySpan<char> text, List<BreakOpportunity> breaks)
        {
            breaks.Clear();
            int count = 0;
            Span<int> buffer = text.Length <= 256 ? stackalloc int[text.Length * 4] : new int[text.Length * 4];
            Span<int> starts = buffer[..text.Length], codes = buffer[text.Length..(text.Length * 2)];
            Span<int> data = buffer[(text.Length * 2)..(text.Length * 3)], effective = buffer[(text.Length * 3)..];
            for (int i = 0; i < text.Length;)
            {
                starts[count] = i;
                int code = text[i++];
                if (char.IsHighSurrogate((char)code) && i < text.Length && char.IsLowSurrogate(text[i]))
                    code = char.ConvertToUtf32((char)code, text[i++]);
                codes[count] = code;
                data[count] = LineBreakData.Of(code);
                count++;
            }
            var context = new Context(codes[..count], data[..count], effective[..count]);
            for (int i = 1; i < count; i++)
            {
                Decision decision = context.Decide(i);
                if (decision != Decision.Keep)
                    breaks.Add(new BreakOpportunity(starts[i], decision == Decision.Mandatory));
            }
        }

        private enum Decision : byte
        {
            Keep,
            Allow,
            Mandatory,
        }

        private readonly ref struct Context
        {
            private readonly Span<int> _codes;
            private readonly Span<int> _data;
            private readonly Span<int> _effective;           // the class after LB1, LB9 and LB10; -1 marks a mark absorbed by LB9

            public Context(Span<int> codes, Span<int> data, Span<int> effective)
            {
                _codes = codes;
                _data = data;
                _effective = effective;
                for (int i = 0; i < codes.Length; i++)
                {
                    LineBreakClass resolved = Resolve(data[i]);
                    if (resolved is CM or ZWJ)
                    {
                        // LB9: a mark after anything but a line end, a space or ZW takes its base's class; LB10: else it is AL.
                        int previous = i > 0 ? BaseIndex(i - 1) : -1;
                        if (previous >= 0 && (LineBreakClass)effective[previous] is not (BK or CR or LF or NL or SP or ZW))
                        {
                            effective[i] = -1;
                            continue;
                        }
                        resolved = AL;
                    }
                    effective[i] = (int)resolved;
                }
            }

            /// <summary>LB1: ambiguous, surrogate and unknown are AL; SA is CM when a mark, else AL; CJ is NS.</summary>
            private static LineBreakClass Resolve(int data)
            {
                var raw = (LineBreakClass)(data & 63);
                return raw switch
                {
                    AI or SG or XX => AL,
                    SA => (data & LineBreakData.Mark) != 0 ? CM : AL,
                    CJ => NS,
                    _ => raw,
                };
            }

            private int BaseIndex(int i)
            {
                while (i > 0 && _effective[i] < 0)
                    i--;
                return i;
            }

            private LineBreakClass Raw(int i) => Resolve(_data[i]);

            /// <summary>The class at <paramref name="i"/> as LB9 sees it: an absorbed mark is its base.</summary>
            private LineBreakClass At(int i) => (LineBreakClass)_effective[BaseIndex(i)];

            private bool Flag(int i, int flag) => (_data[i] & flag) != 0;

            /// <summary>The index of the last character before <paramref name="i"/> that is not a space (nor a mark on one), or -1.</summary>
            private int BeforeSpaces(int i)
            {
                int j = i - 1;
                while (j >= 0 && At(j) == SP)
                    j = BaseIndex(j) - 1;
                return j < 0 ? -1 : BaseIndex(j);
            }

            /// <summary>The previous character's index, counting a base and its absorbed marks as one.</summary>
            private int Previous(int i) => i <= 0 ? -1 : BaseIndex(i - 1);

            private int Next(int i)
            {
                int j = i + 1;
                while (j < _effective.Length && _effective[j] < 0)
                    j++;
                return j;
            }

            private bool EastAsian(int i) => i >= 0 && i < _data.Length && Flag(BaseIndex(i), LineBreakData.EastAsian);

            public Decision Decide(int i)
            {
                LineBreakClass before = Raw(i - 1), after = Raw(i);
                // LB4, LB5: after a line break character, the line must end; CR LF stays together.
                if (before == BK)
                    return Decision.Mandatory;
                if (before == CR && after == LF)
                    return Decision.Keep;
                if (before is CR or LF or NL)
                    return Decision.Mandatory;
                // LB6, LB7
                if (after is BK or CR or LF or NL or SP or ZW)
                    return Decision.Keep;
                // LB8: ZW SP* ÷
                int beforeSpaces = BeforeSpaces(i);
                if (beforeSpaces >= 0 && Raw(beforeSpaces) == ZW)
                    return Decision.Allow;
                // LB8a, LB9: nothing breaks after ZWJ or before an absorbed mark.
                if (before == ZWJ || _effective[i] < 0)
                    return Decision.Keep;

                int p = Previous(i);
                LineBreakClass a = At(p), b = At(i);
                int n = Next(i);
                LineBreakClass c = n < _effective.Length ? At(n) : (LineBreakClass)255;
                bool endAfter = n >= _effective.Length;

                // LB11, LB12, LB12a
                if (a == WJ || b == WJ || a == GL)
                    return Decision.Keep;
                if (b == GL && a is not (SP or BA or HY or HH))
                    return Decision.Keep;
                // LB13
                if (b is CL or CP or EX or SY)
                    return Decision.Keep;
                // LB14: OP SP* ×
                LineBreakClass beforeSpacesClass = beforeSpaces >= 0 ? At(beforeSpaces) : (LineBreakClass)255;
                if (beforeSpacesClass == OP)
                    return Decision.Keep;
                // LB15a: an opening quote (Pi) after a start, line end, opener, quote, glue, space or ZW keeps what follows its spaces.
                if (beforeSpaces >= 0 && beforeSpacesClass == QU && Flag(beforeSpaces, LineBreakData.InitialQuote))
                {
                    int q = Previous(beforeSpaces);
                    if (q < 0 || At(q) is BK or CR or LF or NL or OP or QU or GL or SP or ZW)
                        return Decision.Keep;
                }
                // LB15b: × a closing quote (Pf) followed by space, glue, closer, punctuation, a line end or the end.
                if (b == QU && Flag(i, LineBreakData.FinalQuote)
                    && (endAfter || c is SP or GL or WJ or CL or QU or CP or EX or IS or SY or BK or CR or LF or NL or ZW))
                    return Decision.Keep;
                // LB15c, LB15d
                if (a == SP && b == IS && c == NU)
                    return Decision.Allow;
                if (b == IS)
                    return Decision.Keep;
                // LB16, LB17
                if (b == NS && beforeSpacesClass is CL or CP)
                    return Decision.Keep;
                if (b == B2 && beforeSpacesClass == B2)
                    return Decision.Keep;
                // LB18
                if (a == SP)
                    return Decision.Allow;
                // LB19, LB19a
                if (b == QU && !Flag(i, LineBreakData.InitialQuote))
                    return Decision.Keep;
                if (a == QU && !Flag(p, LineBreakData.FinalQuote))
                    return Decision.Keep;
                if (b == QU && (!EastAsian(p) || endAfter || !EastAsian(n)))
                    return Decision.Keep;
                if (a == QU && (!EastAsian(i) || Previous(p) < 0 || !EastAsian(Previous(p))))
                    return Decision.Keep;
                // LB20
                if (a == CB || b == CB)
                    return Decision.Allow;
                // LB20a: a hyphen at the start of a word stays with it.
                if (a is HY or HH && b is AL or HL)
                {
                    int q = Previous(p);
                    if (q < 0 || At(q) is BK or CR or LF or NL or SP or ZW or CB or GL)
                        return Decision.Keep;
                }
                // LB21, LB21a, LB21b
                if (b is BA or HY or HH or NS || a == BB)
                    return Decision.Keep;
                if (a is HY or HH && b != HL && Previous(p) >= 0 && At(Previous(p)) == HL)
                    return Decision.Keep;
                if (a == SY && b == HL)
                    return Decision.Keep;
                // LB22, LB23, LB23a, LB24
                if (b == IN)
                    return Decision.Keep;
                if ((a is AL or HL && b == NU) || (a == NU && b is AL or HL))
                    return Decision.Keep;
                if ((a == PR && b is ID or EB or EM) || (a is ID or EB or EM && b == PO))
                    return Decision.Keep;
                if ((a is PR or PO && b is AL or HL) || (a is AL or HL && b is PR or PO))
                    return Decision.Keep;
                // LB25: numbers, in Unicode 15.1's form.
                if (KeepsNumber(p, i, a, b))
                    return Decision.Keep;
                // LB26, LB27: Korean syllables.
                if ((a == JL && b is JL or JV or H2 or H3) || (a is JV or H2 && b is JV or JT) || (a is JT or H3 && b == JT))
                    return Decision.Keep;
                if ((a is JL or JV or JT or H2 or H3 && b == PO) || (a == PR && b is JL or JV or JT or H2 or H3))
                    return Decision.Keep;
                // LB28
                if (a is AL or HL && b is AL or HL)
                    return Decision.Keep;
                // LB28a: Brahmic orthographic syllables.
                if (KeepsAksara(p, i, a, b, n, c))
                    return Decision.Keep;
                // LB29, LB30
                if (a == IS && b is AL or HL)
                    return Decision.Keep;
                if (a is AL or HL or NU && b == OP && !EastAsian(i))
                    return Decision.Keep;
                if (a == CP && !EastAsian(p) && b is AL or HL or NU)
                    return Decision.Keep;
                // LB30a: regional indicators pair up.
                if (a == RI && b == RI)
                {
                    int run = 0;
                    for (int q = p; q >= 0 && At(q) == RI; q = Previous(q))
                        run++;
                    if (run % 2 == 1)
                        return Decision.Keep;
                }
                // LB30b
                if (b == EM && (a == EB || Flag(p, LineBreakData.PictographicUnassigned)))
                    return Decision.Keep;
                // LB31
                return Decision.Allow;
            }

            private bool KeepsNumber(int p, int i, LineBreakClass a, LineBreakClass b)
            {
                int n = Next(i);
                LineBreakClass c = n < _effective.Length ? At(n) : (LineBreakClass)255;
                int n2 = n < _effective.Length ? Next(n) : _effective.Length;
                LineBreakClass d = n2 < _effective.Length ? At(n2) : (LineBreakClass)255;
                // (PR | PO) × (OP | HY)? IS? NU
                if (a is PR or PO && (b == NU || (b is OP or HY && (c == NU || (c == IS && d == NU))) || (b == IS && c == NU)))
                    return true;
                // (OP | HY) × IS? NU
                if (a is OP or HY && (b == NU || (b == IS && c == NU)))
                    return true;
                // IS × NU
                if (a == IS && b == NU)
                    return true;
                // NU (SY | IS)* × NU, and NU (SY | IS)* (CL | CP)? × (PO | PR)
                if (b == NU || b is PO or PR)
                {
                    int q = p;
                    if (b is PO or PR && q >= 0 && At(q) is CL or CP)
                        q = Previous(q);
                    while (q >= 0 && At(q) is SY or IS)
                        q = Previous(q);
                    if (q >= 0 && At(q) == NU && (b == NU ? a is NU or SY or IS : true))
                        return true;
                }
                return false;
            }

            /// <summary>An aksara base of LB28a: AK, AS or the dotted circle.</summary>
            private bool Base(int index, LineBreakClass cls) => cls is AK or AS || (index >= 0 && index < _codes.Length && _codes[BaseIndex(index)] == DottedCircle);

            private bool KeepsAksara(int p, int i, LineBreakClass a, LineBreakClass b, int n, LineBreakClass c)
            {
                if (a == AP && Base(i, b))
                    return true;
                if (Base(p, a) && b is VF or VI)
                    return true;
                int q = Previous(p);
                if (a == VI && q >= 0 && Base(q, At(q)) && (b == AK || (_codes[i] == DottedCircle)))
                    return true;
                if (Base(p, a) && Base(i, b) && n < _effective.Length && c == VF)
                    return true;
                return false;
            }
        }
    }
}

using System;
using System.Collections.Generic;

namespace OsNet.Ui.Css
{
    /// <summary>
    /// An <c>@media</c> rule's query list (Media Queries Level 4) in the engine's subset: the media types all and screen,
    /// <c>not</c> and <c>only</c>, features joined by <c>and</c>, and the features width, height (with min-/max- and the
    /// range forms <c>&lt;</c> <c>&lt;=</c> <c>&gt;</c> <c>&gt;=</c> <c>=</c>) and orientation. A query outside the subset is
    /// reported and matches nothing, as the spec has an unknown one.
    /// </summary>
    public sealed class CssMedia
    {
        private enum Feature : byte
        {
            Width,
            Height,
            Orientation,
        }

        private enum Comparison : byte
        {
            Less,
            LessOrEqual,
            Equal,
            GreaterOrEqual,
            Greater,
        }

        /// <summary>A feature test; an orientation's value is 0 for portrait, 1 for landscape.</summary>
        private readonly record struct Test(Feature Feature, Comparison Comparison, float Value);

        /// <summary>A query: its tests all hold, unless <see cref="Never"/> (print, or outside the subset); negated by not.</summary>
        private readonly record struct Query(bool Not, bool Never, Test[] Tests);

        /// <summary>CSS's em and rem in a media query: the initial font size, not any element's.</summary>
        private const float InitialFontSize = 16;

        private readonly Query[] _queries;

        private CssMedia(Query[] queries, CssMedia outer)
        {
            _queries = queries;
            Outer = outer;
        }

        /// <summary>The <c>@media</c> this one is nested in, which must match too; null at the top.</summary>
        public CssMedia Outer { get; }

        /// <summary>Whether a viewport of this size in CSS pixels matches: any query of the list, and the outer rule's.</summary>
        public bool Matches(float width, float height)
        {
            if (Outer != null && !Outer.Matches(width, height))
                return false;
            if (_queries.Length == 0)
                return true;                                    // an empty list is "all"
            foreach (Query query in _queries)
            {
                bool holds = !query.Never && Array.TrueForAll(query.Tests, t => Holds(t, width, height));
                if (holds != query.Not)
                    return true;
            }
            return false;
        }

        private static bool Holds(Test test, float width, float height)
        {
            float actual = test.Feature switch
            {
                Feature.Width => width,
                Feature.Height => height,
                _ => width > height ? 1 : 0,                    // portrait when height >= width (§4.5)
            };
            return test.Comparison switch
            {
                Comparison.Less => actual < test.Value,
                Comparison.LessOrEqual => actual <= test.Value,
                Comparison.Equal => actual == test.Value,
                Comparison.GreaterOrEqual => actual >= test.Value,
                _ => actual > test.Value,
            };
        }

        /// <summary>The query list in the prelude tokens [<paramref name="start"/>, <paramref name="end"/>).</summary>
        public static CssMedia Parse(CssSyntax syntax, int start, int end, CssMedia outer, Diagnostics diagnostics)
        {
            var queries = new List<Query>();
            var items = new List<int>();
            int i = start;
            while (true)
            {
                if (i >= end || syntax.Tokens[i].Kind == CssTokenKind.Comma)
                {
                    if (i < end || items.Count > 0 || queries.Count > 0)  // no prelude at all is "all"; an empty query in a list is not
                        queries.Add(ParseQuery(syntax, items, Math.Min(i, end - 1), end, diagnostics));
                    if (i >= end)
                        break;
                    items.Clear();
                    i++;
                    continue;
                }
                if (syntax.Tokens[i].Kind != CssTokenKind.Whitespace)
                    items.Add(i);
                i = syntax.SkipComponentValue(i, end);
            }
            return new CssMedia(queries.ToArray(), outer);
        }

        /// <summary>One query's component values, white space left out; <paramref name="ending"/> is the token after it.</summary>
        private static Query ParseQuery(CssSyntax syntax, List<int> items, int ending, int end, Diagnostics diagnostics)
        {
            if (items.Count == 0)
                return Unsupported(syntax, ending, diagnostics);
            int at = 0;
            bool not = false, type = true;
            if (IsIdent(syntax, items[0], "not") || IsIdent(syntax, items[0], "only"))
                not = IsIdent(syntax, items[at++], "not");
            if (at < items.Count && syntax.Tokens[items[at]].Kind == CssTokenKind.Ident)
            {
                ReadOnlySpan<char> name = syntax.Value(items[at]);
                type = name.Equals("all", StringComparison.OrdinalIgnoreCase) || name.Equals("screen", StringComparison.OrdinalIgnoreCase);
                at++;
                if (at < items.Count && (!IsIdent(syntax, items[at], "and") || ++at == items.Count))
                    return Unsupported(syntax, items[at - 1], diagnostics);
            }
            var tests = new List<Test>();
            while (at < items.Count)
            {
                if (syntax.Tokens[items[at]].Kind != CssTokenKind.LeftParenthesis || !ParseFeature(syntax, items[at], syntax.SkipComponentValue(items[at], end) - 1, tests))
                    return Unsupported(syntax, items[at], diagnostics);
                if (++at < items.Count && (!IsIdent(syntax, items[at], "and") || ++at == items.Count))
                    return Unsupported(syntax, items[Math.Min(at, items.Count - 1)], diagnostics);
            }
            return new Query(not, !type, tests.ToArray());
        }

        private static Query Unsupported(CssSyntax syntax, int token, Diagnostics diagnostics)
        {
            diagnostics.Warn(syntax.Locate(token), "a media query outside the engine's subset matches nothing");
            return new Query(false, true, []);
        }

        /// <summary>A parenthesised feature: <c>(name: value)</c>, <c>(name op value)</c> or <c>(value op name)</c>.</summary>
        private static bool ParseFeature(CssSyntax syntax, int open, int close, List<Test> tests)
        {
            var parts = new List<int>();
            for (int i = open + 1; i < close; i++)
            {
                if (syntax.Tokens[i].Kind != CssTokenKind.Whitespace)
                    parts.Add(i);
            }
            if (parts.Count == 3 && syntax.Tokens[parts[0]].Kind == CssTokenKind.Ident && syntax.Tokens[parts[1]].Kind == CssTokenKind.Colon)
                return Plain(syntax, syntax.Value(parts[0]), parts[2], tests);
            int name = parts.Count > 0 && syntax.Tokens[parts[0]].Kind == CssTokenKind.Ident ? 0 : parts.Count - 1;
            if (parts.Count is < 3 or > 4 || syntax.Tokens[parts[name]].Kind != CssTokenKind.Ident)
                return false;
            int[] op = parts.GetRange(1, parts.Count - 2).ToArray();
            int value = name == 0 ? parts[^1] : parts[0];
            if (Operator(syntax, op) is not { } comparison || Range(syntax.Value(parts[name])) is not { } feature || Length(syntax, value) is not { } px)
                return false;
            tests.Add(new Test(feature, name == 0 ? comparison : Flip(comparison), px));
            return true;
        }

        /// <summary><c>name: value</c>, with min- and max- prefixes on a range feature.</summary>
        private static bool Plain(CssSyntax syntax, ReadOnlySpan<char> name, int value, List<Test> tests)
        {
            if (name.Equals("orientation", StringComparison.OrdinalIgnoreCase))
            {
                bool portrait = IsIdent(syntax, value, "portrait");
                if (!portrait && !IsIdent(syntax, value, "landscape"))
                    return false;
                tests.Add(new Test(Feature.Orientation, Comparison.Equal, portrait ? 0 : 1));
                return true;
            }
            Comparison comparison = Comparison.Equal;
            if (name.StartsWith("min-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("max-", StringComparison.OrdinalIgnoreCase))
            {
                comparison = char.ToLowerInvariant(name[1]) == 'i' ? Comparison.GreaterOrEqual : Comparison.LessOrEqual;
                name = name[4..];
            }
            if (Range(name) is not { } feature || Length(syntax, value) is not { } px)
                return false;
            tests.Add(new Test(feature, comparison, px));
            return true;
        }

        private static Feature? Range(ReadOnlySpan<char> name)
            => name.Equals("width", StringComparison.OrdinalIgnoreCase) ? Feature.Width
             : name.Equals("height", StringComparison.OrdinalIgnoreCase) ? Feature.Height
             : null;

        /// <summary>'&lt;', '&lt;=', '&gt;', '&gt;=' or '=' as delimiter tokens, with no space inside.</summary>
        private static Comparison? Operator(CssSyntax syntax, int[] tokens)
        {
            if (tokens.Length is 0 or > 2 || Array.Exists(tokens, t => syntax.Tokens[t].Kind != CssTokenKind.Delim))
                return null;
            char first = syntax.Tokens[tokens[0]].Delim;
            if (tokens.Length == 2)
            {
                if (syntax.Tokens[tokens[1]].Delim != '=' || tokens[1] != tokens[0] + 1)
                    return null;
                return first switch { '<' => Comparison.LessOrEqual, '>' => Comparison.GreaterOrEqual, _ => null };
            }
            return first switch { '<' => Comparison.Less, '>' => Comparison.Greater, '=' => Comparison.Equal, _ => null };
        }

        private static Comparison Flip(Comparison comparison) => comparison switch
        {
            Comparison.Less => Comparison.Greater,
            Comparison.LessOrEqual => Comparison.GreaterOrEqual,
            Comparison.GreaterOrEqual => Comparison.LessOrEqual,
            Comparison.Greater => Comparison.Less,
            _ => comparison,
        };

        /// <summary>A length in px, em or rem, or 0, in CSS pixels.</summary>
        private static float? Length(CssSyntax syntax, int token)
        {
            CssToken t = syntax.Tokens[token];
            if (t.Kind == CssTokenKind.Number && t.Number == 0)
                return 0;
            if (t.Kind != CssTokenKind.Dimension)
                return null;
            ReadOnlySpan<char> unit = syntax.Value(token);
            if (unit.Equals("px", StringComparison.OrdinalIgnoreCase))
                return (float)t.Number;
            if (unit.Equals("em", StringComparison.OrdinalIgnoreCase) || unit.Equals("rem", StringComparison.OrdinalIgnoreCase))
                return (float)t.Number * InitialFontSize;
            return null;
        }

        private static bool IsIdent(CssSyntax syntax, int token, string value) => syntax.Tokens[token].Is(CssTokenKind.Ident, syntax.Text, value);
    }
}

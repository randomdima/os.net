using System;
using System.Collections.Generic;

namespace OsNet.Ui.Css
{
    /// <summary>
    /// Parses declared values by the registry's grammars into <see cref="CssValue"/>s, and expands shorthands into their
    /// longhands (UI-Engine-Plan.md §4.4). A value with var() is kept as text; one outside U1's subset fails with a reason.
    /// </summary>
    public sealed class CssValueParser
    {
        /// <summary>text-decoration-line's values, as bits of a number (none is 0).</summary>
        public const int Underline = 1, Overline = 2, LineThrough = 4;

        private readonly CssSyntax _syntax;
        private readonly CssToken[] _tokens;
        private readonly AtomTable _atoms;
        private readonly List<(int Start, int End)> _components = new List<(int, int)>();
        private readonly char[] _lower = new char[64];

        public CssValueParser(CssSyntax syntax, AtomTable atoms)
        {
            _syntax = syntax;
            _tokens = syntax.Tokens;
            _atoms = atoms;
        }

        /// <summary>Why the last parse failed, and at which token.</summary>
        public string Error { get; private set; }
        public int ErrorToken { get; private set; }

        private bool Fail(int token, string message)
        {
            Error = message;
            ErrorToken = token;
            return false;
        }

        // ---- entry points ----

        public bool ParseLonghand(CssProperty property, int start, int end, out CssValue value)
        {
            value = default;
            if (start >= end)
                return Fail(start, "the value is empty");
            if (ContainsVar(start, end))
            {
                value = CssValue.Pending(new UnresolvedValue(Text(start, end)));
                return true;
            }
            if (WideKeyword(start, end, out value))
                return true;
            Split(start, end);
            return ParseGrammar(property, _components, out value);
        }

        /// <summary>The shorthand's longhands and their values, the ones it leaves out as initial; false with <see cref="Error"/> when the value is invalid.</summary>
        public bool ParseShorthand(int shorthand, int start, int end, List<(CssProperty Property, CssValue Value)> output)
        {
            ReadOnlySpan<CssProperty> longhands = CssProperties.Longhands(shorthand);
            if (start >= end)
                return Fail(start, "the value is empty");
            if (ContainsVar(start, end))
            {
                var pending = CssValue.Pending(new UnresolvedValue(Text(start, end), shorthand));
                foreach (CssProperty longhand in longhands)
                    output.Add((longhand, pending));
                return true;
            }
            if (WideKeyword(start, end, out CssValue wide))
            {
                foreach (CssProperty longhand in longhands)
                    output.Add((longhand, wide));
                return true;
            }
            Split(start, end);
            var components = new List<(int, int)>(_components);
            var values = new CssValue[longhands.Length];
            bool ok = CssProperties.Expansion(shorthand) switch
            {
                CssExpansion.Box4 => Box4(longhands, components, values),
                CssExpansion.Pair => Pair(longhands, components, values),
                CssExpansion.AnyOrder => AnyOrder(longhands, components, values, longhands.Length),
                CssExpansion.Border => Border(longhands, components, values),
                CssExpansion.Flex => Flex(components, values),
                CssExpansion.Transition or CssExpansion.Animation => Motion(CssProperties.Expansion(shorthand) == CssExpansion.Animation, components, values),
                _ => Font(components, values),
            };
            if (!ok)
                return false;
            for (int i = 0; i < longhands.Length; i++)
                output.Add((longhands[i], values[i].Kind == CssValueKind.None ? CssValue.Initial : values[i]));
            return true;
        }

        // ---- components ----

        private string Text(int start, int end) => _syntax.Text.Substring(_tokens[start].Start, _tokens[end - 1].Start + _tokens[end - 1].Length - _tokens[start].Start);

        private bool ContainsVar(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (_tokens[i].Is(CssTokenKind.Function, _syntax.Text, "var"))
                    return true;
            }
            return false;
        }

        private bool WideKeyword(int start, int end, out CssValue value)
        {
            value = default;
            if (end - start != 1 || _tokens[start].Kind != CssTokenKind.Ident)
                return false;
            ReadOnlySpan<char> name = _syntax.Value(start);
            if (name.Equals("initial", StringComparison.OrdinalIgnoreCase))
                value = CssValue.Initial;
            else if (name.Equals("inherit", StringComparison.OrdinalIgnoreCase))
                value = CssValue.Inherit;
            else if (name.Equals("unset", StringComparison.OrdinalIgnoreCase) || name.Equals("revert", StringComparison.OrdinalIgnoreCase))
                value = CssValue.Unset;         // revert, with only the user-agent and author origins, acts as unset for author rules
            else
                return false;
            return true;
        }

        /// <summary>The value's top-level component values, white space between them dropped, into <see cref="_components"/>.</summary>
        private void Split(int start, int end)
        {
            _components.Clear();
            for (int i = start; i < end;)
            {
                if (_tokens[i].Kind == CssTokenKind.Whitespace)
                {
                    i++;
                    continue;
                }
                int next = _syntax.SkipComponentValue(i, end);
                _components.Add((i, next));
                i = next;
            }
        }

        private int Keyword(int token)
        {
            if (_tokens[token].Kind != CssTokenKind.Ident)
                return AtomTable.None;
            ReadOnlySpan<char> name = _syntax.Value(token);
            if (name.Length > _lower.Length)
                return AtomTable.None;
            Span<char> lower = _lower.AsSpan(0, name.Length);
            for (int i = 0; i < name.Length; i++)
                lower[i] = char.IsAsciiLetterUpper(name[i]) ? (char)(name[i] | 0x20) : name[i];
            return _atoms.Find(lower);
        }

        // ---- grammars ----

        private bool ParseGrammar(CssProperty property, List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            CssGrammar grammar = CssProperties.Grammar(property);
            string name = CssProperties.Name(property);
            if (grammar == CssGrammar.FontFamily)
                return FontFamilies(components, 0, components.Count, out value);
            if (grammar == CssGrammar.DecorationLine)
                return DecorationLine(components, out value);
            if (grammar == CssGrammar.Transform)
                return Transform(components, out value);
            if (grammar == CssGrammar.Origin)
                return Origin(components, out value);
            if (grammar is CssGrammar.PropertyList or CssGrammar.TimeList or CssGrammar.TimingList or CssGrammar.NameList
                or CssGrammar.CountList or CssGrammar.DirectionList or CssGrammar.FillList)
                return ListOf(grammar, components, out value);
            if (components.Count != 1)
                return Fail(components.Count > 1 ? components[1].Start : components[0].Start, $"'{name}' takes one value here");
            (int start, int end) = components[0];
            return grammar switch
            {
                CssGrammar.Keyword => KeywordOf(start, CssProperties.Keywords(property), out value),
                CssGrammar.LengthPercentageAuto => KeywordOr(start, CssKeywords.Auto, out value) || LengthPercentage(start, negative: true, out value),
                CssGrammar.Size or CssGrammar.MinSize => KeywordOr(start, CssKeywords.Auto, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.MaxSize => KeywordOr(start, CssKeywords.None, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.NonNegativeLengthPercentage => LengthPercentage(start, negative: false, out value),
                CssGrammar.IntegerOrAuto => KeywordOr(start, CssKeywords.Auto, out value) || Integer(start, out value),
                CssGrammar.Integer => Integer(start, out value),
                CssGrammar.VerticalAlign => KeywordOf(start, VerticalAlignKeywords, out value) || LengthPercentage(start, negative: true, out value),
                CssGrammar.BorderWidth => KeywordOf(start, BorderWidthKeywords, out value) || Length(start, negative: false, out value),
                CssGrammar.Color => Color(start, end, out value),
                CssGrammar.Image => KeywordOr(start, CssKeywords.None, out value) || Gradient(start, end, out value),
                CssGrammar.Alpha => Alpha(start, out value),
                CssGrammar.FontSize => KeywordOf(start, FontSizeKeywords, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.FontWeight => FontWeight(start, out value),
                CssGrammar.LineHeight => KeywordOr(start, CssKeywords.Normal, out value) || NonNegativeNumber(start, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.NonNegativeNumber => NonNegativeNumber(start, out value),
                CssGrammar.FlexBasis => KeywordOr(start, CssKeywords.Auto, out value) || KeywordOr(start, CssKeywords.Content, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.Gap => KeywordOr(start, CssKeywords.Normal, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.Length => Length(start, negative: true, out value),
                _ => Fail(start, $"no grammar for '{name}'"),
            };
        }

        // ---- transforms (Interaction-Plan.md §4.8) ----

        /// <summary>none, or 2D transform functions separated by white space.</summary>
        private bool Transform(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            components = new List<(int Start, int End)>(components);       // a function's arguments are split into _components
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            var functions = new TransformFunction[components.Count];
            for (int c = 0; c < components.Count; c++)
            {
                (int start, int end) = components[c];
                if (_tokens[start].Kind != CssTokenKind.Function)
                    return Fail(start, "a transform function was expected (translate, scale, rotate, matrix)");
                string name = _syntax.Value(start).ToString().ToLowerInvariant();
                TransformKind? kind = name switch
                {
                    "translate" => TransformKind.Translate,
                    "translatex" => TransformKind.TranslateX,
                    "translatey" => TransformKind.TranslateY,
                    "scale" => TransformKind.Scale,
                    "scalex" => TransformKind.ScaleX,
                    "scaley" => TransformKind.ScaleY,
                    "rotate" => TransformKind.Rotate,
                    "matrix" => TransformKind.Matrix,
                    _ => null,
                };
                if (kind == null)
                    return Fail(start, $"'{name}()' is not a transform function the engine supports (2D: translate, scale, rotate, matrix)");
                Split(start + 1, end - 1);
                var arguments = new List<CssValue>();
                for (int i = 0; i < _components.Count; i++)
                {
                    int token = _components[i].Start;
                    if (_tokens[token].Kind == CssTokenKind.Comma)
                    {
                        if (i % 2 == 0)
                            return Fail(token, "misplaced ','");
                        continue;
                    }
                    if (i % 2 == 1)
                        return Fail(token, "the arguments are separated by commas");
                    CssValue argument;
                    bool ok = kind switch
                    {
                        TransformKind.Translate or TransformKind.TranslateX or TransformKind.TranslateY => LengthPercentage(token, negative: true, out argument),
                        TransformKind.Rotate => Angle(token, out argument),
                        _ => Number(token, out argument),
                    };
                    if (!ok)
                        return false;
                    arguments.Add(argument);
                }
                int count = arguments.Count;
                bool valid = kind switch
                {
                    TransformKind.Translate or TransformKind.Scale => count is 1 or 2,
                    TransformKind.Matrix => count == 6,
                    _ => count == 1,
                };
                if (!valid)
                    return Fail(start, $"'{name}()' takes {(kind == TransformKind.Matrix ? "six arguments" : kind is TransformKind.Translate or TransformKind.Scale ? "one or two arguments" : "one argument")}");
                functions[c] = new TransformFunction(kind.Value, arguments.ToArray());
            }
            value = CssValue.Transform(new TransformList(functions));
            return true;
        }

        /// <summary>An angle (deg, rad, grad, turn; or 0) as degrees.</summary>
        private bool Angle(int token, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[token];
            if (t.Kind == CssTokenKind.Number && t.Number == 0)
            {
                value = CssValue.FromNumber(0);
                return true;
            }
            if (t.Kind != CssTokenKind.Dimension)
                return Fail(token, "an angle was expected (deg, rad, grad, turn)");
            ReadOnlySpan<char> unit = t.Value(_syntax.Text);
            double degrees = unit.Equals("deg", StringComparison.OrdinalIgnoreCase) ? t.Number
                : unit.Equals("rad", StringComparison.OrdinalIgnoreCase) ? t.Number * 180 / Math.PI
                : unit.Equals("grad", StringComparison.OrdinalIgnoreCase) ? t.Number * 0.9
                : unit.Equals("turn", StringComparison.OrdinalIgnoreCase) ? t.Number * 360 : double.NaN;
            if (double.IsNaN(degrees))
                return Fail(token, $"the unit '{unit}' is not an angle (deg, rad, grad, turn)");
            value = CssValue.FromNumber((float)degrees);
            return true;
        }

        private bool Number(int token, out CssValue value)
        {
            value = default;
            if (_tokens[token].Kind != CssTokenKind.Number)
                return Fail(token, "a number was expected");
            value = CssValue.FromNumber((float)_tokens[token].Number);
            return true;
        }

        /// <summary>transform-origin: one or two positions (left, center, right, top, bottom, a length or a percentage) as [x, y].</summary>
        private bool Origin(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count is < 1 or > 2)
                return Fail(components.Count > 0 ? components[^1].Start : 0, "transform-origin takes one or two positions here (2D)");
            CssValue x = CssValue.Percentage(50), y = CssValue.Percentage(50);
            bool haveX = false, haveY = false;
            for (int i = 0; i < components.Count; i++)
            {
                int token = components[i].Start;
                int keyword = Keyword(token);
                if (keyword is CssKeywords.Left or CssKeywords.Right && !haveX)
                    (x, haveX) = (CssValue.Percentage(keyword == CssKeywords.Left ? 0 : 100), true);
                else if (keyword is CssKeywords.Top or CssKeywords.Bottom && !haveY)
                    (y, haveY) = (CssValue.Percentage(keyword == CssKeywords.Top ? 0 : 100), true);
                else if (keyword == CssKeywords.Center)
                {
                    if (i == 0 && !haveX)
                        haveX = true;
                    else
                        haveY = true;
                }
                else if (_tokens[token].Kind != CssTokenKind.Ident && LengthPercentage(token, negative: true, out CssValue length))
                {
                    if (i == 0 && !haveX)
                        (x, haveX) = (length, true);
                    else if (!haveY)
                        (y, haveY) = (length, true);
                    else
                        return Fail(token, "a position is given twice");
                }
                else
                    return Fail(token, "a position was expected (left, center, right, top, bottom, a length or a percentage)");
            }
            value = CssValue.List(new ValueList([x, y]));
            return true;
        }

        // ---- motion: lists of times, timing functions, names and keywords (Interaction-Plan.md U3.6) ----

        private static readonly int[] TimingKeywords =
            [CssKeywords.Ease, CssKeywords.Linear, CssKeywords.EaseIn, CssKeywords.EaseOut, CssKeywords.EaseInOut, CssKeywords.StepStart, CssKeywords.StepEnd];

        private static readonly int[] DirectionKeywords = [CssKeywords.Normal, CssKeywords.Reverse, CssKeywords.Alternate, CssKeywords.AlternateReverse];

        private static readonly int[] FillKeywords = [CssKeywords.None, CssKeywords.Forwards, CssKeywords.Backwards, CssKeywords.Both];

        private static readonly int[] StepPositions = [CssKeywords.JumpStart, CssKeywords.JumpEnd, CssKeywords.JumpNone, CssKeywords.JumpBoth, CssKeywords.Start, CssKeywords.End];

        /// <summary>A comma-separated list of one-component items of a list grammar.</summary>
        private bool ListOf(CssGrammar grammar, List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            components = new List<(int Start, int End)>(components);       // a timing function's arguments are split into _components
            var items = new List<CssValue>();
            bool expectItem = true;
            foreach ((int start, int end) in components)
            {
                if (_tokens[start].Kind == CssTokenKind.Comma)
                {
                    if (expectItem)
                        return Fail(start, "an item is missing before ','");
                    expectItem = true;
                    continue;
                }
                if (!expectItem)
                    return Fail(start, "items are separated by commas");
                if (!ListItem(grammar, start, end, items))
                    return false;
                expectItem = false;
            }
            if (expectItem)
                return Fail(components.Count > 0 ? components[^1].Start : 0, "the list ends with ','");
            if (grammar is CssGrammar.PropertyList or CssGrammar.NameList && items.Count > 1 && items.Exists(i => i.IsKeyword(CssKeywords.None)))
                return Fail(components[0].Start, "'none' cannot be one of several items");
            value = CssValue.List(new ValueList(items.ToArray()));
            return true;
        }

        private bool ListItem(CssGrammar grammar, int start, int end, List<CssValue> items)
        {
            CssValue item = default;
            bool ok = grammar switch
            {
                CssGrammar.TimeList => Time(start, out item),
                CssGrammar.TimingList => Timing(start, end, out item),
                CssGrammar.CountList => KeywordOr(start, CssKeywords.Infinite, out item) || NonNegativeNumber(start, out item),
                CssGrammar.DirectionList => KeywordOf(start, DirectionKeywords, out item),
                CssGrammar.FillList => KeywordOf(start, FillKeywords, out item),
                CssGrammar.NameList => KeywordOr(start, CssKeywords.None, out item) || Name(start, out item),
                _ => TransitionProperty(start, items),
            };
            if (ok && grammar != CssGrammar.PropertyList)
                items.Add(item);
            return ok;
        }

        /// <summary>A time: seconds or milliseconds, never negative (CSS Values 4 §7.2), as seconds.</summary>
        private bool Time(int token, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[token];
            if (t.Kind != CssTokenKind.Dimension)
                return Fail(token, "a time (s or ms) was expected");
            ReadOnlySpan<char> unit = t.Value(_syntax.Text);
            double seconds = unit.Equals("s", StringComparison.OrdinalIgnoreCase) ? t.Number
                : unit.Equals("ms", StringComparison.OrdinalIgnoreCase) ? t.Number / 1000 : double.NaN;
            if (double.IsNaN(seconds))
                return Fail(token, $"the unit '{unit}' is not a time (s, ms)");
            if (seconds < 0)
                return Fail(token, "a negative time is not allowed here");
            value = CssValue.Seconds((float)seconds);
            return true;
        }

        /// <summary>A timing function: a keyword, cubic-bezier(x1, y1, x2, y2) with x in 0..1, or steps(n[, position]).</summary>
        private bool Timing(int start, int end, out CssValue value)
        {
            value = default;
            if (_tokens[start].Kind == CssTokenKind.Ident)
                return KeywordOf(start, TimingKeywords, out value);
            bool bezier = _tokens[start].Is(CssTokenKind.Function, _syntax.Text, "cubic-bezier");
            if (!bezier && !_tokens[start].Is(CssTokenKind.Function, _syntax.Text, "steps"))
                return Fail(start, "a timing function was expected (ease, linear, cubic-bezier(), steps(), ...)");
            Split(start + 1, end - 1);
            var arguments = new List<int>();
            for (int i = 0; i < _components.Count; i++)
            {
                bool comma = _tokens[_components[i].Start].Kind == CssTokenKind.Comma;
                if (comma != (i % 2 == 1))
                    return Fail(_components[i].Start, "the arguments are separated by commas");
                if (!comma)
                    arguments.Add(_components[i].Start);
            }
            if (bezier)
            {
                if (arguments.Count != 4 || arguments.Exists(a => _tokens[a].Kind != CssTokenKind.Number))
                    return Fail(start, "cubic-bezier() takes four numbers");
                float x1 = (float)_tokens[arguments[0]].Number, x2 = (float)_tokens[arguments[2]].Number;
                if (x1 is < 0 or > 1 || x2 is < 0 or > 1)
                    return Fail(start, "cubic-bezier()'s x values are between 0 and 1");
                value = CssValue.Timing(new TimingFunction(false, x1, (float)_tokens[arguments[1]].Number, x2, (float)_tokens[arguments[3]].Number, 0, AtomTable.None));
                return true;
            }
            if (arguments.Count is < 1 or > 2 || _tokens[arguments[0]].Kind != CssTokenKind.Number || !_tokens[arguments[0]].IsInteger || _tokens[arguments[0]].Number < 1)
                return Fail(start, "steps() takes a positive integer and an optional position");
            int position = CssKeywords.End;
            if (arguments.Count == 2)
            {
                if (!KeywordOf(arguments[1], StepPositions, out CssValue keyword))
                    return false;
                position = keyword.Keyword;
            }
            value = CssValue.Timing(new TimingFunction(true, 0, 0, 0, 0, (int)_tokens[arguments[0]].Number, position));
            return true;
        }

        /// <summary>An animation's name: an identifier, case-sensitive, as written.</summary>
        private bool Name(int token, out CssValue value)
        {
            value = default;
            if (_tokens[token].Kind != CssTokenKind.Ident)
                return Fail(token, "a name was expected");
            value = CssValue.FromKeyword(_atoms.Intern(_syntax.Value(token)));
            return true;
        }

        /// <summary>A transition-property item: all, none, or a property (a shorthand its longhands, each a number: its id; an unknown one -1, kept as CSS keeps it).</summary>
        private bool TransitionProperty(int token, List<CssValue> items)
        {
            if (_tokens[token].Kind != CssTokenKind.Ident)
                return Fail(token, "a property name was expected");
            int keyword = Keyword(token);
            if (keyword is CssKeywords.All or CssKeywords.None)
            {
                items.Add(CssValue.FromKeyword(keyword));
                return true;
            }
            Span<char> name = stackalloc char[64];
            ReadOnlySpan<char> written = _syntax.Value(token);
            if (written.Length > name.Length)
            {
                items.Add(CssValue.FromNumber(-1));
                return true;
            }
            name = name[..written.Length];
            written.ToLowerInvariant(name);
            int longhand = CssProperties.FindLonghand(name), shorthand = CssProperties.FindShorthand(name);
            if (longhand >= 0)
                items.Add(CssValue.FromNumber(longhand));
            else if (shorthand >= 0)
            {
                foreach (CssProperty member in CssProperties.Longhands(shorthand))
                    items.Add(CssValue.FromNumber((int)member));
            }
            else
                items.Add(CssValue.FromNumber(-1));
            return true;
        }

        /// <summary>
        /// The transition and animation shorthands: comma-separated items, each its components in any order, into the
        /// longhands' lists; what an item leaves out is its longhand's initial value. A first time is the duration, a second
        /// the delay; an animation's name is whatever identifier no other part takes.
        /// </summary>
        private bool Motion(bool animation, List<(int Start, int End)> components, CssValue[] values)
        {
            int count = animation ? 7 : 4;
            var lists = new List<CssValue>[count];
            for (int i = 0; i < count; i++)
                lists[i] = new List<CssValue>();
            var item = new CssValue[count];
            int index = 0;
            for (int at = 0; at <= components.Count; at++)
            {
                if (at < components.Count && _tokens[components[at].Start].Kind != CssTokenKind.Comma)
                    continue;
                // An item: the components since the last comma.
                Array.Clear(item);
                List<CssValue> named = null;                                // a shorthand names several longhands: one item each
                int times = 0;
                for (int c = index; c < at; c++)
                {
                    (int start, int end) = components[c];
                    const int duration = 1, timing = 2, delay = 3;          // the same places in both shorthands' longhand lists
                    if (_tokens[start].Kind == CssTokenKind.Dimension && Time(start, out CssValue time))
                    {
                        if (times == 2)
                            return Fail(start, "an item has at most two times");
                        item[times++ == 0 ? duration : delay] = time;
                        continue;
                    }
                    if (item[timing].Kind == CssValueKind.None && (_tokens[start].Kind == CssTokenKind.Function || Keyword(start) is int k && Array.IndexOf(TimingKeywords, k) >= 0)
                        && Timing(start, end, out CssValue function))
                    {
                        item[timing] = function;
                        continue;
                    }
                    if (!animation)
                    {
                        if (named != null || !TransitionProperty(start, named = new List<CssValue>()))
                            return Fail(start, "an item names at most one property");
                        continue;
                    }
                    int keyword = Keyword(start);
                    if (item[4].Kind == CssValueKind.None && (keyword == CssKeywords.Infinite || _tokens[start].Kind == CssTokenKind.Number)
                        && (KeywordOr(start, CssKeywords.Infinite, out CssValue iterations) || NonNegativeNumber(start, out iterations)))
                        item[4] = iterations;
                    else if (item[5].Kind == CssValueKind.None && Array.IndexOf(DirectionKeywords, keyword) >= 0)
                        item[5] = CssValue.FromKeyword(keyword);
                    else if (item[6].Kind == CssValueKind.None && Array.IndexOf(FillKeywords, keyword) >= 0 && keyword != CssKeywords.None)
                        item[6] = CssValue.FromKeyword(keyword);
                    else if (item[0].Kind == CssValueKind.None && (keyword == CssKeywords.None || Name(start, out _)))
                        item[0] = keyword == CssKeywords.None ? CssValue.FromKeyword(CssKeywords.None) : CssValue.FromKeyword(_atoms.Intern(_syntax.Value(start)));
                    else
                        return Fail(start, "this part of an animation item is given twice or not understood");
                }
                if (at == index && components.Count > 0)
                    return Fail(at < components.Count ? components[at].Start : components[^1].Start, "an item is empty");
                for (int p = 0; p < (named?.Count ?? 1); p++)
                {
                    if (named != null)
                        item[0] = named[p];
                    for (int i = 0; i < count; i++)
                        lists[i].Add(item[i].Kind != CssValueKind.None ? item[i] : MotionInitial(animation, i));
                }
                index = at + 1;
            }
            for (int i = 0; i < count; i++)
                values[i] = CssValue.List(new ValueList(lists[i].ToArray()));
            return true;
        }

        private static CssValue MotionInitial(bool animation, int index) => (animation, index) switch
        {
            (false, 0) => CssValue.FromKeyword(CssKeywords.All),
            (_, 1) or (_, 3) => CssValue.Seconds(0),
            (_, 2) => CssValue.FromKeyword(CssKeywords.Ease),
            (true, 0) => CssValue.FromKeyword(CssKeywords.None),
            (true, 4) => CssValue.FromNumber(1),
            (true, 5) => CssValue.FromKeyword(CssKeywords.Normal),
            _ => CssValue.FromKeyword(CssKeywords.None),
        };

        private static readonly int[] VerticalAlignKeywords =
            [CssKeywords.Baseline, CssKeywords.Sub, CssKeywords.Super, CssKeywords.TextTop, CssKeywords.TextBottom, CssKeywords.Middle, CssKeywords.Top, CssKeywords.Bottom];

        private static readonly int[] BorderWidthKeywords = [CssKeywords.Thin, CssKeywords.Medium, CssKeywords.Thick];

        private static readonly int[] FontSizeKeywords =
        [
            CssKeywords.XxSmall, CssKeywords.XSmall, CssKeywords.Small, CssKeywords.Medium, CssKeywords.Large, CssKeywords.XLarge,
            CssKeywords.XxLarge, CssKeywords.XxxLarge, CssKeywords.Smaller, CssKeywords.Larger,
        ];

        private bool KeywordOr(int token, int keyword, out CssValue value)
        {
            bool match = Keyword(token) == keyword;
            value = match ? CssValue.FromKeyword(keyword) : default;
            return match;
        }

        private bool KeywordOf(int token, int[] keywords, out CssValue value)
        {
            int atom = Keyword(token);
            if (atom != AtomTable.None && Array.IndexOf(keywords, atom) >= 0)
            {
                value = CssValue.FromKeyword(atom);
                return true;
            }
            value = default;
            return Fail(token, $"'{_syntax.Value(token)}' is not a valid keyword here");
        }

        private bool Length(int token, bool negative, out CssValue value) => Dimension(token, negative, percentage: false, out value);

        private bool LengthPercentage(int token, bool negative, out CssValue value) => Dimension(token, negative, percentage: true, out value);

        private bool Dimension(int token, bool negative, bool percentage, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[token];
            if (!negative && t.Kind is CssTokenKind.Number or CssTokenKind.Dimension or CssTokenKind.Percentage && t.Number < 0)
                return Fail(token, "a negative value is not allowed here");
            switch (t.Kind)
            {
                case CssTokenKind.Number when t.Number == 0:
                    value = CssValue.Length(0, CssUnit.Px);
                    return true;
                case CssTokenKind.Percentage when percentage:
                    value = CssValue.Percentage((float)t.Number);
                    return true;
                case CssTokenKind.Dimension:
                    ReadOnlySpan<char> unit = t.Value(_syntax.Text);
                    CssUnit? known = unit.Equals("px", StringComparison.OrdinalIgnoreCase) ? CssUnit.Px
                        : unit.Equals("em", StringComparison.OrdinalIgnoreCase) ? CssUnit.Em
                        : unit.Equals("rem", StringComparison.OrdinalIgnoreCase) ? CssUnit.Rem
                        : unit.Equals("vw", StringComparison.OrdinalIgnoreCase) ? CssUnit.Vw
                        : unit.Equals("vh", StringComparison.OrdinalIgnoreCase) ? CssUnit.Vh
                        : null;
                    if (known == null)
                        return Fail(token, $"the unit '{unit}' is not supported (px, em, rem, vw, vh)");
                    value = CssValue.Length((float)t.Number, known.Value);
                    return true;
                default:
                    return Fail(token, percentage ? "a length or percentage was expected" : "a length was expected");
            }
        }

        private bool Integer(int token, out CssValue value)
        {
            value = default;
            if (_tokens[token].Kind != CssTokenKind.Number || !_tokens[token].IsInteger)
                return Fail(token, "an integer was expected");
            value = CssValue.FromNumber((float)_tokens[token].Number);
            return true;
        }

        private bool NonNegativeNumber(int token, out CssValue value)
        {
            value = default;
            if (_tokens[token].Kind != CssTokenKind.Number)
                return Fail(token, "a number was expected");
            if (_tokens[token].Number < 0)
                return Fail(token, "a negative number is not allowed here");
            value = CssValue.FromNumber((float)_tokens[token].Number);
            return true;
        }

        /// <summary>A number or percentage, clamped to 0..1 as opacity's computed value is.</summary>
        private bool Alpha(int token, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[token];
            if (t.Kind is not (CssTokenKind.Number or CssTokenKind.Percentage))
                return Fail(token, "a number or percentage was expected");
            value = CssValue.FromNumber(Math.Clamp((float)(t.Kind == CssTokenKind.Percentage ? t.Number / 100 : t.Number), 0, 1));
            return true;
        }

        private bool FontWeight(int token, out CssValue value)
        {
            if (KeywordOr(token, CssKeywords.Normal, out value) || KeywordOr(token, CssKeywords.Bold, out value)
                || KeywordOr(token, CssKeywords.Bolder, out value) || KeywordOr(token, CssKeywords.Lighter, out value))
                return true;
            if (_tokens[token].Kind == CssTokenKind.Number && _tokens[token].Number is >= 1 and <= 1000)
            {
                value = CssValue.FromNumber((float)_tokens[token].Number);
                return true;
            }
            return Fail(token, "a font weight is normal, bold, bolder, lighter or a number from 1 to 1000");
        }

        private bool DecorationLine(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            int lines = 0;
            foreach ((int start, _) in components)
            {
                int atom = Keyword(start);
                int line = atom == CssKeywords.Underline ? Underline : atom == CssKeywords.Overline ? Overline : atom == CssKeywords.LineThrough ? LineThrough : 0;
                if (line == 0 || (lines & line) != 0)
                    return Fail(start, "text-decoration-line takes none, or underline, overline and line-through once each");
                lines |= line;
            }
            value = CssValue.FromNumber(lines);
            return true;
        }

        /// <summary>A comma-separated list of family names (strings, or identifiers joined by spaces) and generic families.</summary>
        private bool FontFamilies(List<(int Start, int End)> components, int from, int to, out CssValue value)
        {
            value = default;
            var families = new List<FontFamily>();
            int i = from;
            while (i < to)
            {
                (int start, _) = components[i];
                if (_tokens[start].Kind == CssTokenKind.String)
                {
                    families.Add(new FontFamily(_syntax.Value(start).ToString()));
                    i++;
                }
                else if (_tokens[start].Kind == CssTokenKind.Ident)
                {
                    int atom = Keyword(start);
                    bool generic = atom is CssKeywords.Serif or CssKeywords.SansSerif or CssKeywords.Monospace or CssKeywords.Cursive or CssKeywords.Fantasy or CssKeywords.SystemUi;
                    if (generic && (i + 1 == to || _tokens[components[i + 1].Start].Kind == CssTokenKind.Comma))
                    {
                        families.Add(new FontFamily(_atoms.Name(atom), atom));
                        i++;
                    }
                    else
                    {
                        string name = _syntax.Value(start).ToString();
                        for (i++; i < to && _tokens[components[i].Start].Kind == CssTokenKind.Ident; i++)
                            name += " " + _syntax.Value(components[i].Start).ToString();
                        families.Add(new FontFamily(name));
                    }
                }
                else
                    return Fail(start, "a font family is a name or a string");
                if (i < to)
                {
                    if (_tokens[components[i].Start].Kind != CssTokenKind.Comma || i + 1 == to)
                        return Fail(components[i].Start, "font families are separated by commas");
                    i++;
                }
            }
            if (families.Count == 0)
                return Fail(components.Count > 0 ? components[0].Start : 0, "no font family");
            value = CssValue.Families(families.ToArray());
            return true;
        }

        // ---- colours ----

        private bool Color(int start, int end, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[start];
            if (t.Kind == CssTokenKind.Hash)
                return HexColor(start, out value);
            if (t.Kind == CssTokenKind.Ident)
            {
                int atom = Keyword(start);
                if (atom == CssKeywords.Currentcolor)
                {
                    value = CssValue.FromKeyword(atom);
                    return true;
                }
                if (atom == CssKeywords.Transparent)
                {
                    value = CssValue.Color(0);
                    return true;
                }
                if (NamedColors.Find(t.Value(_syntax.Text), out uint rgb))
                {
                    value = CssValue.Color(rgb << 8 | 0xFF);
                    return true;
                }
                return Fail(start, $"'{t.Value(_syntax.Text)}' is not a colour");
            }
            if (t.Kind == CssTokenKind.Function)
            {
                ReadOnlySpan<char> name = t.Value(_syntax.Text);
                bool rgb = name.Equals("rgb", StringComparison.OrdinalIgnoreCase) || name.Equals("rgba", StringComparison.OrdinalIgnoreCase);
                bool hsl = name.Equals("hsl", StringComparison.OrdinalIgnoreCase) || name.Equals("hsla", StringComparison.OrdinalIgnoreCase);
                if (rgb || hsl)
                    return ColorFunction(start, end, hsl, out value);
            }
            return Fail(start, "a colour was expected");
        }

        private bool HexColor(int token, out CssValue value)
        {
            value = default;
            ReadOnlySpan<char> hex = _syntax.Value(token);
            if (hex.Length is not (3 or 4 or 6 or 8))
                return Fail(token, "a hex colour has 3, 4, 6 or 8 digits");
            uint digits = 0;
            foreach (char c in hex)
            {
                if (!char.IsAsciiHexDigit(c))
                    return Fail(token, "a hex colour has only hex digits");
                digits = digits << 4 | (uint)(char.IsAsciiDigit(c) ? c - '0' : (c | 0x20) - 'a' + 10);
            }
            uint rgba = hex.Length switch
            {
                3 => Double(digits >> 8 & 0xF) << 24 | Double(digits >> 4 & 0xF) << 16 | Double(digits & 0xF) << 8 | 0xFF,
                4 => Double(digits >> 12 & 0xF) << 24 | Double(digits >> 8 & 0xF) << 16 | Double(digits >> 4 & 0xF) << 8 | Double(digits & 0xF),
                6 => digits << 8 | 0xFF,
                _ => digits,
            };
            value = CssValue.Color(rgba);
            return true;

            static uint Double(uint nibble) => nibble << 4 | nibble;
        }

        /// <summary>rgb()/rgba()/hsl()/hsla() in either syntax: commas between three or four arguments, or spaces with "/ alpha".</summary>
        private bool ColorFunction(int function, int end, bool hsl, out CssValue value)
        {
            value = default;
            Split(function + 1, end - 1);
            var arguments = new List<int>();
            bool commas = _components.Exists(c => _tokens[c.Start].Kind == CssTokenKind.Comma);
            int alpha = -1;
            for (int i = 0; i < _components.Count; i++)
            {
                int token = _components[i].Start;
                CssToken t = _tokens[token];
                if (commas && t.Kind == CssTokenKind.Comma)
                {
                    if (i % 2 == 0)
                        return Fail(token, "misplaced ',' in a colour function");
                    continue;
                }
                if (!commas && t.Kind == CssTokenKind.Delim && t.Delim == '/')
                {
                    if (arguments.Count != 3 || i + 2 != _components.Count)
                        return Fail(token, "'/' comes before the alpha, the last argument");
                    alpha = _components[i + 1].Start;
                    break;
                }
                if (commas && i % 2 == 1)
                    return Fail(token, "arguments are separated by commas here");
                arguments.Add(token);
            }
            if (commas && arguments.Count == 4)
            {
                alpha = arguments[3];
                arguments.RemoveAt(3);
            }
            if (arguments.Count != 3)
                return Fail(function, "a colour function has three arguments and an optional alpha");
            float a = 1;
            if (alpha >= 0)
            {
                if (!Alpha(alpha, out CssValue alphaValue))
                    return false;
                a = alphaValue.Number;
            }
            float r, g, b;
            if (hsl)
            {
                if (!Hue(arguments[0], out float h) || !Fraction(arguments[1], out float s) || !Fraction(arguments[2], out float l))
                    return false;
                (r, g, b) = HslToRgb(h, s, l);
            }
            else if (!Channel(arguments[0], out r) || !Channel(arguments[1], out g) || !Channel(arguments[2], out b))
                return false;
            value = CssValue.Color(Byte(r) << 24 | Byte(g) << 16 | Byte(b) << 8 | Byte(a));
            return true;

            static uint Byte(float unit) => (uint)MathF.Round(Math.Clamp(unit, 0, 1) * 255);
        }

        /// <summary>An rgb() channel, 0..255 or a percentage, as 0..1.</summary>
        private bool Channel(int token, out float value)
        {
            CssToken t = _tokens[token];
            value = t.Kind switch
            {
                CssTokenKind.Number => (float)(t.Number / 255),
                CssTokenKind.Percentage => (float)(t.Number / 100),
                _ => float.NaN,
            };
            return !float.IsNaN(value) || Fail(token, "a colour channel is a number or a percentage");
        }

        private bool Fraction(int token, out float value)
        {
            CssToken t = _tokens[token];
            value = t.Kind is CssTokenKind.Percentage or CssTokenKind.Number ? (float)(t.Number / 100) : float.NaN;
            return !float.IsNaN(value) || Fail(token, "saturation and lightness are percentages");
        }

        private bool Hue(int token, out float degrees)
        {
            if (Angle(token, out degrees) || _tokens[token].Kind == CssTokenKind.Number)
            {
                if (_tokens[token].Kind == CssTokenKind.Number)
                    degrees = (float)_tokens[token].Number;
                return true;
            }
            return Fail(token, "a hue is a number or an angle");
        }

        private bool Angle(int token, out float degrees)
        {
            degrees = 0;
            CssToken t = _tokens[token];
            if (t.Kind == CssTokenKind.Number && t.Number == 0)
                return true;
            if (t.Kind != CssTokenKind.Dimension)
                return false;
            ReadOnlySpan<char> unit = t.Value(_syntax.Text);
            double factor = unit.Equals("deg", StringComparison.OrdinalIgnoreCase) ? 1
                : unit.Equals("turn", StringComparison.OrdinalIgnoreCase) ? 360
                : unit.Equals("rad", StringComparison.OrdinalIgnoreCase) ? 180 / Math.PI
                : unit.Equals("grad", StringComparison.OrdinalIgnoreCase) ? 0.9
                : double.NaN;
            degrees = (float)(t.Number * factor);
            return !double.IsNaN(factor);
        }

        /// <summary>CSS Color 4 §7.1's conversion.</summary>
        private static (float R, float G, float B) HslToRgb(float hue, float saturation, float lightness)
        {
            hue = ((hue % 360) + 360) % 360;
            saturation = Math.Clamp(saturation, 0, 1);
            lightness = Math.Clamp(lightness, 0, 1);
            float F(int n)
            {
                float k = (n + hue / 30) % 12;
                float a = saturation * Math.Min(lightness, 1 - lightness);
                return lightness - a * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1));
            }
            return (F(0), F(8), F(4));
        }

        // ---- linear-gradient() ----

        private bool Gradient(int function, int end, out CssValue value)
        {
            value = default;
            if (!_tokens[function].Is(CssTokenKind.Function, _syntax.Text, "linear-gradient"))
                return Fail(function, "an image is none or linear-gradient()");
            Split(function + 1, end - 1);
            var arguments = new List<List<(int, int)>> { new List<(int, int)>() };
            foreach ((int start, int stop) in _components)
            {
                if (_tokens[start].Kind == CssTokenKind.Comma)
                    arguments.Add(new List<(int, int)>());
                else
                    arguments[^1].Add((start, stop));
            }
            float angle = 180;
            GradientCorner corner = GradientCorner.None;
            int first = 0;
            List<(int Start, int End)> direction = arguments[0];
            if (direction.Count == 1 && Angle(direction[0].Start, out float degrees))
            {
                angle = degrees;
                first = 1;
            }
            else if (direction.Count >= 2 && Keyword(direction[0].Start) == CssKeywords.To)
            {
                if (!SideOrCorner(direction, out angle, out corner))
                    return false;
                first = 1;
            }
            var stops = new List<ColorStop>();
            for (int i = first; i < arguments.Count; i++)
            {
                List<(int Start, int End)> stop = arguments[i];
                if (stop.Count is < 1 or > 3)
                    return Fail(stop.Count > 0 ? stop[0].Start : function, "a colour stop is a colour and up to two positions");
                if (!Color(stop[0].Start, stop[0].End, out CssValue color))
                    return Fail(stop[0].Start, "colour hints are not supported; a colour stop starts with its colour");
                if (stop.Count == 1)
                    stops.Add(new ColorStop(color, default));
                for (int p = 1; p < stop.Count; p++)
                {
                    if (!LengthPercentage(stop[p].Start, negative: true, out CssValue position))
                        return false;
                    stops.Add(new ColorStop(color, position));
                }
            }
            if (stops.Count < 2)
                return Fail(function, "a gradient needs two colour stops");
            value = CssValue.Gradient(new LinearGradient(angle, corner, stops.ToArray()));
            return true;
        }

        private bool SideOrCorner(List<(int Start, int End)> direction, out float angle, out GradientCorner corner)
        {
            angle = 180;
            corner = GradientCorner.None;
            int horizontal = AtomTable.None, vertical = AtomTable.None;
            for (int i = 1; i < direction.Count; i++)
            {
                int atom = Keyword(direction[i].Start);
                if (atom is CssKeywords.Left or CssKeywords.Right && horizontal == AtomTable.None)
                    horizontal = atom;
                else if (atom is CssKeywords.Top or CssKeywords.Bottom && vertical == AtomTable.None)
                    vertical = atom;
                else
                    return Fail(direction[i].Start, "'to' takes a side or a corner");
            }
            if (direction.Count > 3)
                return Fail(direction[3].Start, "'to' takes a side or a corner");
            if (horizontal != AtomTable.None && vertical != AtomTable.None)
                corner = vertical == CssKeywords.Top ? (horizontal == CssKeywords.Left ? GradientCorner.TopLeft : GradientCorner.TopRight)
                                                     : (horizontal == CssKeywords.Left ? GradientCorner.BottomLeft : GradientCorner.BottomRight);
            else
                angle = vertical == CssKeywords.Top ? 0 : horizontal == CssKeywords.Right ? 90 : vertical == CssKeywords.Bottom ? 180 : 270;
            return true;
        }

        // ---- shorthands ----

        private bool One(CssProperty property, (int Start, int End) component, out CssValue value)
        {
            var single = new List<(int, int)> { component };
            return ParseGrammar(property, single, out value);
        }

        private bool Box4(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            if (components.Count is < 1 or > 4)
                return Fail(components.Count > 4 ? components[4].Start : 0, "one to four values");
            int[] map = components.Count switch { 1 => [0, 0, 0, 0], 2 => [0, 1, 0, 1], 3 => [0, 1, 2, 1], _ => [0, 1, 2, 3] };
            for (int side = 0; side < 4; side++)
            {
                if (!One(longhands[side], components[map[side]], out values[side]))
                    return false;
            }
            return true;
        }

        private bool Pair(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            if (components.Count is < 1 or > 2)
                return Fail(components.Count > 2 ? components[2].Start : 0, "one or two values");
            return One(longhands[0], components[0], out values[0]) && One(longhands[1], components[^1], out values[1]);
        }

        /// <summary>Each component goes to the first of the first <paramref name="count"/> longhands, not yet given one, whose grammar takes it.</summary>
        private bool AnyOrder(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values, int count)
        {
            foreach ((int Start, int End) component in components)
            {
                bool placed = false;
                for (int i = 0; i < count && !placed; i++)
                {
                    if (values[i].Kind == CssValueKind.None && One(longhands[i], component, out CssValue value))
                    {
                        values[i] = value;
                        placed = true;
                    }
                }
                if (!placed)
                    return Fail(component.Start, $"'{Text(component.Start, component.End)}' fits none of the shorthand's properties, or one given twice");
            }
            return true;
        }

        /// <summary>border: width, style and colour in any order, the same on all four sides.</summary>
        private bool Border(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            if (!AnyOrder(longhands, components, values, 3))
                return false;
            for (int i = 3; i < values.Length; i++)
                values[i] = values[i % 3];
            return true;
        }

        /// <summary>flex: none, auto, or grow [shrink] [basis] in their CSS Flexbox §7.2 forms; a lone number sets basis 0.</summary>
        private bool Flex(List<(int Start, int End)> components, CssValue[] values)
        {
            if (components.Count == 1)
            {
                int atom = Keyword(components[0].Start);
                if (atom is CssKeywords.None or CssKeywords.Auto)
                {
                    float grow = atom == CssKeywords.Auto ? 1 : 0;
                    values[0] = CssValue.FromNumber(grow);
                    values[1] = CssValue.FromNumber(grow);
                    values[2] = CssValue.FromKeyword(CssKeywords.Auto);
                    return true;
                }
            }
            var numbers = new List<float>();
            CssValue basis = default;
            foreach ((int start, _) in components)
            {
                CssToken t = _tokens[start];
                if (t.Kind == CssTokenKind.Number && basis.Kind == CssValueKind.None && numbers.Count < 2)
                {
                    if (t.Number < 0)
                        return Fail(start, "flex factors cannot be negative");
                    numbers.Add((float)t.Number);
                }
                else if (basis.Kind == CssValueKind.None && One(CssProperty.FlexBasis, (start, start + 1), out CssValue b))
                    basis = b;
                else
                    return Fail(start, "flex is none, auto, or a grow factor, a shrink factor and a basis");
            }
            values[0] = CssValue.FromNumber(numbers.Count > 0 ? numbers[0] : 1);
            values[1] = CssValue.FromNumber(numbers.Count > 1 ? numbers[1] : 1);
            values[2] = basis.Kind != CssValueKind.None ? basis : numbers.Count > 0 ? CssValue.Length(0, CssUnit.Px) : CssValue.FromKeyword(CssKeywords.Auto);
            return true;
        }

        /// <summary>font: [style || weight]? size [/ line-height]? family (CSS Fonts §2.8, without variants, stretch and system fonts).</summary>
        private bool Font(List<(int Start, int End)> components, CssValue[] values)
        {
            int i = 0;
            for (; i < components.Count; i++)
            {
                int token = components[i].Start;
                int atom = Keyword(token);
                if (atom == CssKeywords.Normal)
                    continue;
                if (values[0].Kind == CssValueKind.None && atom is CssKeywords.Italic or CssKeywords.Oblique)
                    values[0] = CssValue.FromKeyword(atom);
                else if (values[1].Kind == CssValueKind.None && (atom is CssKeywords.Bold or CssKeywords.Bolder or CssKeywords.Lighter
                                                                  || (_tokens[token].Kind == CssTokenKind.Number && _tokens[token].Number is >= 1 and <= 1000)))
                    FontWeight(token, out values[1]);
                else
                    break;
            }
            if (i >= components.Count || !One(CssProperty.FontSize, components[i], out values[2]))
                return Fail(i < components.Count ? components[i].Start : components[^1].Start, "font needs a size and a family");
            i++;
            if (i < components.Count && _tokens[components[i].Start].Kind == CssTokenKind.Delim && _tokens[components[i].Start].Delim == '/')
            {
                if (i + 1 >= components.Count || !One(CssProperty.LineHeight, components[i + 1], out values[3]))
                    return Fail(components[i].Start, "'/' must be followed by a line height");
                i += 2;
            }
            if (i >= components.Count)
                return Fail(components[^1].Start, "font needs a family after its size");
            return FontFamilies(components, i, components.Count, out values[4]);
        }
    }
}

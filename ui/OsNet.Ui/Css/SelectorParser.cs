using System;
using System.Collections.Generic;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Css
{
    /// <summary>
    /// Selectors Level 4's grammar as far as U1's subset goes (UI-Plan.md §4.5): type, universal, id, class and attribute
    /// selectors, the structural pseudo-classes, the state pseudo-classes (:hover, :active, :focus, :focus-visible,
    /// :focus-within; Interaction-Plan.md U3.1), and the four combinators. Anything else makes the whole list invalid, as
    /// CSS requires, with a warning saying what and where.
    /// </summary>
    public sealed class SelectorParser
    {

        private readonly CssSyntax _syntax;
        private readonly CssToken[] _tokens;
        private readonly AtomTable _atoms;
        private readonly Diagnostics _diagnostics;
        private readonly char[] _lower = new char[64];
        private int _end;
        private int _i;

        private SelectorParser(CssSyntax syntax, AtomTable atoms, Diagnostics diagnostics)
        {
            _syntax = syntax;
            _tokens = syntax.Tokens;
            _atoms = atoms;
            _diagnostics = diagnostics;
        }

        /// <summary>The selector list of tokens <paramref name="start"/> to <paramref name="end"/>; null, with a warning, when it is invalid.</summary>
        public static Selector[] Parse(CssSyntax syntax, int start, int end, AtomTable atoms, Diagnostics diagnostics)
        {
            var parser = new SelectorParser(syntax, atoms, diagnostics);
            var selectors = new List<Selector>();
            int from = start;
            for (int i = start; i <= end; i++)
            {
                if (i == end || syntax.Tokens[i].Kind == CssTokenKind.Comma)
                {
                    Selector selector = parser.ParseComplex(from, i);
                    if (selector == null)
                        return null;
                    selectors.Add(selector);
                    from = i + 1;
                }
                else
                    i = syntax.SkipComponentValue(i, end) - 1;
            }
            return selectors.ToArray();
        }

        private bool Fail(int token, string message)
        {
            _diagnostics.Warn(_syntax.Locate(Math.Min(token, _tokens.Length - 1)), message + "; the rule is dropped");
            return false;
        }

        private bool At(CssTokenKind kind) => _i < _end && _tokens[_i].Kind == kind;

        private bool AtDelim(char delim) => _i < _end && _tokens[_i].Kind == CssTokenKind.Delim && _tokens[_i].Delim == delim;

        private void SkipWhitespace()
        {
            while (At(CssTokenKind.Whitespace))
                _i++;
        }

        private Selector ParseComplex(int start, int end)
        {
            _i = start;
            _end = end;
            SkipWhitespace();
            var compounds = new List<List<SimpleSelector>>();
            var combinators = new List<Combinator>();         // left to right
            while (true)
            {
                int compoundStart = _i;
                var compound = new List<SimpleSelector>();
                if (!ParseCompound(compound))
                    return null;
                if (_i == compoundStart)
                {
                    Fail(_i, _i < _end ? "a selector was expected here" : "a selector is missing");
                    return null;
                }
                compounds.Add(compound);
                bool spaced = At(CssTokenKind.Whitespace);
                SkipWhitespace();
                if (_i >= _end)
                    break;
                if (AtDelim('>') || AtDelim('+') || AtDelim('~'))
                {
                    int combinator = _i;
                    char c = _tokens[_i].Delim;
                    combinators.Add(c == '>' ? Combinator.Child : c == '+' ? Combinator.NextSibling : Combinator.SubsequentSibling);
                    _i++;
                    SkipWhitespace();
                    if (_i >= _end)
                    {
                        Fail(combinator, "a combinator with no selector after it");
                        return null;
                    }
                }
                else if (spaced)
                    combinators.Add(Combinator.Descendant);
                else
                {
                    Fail(_i, "this is not part of a selector");
                    return null;
                }
            }
            return Compile(compounds, combinators);
        }

        private static Selector Compile(List<List<SimpleSelector>> compounds, List<Combinator> leftToRight)
        {
            int count = compounds.Count;
            var simples = new List<SimpleSelector>();
            var starts = new int[count + 1];
            var combinators = new Combinator[count - 1];
            var ancestors = new List<int>();
            for (int c = 0; c < count; c++)
            {
                starts[c] = simples.Count;
                List<SimpleSelector> compound = compounds[count - 1 - c];
                simples.AddRange(compound);
                if (c > 0)
                {
                    combinators[c - 1] = leftToRight[count - 1 - c];
                    // Left of a child or descendant combinator stands an ancestor of the subject (siblings share their parent).
                    if (combinators[c - 1] is Combinator.Child or Combinator.Descendant)
                    {
                        foreach (SimpleSelector simple in compound)
                        {
                            if (simple.Kind is SimpleSelectorKind.Type or SimpleSelectorKind.Id or SimpleSelectorKind.Class && !ancestors.Contains(simple.Atom))
                                ancestors.Add(simple.Atom);
                        }
                    }
                }
            }
            starts[count] = simples.Count;
            return new Selector(simples.ToArray(), starts, combinators, ancestors.ToArray());
        }

        /// <summary>A compound: an optional type or '*', then ids, classes, attributes and pseudo-classes with nothing between them.</summary>
        private bool ParseCompound(List<SimpleSelector> compound)
        {
            if (At(CssTokenKind.Ident))
            {
                compound.Add(new SimpleSelector(SimpleSelectorKind.Type, InternLower(_syntax.Value(_i))));
                _i++;
            }
            else if (AtDelim('*'))
                _i++;
            if (AtDelim('|'))
                return Fail(_i, "namespaces in selectors are not supported");
            while (_i < _end)
            {
                CssToken token = _tokens[_i];
                if (token.Kind == CssTokenKind.Hash)
                {
                    if (!token.IsIdentifierHash)
                        return Fail(_i, $"'#{token.Value(_syntax.Text)}' is not a valid id selector");
                    compound.Add(new SimpleSelector(SimpleSelectorKind.Id, _atoms.Intern(token.Value(_syntax.Text))));
                    _i++;
                }
                else if (token.Kind == CssTokenKind.Delim && token.Delim == '.')
                {
                    _i++;
                    if (!At(CssTokenKind.Ident))
                        return Fail(_i - 1, "'.' must be followed by a class name");
                    compound.Add(new SimpleSelector(SimpleSelectorKind.Class, _atoms.Intern(_syntax.Value(_i))));
                    _i++;
                }
                else if (token.Kind == CssTokenKind.LeftSquare)
                {
                    if (!ParseAttribute(compound))
                        return false;
                }
                else if (token.Kind == CssTokenKind.Colon)
                {
                    if (!ParsePseudoClass(compound))
                        return false;
                }
                else
                    break;
            }
            return true;
        }

        private bool ParseAttribute(List<SimpleSelector> compound)
        {
            int open = _i;
            int close = _syntax.SkipComponentValue(_i, _end) - 1;
            if (_tokens[close].Kind != CssTokenKind.RightSquare)
                return Fail(open, "'[' is not closed");
            int outerEnd = _end;
            _end = close;
            _i = open + 1;
            SkipWhitespace();
            if (!At(CssTokenKind.Ident))
                return Fail(_i, "an attribute selector needs an attribute name");
            int name = InternLower(_syntax.Value(_i));
            _i++;
            SkipWhitespace();
            SimpleSelector simple = new SimpleSelector(SimpleSelectorKind.AttributeExists, name);
            if (_i < _end)
            {
                SimpleSelectorKind kind;
                if (AtDelim('='))
                {
                    kind = SimpleSelectorKind.AttributeEquals;
                    _i++;
                }
                else if (_i + 1 < _end && _tokens[_i].Kind == CssTokenKind.Delim && _tokens[_i + 1].Kind == CssTokenKind.Delim && _tokens[_i + 1].Delim == '='
                         && _tokens[_i].Delim is '~' or '|' or '^' or '$' or '*')
                {
                    kind = _tokens[_i].Delim switch
                    {
                        '~' => SimpleSelectorKind.AttributeIncludes,
                        '|' => SimpleSelectorKind.AttributeDashMatch,
                        '^' => SimpleSelectorKind.AttributePrefix,
                        '$' => SimpleSelectorKind.AttributeSuffix,
                        _ => SimpleSelectorKind.AttributeSubstring,
                    };
                    _i += 2;
                }
                else
                    return Fail(_i, "an attribute selector's operator must be =, ~=, |=, ^=, $= or *=");
                SkipWhitespace();
                if (!At(CssTokenKind.Ident) && !At(CssTokenKind.String))
                    return Fail(_i, "an attribute selector's value must be a name or a string");
                string value = _syntax.Value(_i).ToString();
                _i++;
                SkipWhitespace();
                bool ignoreCase = false;
                if (At(CssTokenKind.Ident))
                {
                    ReadOnlySpan<char> flag = _syntax.Value(_i);
                    if (flag.Equals("i", StringComparison.OrdinalIgnoreCase))
                        ignoreCase = true;
                    else if (!flag.Equals("s", StringComparison.OrdinalIgnoreCase))
                        return Fail(_i, "an attribute selector's flag must be i or s");
                    _i++;
                    SkipWhitespace();
                }
                if (_i < _end)
                    return Fail(_i, "unexpected tokens in an attribute selector");
                simple = new SimpleSelector(kind, name, value, ignoreCase);
            }
            compound.Add(simple);
            _end = outerEnd;
            _i = close + 1;
            return true;
        }

        private bool ParsePseudoClass(List<SimpleSelector> compound)
        {
            int colon = _i++;
            if (At(CssTokenKind.Colon))
                return Fail(colon, "pseudo-elements are not supported");
            if (At(CssTokenKind.Function))
                return Fail(_i, $"':{_syntax.Value(_i)}()' is not supported in U1");
            if (!At(CssTokenKind.Ident))
                return Fail(colon, "':' must be followed by a pseudo-class name");
            string name = _syntax.Value(_i).ToString().ToLowerInvariant();
            SimpleSelectorKind? kind = name switch
            {
                "root" => SimpleSelectorKind.Root,
                "first-child" => SimpleSelectorKind.FirstChild,
                "last-child" => SimpleSelectorKind.LastChild,
                "only-child" => SimpleSelectorKind.OnlyChild,
                "first-of-type" => SimpleSelectorKind.FirstOfType,
                "last-of-type" => SimpleSelectorKind.LastOfType,
                "empty" => SimpleSelectorKind.Empty,
                "any-link" or "link" => SimpleSelectorKind.AnyLink,
                "visited" => SimpleSelectorKind.Never,
                "disabled" => SimpleSelectorKind.Disabled,
                "enabled" => SimpleSelectorKind.Enabled,
                _ => null,
            };
            ElementState state = name switch
            {
                "hover" => ElementState.Hover,
                "active" => ElementState.Active,
                "focus" => ElementState.Focus,
                "focus-visible" => ElementState.FocusVisible,
                "focus-within" => ElementState.FocusWithin,
                "target" => ElementState.Target,
                "checked" => ElementState.Checked,
                _ => ElementState.None,
            };
            if (state != ElementState.None)
            {
                compound.Add(new SimpleSelector(SimpleSelectorKind.State, (int)state));
                _i++;
                return true;
            }
            if (kind == null)
                return Fail(_i, $"':{name}' is not a pseudo-class the engine knows");
            compound.Add(kind is SimpleSelectorKind.Disabled or SimpleSelectorKind.Enabled
                ? new SimpleSelector(kind.Value, _atoms.Intern("disabled")) : new SimpleSelector(kind.Value));
            _i++;
            return true;
        }

        /// <summary>HTML's tag and attribute names match without regard to ASCII case: interned lower-cased, as the parser interns them.</summary>
        private int InternLower(ReadOnlySpan<char> name)
        {
            if (name.Length > _lower.Length)
                return _atoms.Intern(name.ToString().ToLowerInvariant());
            Span<char> lower = _lower.AsSpan(0, name.Length);
            for (int i = 0; i < name.Length; i++)
                lower[i] = char.IsAsciiLetterUpper(name[i]) ? (char)(name[i] | 0x20) : name[i];
            return _atoms.Intern(lower);
        }
    }
}

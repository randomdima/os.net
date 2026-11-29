using System;
using System.Collections.Generic;

namespace OsNet.Ui.Css
{
    public enum CssOrigin : byte
    {
        UserAgent,
        Author,
    }

    /// <summary>
    /// A declaration with its value typed: a longhand (a shorthand is expanded into its longhands where it is written),
    /// or a custom property, whose value stays text until var() substitutes it.
    /// </summary>
    public readonly record struct CssDeclaration(CssProperty Property, CssValue Value, bool Important, int CustomName = AtomTable.None, string CustomText = null)
    {
        public bool IsCustom => CustomName != AtomTable.None;
    }

    /// <summary>
    /// A style rule: its selectors and its declarations in source order; <see cref="Order"/> is its place in its sheet;
    /// <see cref="Media"/> the <c>@media</c> it is in, which applies it only while the viewport matches (null: always).
    /// </summary>
    public sealed class CssStyleRule(Selector[] selectors, CssDeclaration[] declarations, int order, SourceLocation location, CssMedia media = null)
    {
        public Selector[] Selectors { get; } = selectors;
        public CssDeclaration[] Declarations { get; } = declarations;
        public int Order { get; } = order;
        public SourceLocation Location { get; } = location;
        public CssMedia Media { get; } = media;
    }

    /// <summary>One keyframe of an <c>@keyframes</c> rule: its offset in 0..1 and its declarations.</summary>
    public readonly record struct Keyframe(float Offset, CssDeclaration[] Declarations);

    /// <summary>An <c>@keyframes</c> rule (CSS Animations 1 §4): its name's atom and its keyframes by offset.</summary>
    public sealed class Keyframes(int name, Keyframe[] frames)
    {
        public int Name { get; } = name;
        public Keyframe[] Frames { get; } = frames;
    }

    /// <summary>
    /// A stylesheet of U1's subset (UI-Engine-Plan.md §4.4): its style rules with selectors compiled and values typed.
    /// What is outside the subset is reported with its location and otherwise ignored, as CSS ignores what it does not
    /// understand: an unknown property or invalid value drops its declaration, an invalid selector its rule.
    /// </summary>
    public sealed class CssStyleSheet
    {
        private CssStyleSheet(string source, CssOrigin origin, CssStyleRule[] rules, Keyframes[] keyframes, CssMedia[] media)
        {
            Source = source;
            Origin = origin;
            Rules = rules;
            Keyframes = keyframes;
            Media = media;
        }

        public string Source { get; }
        public CssOrigin Origin { get; }
        public CssStyleRule[] Rules { get; }

        /// <summary>Every <c>@media</c> of the sheet, nested ones included: what a new viewport size may switch on or off.</summary>
        public CssMedia[] Media { get; }

        /// <summary>The sheet's <c>@keyframes</c> rules, in order (a later one of a name replaces an earlier one).</summary>
        public Keyframes[] Keyframes { get; }

        public static CssStyleSheet Parse(string text, string source, CssOrigin origin, AtomTable atoms, Diagnostics diagnostics)
            => Parse(text, source, origin, atoms, diagnostics, keyframesBlock: false);

        private static CssStyleSheet Parse(string text, string source, CssOrigin origin, AtomTable atoms, Diagnostics diagnostics, bool keyframesBlock)
        {
            CssSyntax syntax = CssSyntax.ParseStyleSheet(text, source, diagnostics);
            if (keyframesBlock)
                return new CssStyleSheet(source, origin, [], [], []) { _syntax = syntax, _frameRules = new List<CssRuleSyntax>(syntax.Rules) };
            var values = new CssValueParser(syntax, atoms);
            var rules = new List<CssStyleRule>();
            var keyframes = new List<Keyframes>();
            var media = new List<CssMedia>();
            void Add(CssRuleSyntax[] list, CssMedia within)
            {
                foreach (CssRuleSyntax rule in list)
                {
                    if (rule.IsAtRule)
                    {
                        ReadOnlySpan<char> name = syntax.Value(rule.AtKeyword);
                        if (name.Equals("keyframes", StringComparison.OrdinalIgnoreCase))
                        {
                            if (ParseKeyframes(syntax, rule, source, atoms, diagnostics) is { } parsed)
                                keyframes.Add(parsed);
                        }
                        else if (name.Equals("media", StringComparison.OrdinalIgnoreCase) && rule.BlockStart >= 0)
                        {
                            CssMedia query = CssMedia.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, within, diagnostics);
                            media.Add(query);
                            Add(rule.Rules, query);
                        }
                        else
                            diagnostics.Warn(syntax.Locate(rule.AtKeyword), $"@{name} is not supported; ignored");
                        continue;
                    }
                    Selector[] selectors = SelectorParser.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, atoms, diagnostics);
                    if (selectors == null)
                        continue;
                    CssDeclaration[] declarations = Declarations(syntax, values, rule.Declarations, atoms, diagnostics);
                    rules.Add(new CssStyleRule(selectors, declarations, rules.Count, syntax.Locate(rule.PreludeStart), within));
                }
            }
            Add(syntax.Rules, null);
            return new CssStyleSheet(source, origin, rules.ToArray(), keyframes.ToArray(), media.ToArray());
        }

        /// <summary>
        /// <c>@keyframes NAME { from {...} 50% {...} to {...} }</c>: its block parsed as rules whose preludes are offsets.
        /// An invalid offset drops its keyframe; animation properties inside are ignored, as CSS says.
        /// </summary>
        private static Keyframes ParseKeyframes(CssSyntax syntax, CssRuleSyntax rule, string source, AtomTable atoms, Diagnostics diagnostics)
        {
            int nameToken = rule.PreludeStart;
            while (nameToken < rule.PreludeEnd && syntax.Tokens[nameToken].Kind == CssTokenKind.Whitespace)
                nameToken++;
            if (nameToken >= rule.PreludeEnd || syntax.Tokens[nameToken].Kind is not (CssTokenKind.Ident or CssTokenKind.String) || rule.BlockStart < 0)
            {
                diagnostics.Warn(syntax.Locate(rule.AtKeyword), "@keyframes needs a name and a block; ignored");
                return null;
            }
            int name = atoms.Intern(syntax.Value(nameToken));
            var frames = new List<Keyframe>();
            if (rule.BlockEnd > rule.BlockStart)
            {
                CssStyleSheet inner = Parse(Text(syntax, rule.BlockStart, rule.BlockEnd), source, CssOrigin.Author, atoms, new Diagnostics(), keyframesBlock: true);
                foreach (CssRuleSyntax frame in inner._frameRules)
                {
                    CssDeclaration[] declarations = Declarations(inner._syntax, new CssValueParser(inner._syntax, atoms), frame.Declarations, atoms, diagnostics);
                    declarations = Array.FindAll(declarations, d => d.IsCustom || !CssProperties.Name(d.Property).StartsWith("animation", StringComparison.Ordinal));
                    foreach (float offset in Offsets(inner._syntax, frame))
                        frames.Add(new Keyframe(offset, declarations));
                }
            }
            frames.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            return new Keyframes(name, frames.ToArray());
        }

        /// <summary>A keyframe's selectors: from, to and percentages, comma-separated; none when one is invalid.</summary>
        private static List<float> Offsets(CssSyntax syntax, CssRuleSyntax frame)
        {
            var offsets = new List<float>();
            for (int i = frame.PreludeStart; i < frame.PreludeEnd; i++)
            {
                CssToken t = syntax.Tokens[i];
                if (t.Kind is CssTokenKind.Whitespace or CssTokenKind.Comma)
                    continue;
                if (t.Kind == CssTokenKind.Percentage && t.Number is >= 0 and <= 100)
                    offsets.Add((float)(t.Number / 100));
                else if (t.Kind == CssTokenKind.Ident && syntax.Value(i).Equals("from", StringComparison.OrdinalIgnoreCase))
                    offsets.Add(0);
                else if (t.Kind == CssTokenKind.Ident && syntax.Value(i).Equals("to", StringComparison.OrdinalIgnoreCase))
                    offsets.Add(1);
                else
                    return [];
            }
            return offsets;
        }

        // A keyframes block parsed as a sheet keeps its syntax and its rules for ParseKeyframes.
        private CssSyntax _syntax;
        private List<CssRuleSyntax> _frameRules;

        /// <summary>A style attribute's declarations (its location is the element's, given as <paramref name="source"/>).</summary>
        public static CssDeclaration[] ParseStyleAttribute(string text, string source, AtomTable atoms, Diagnostics diagnostics)
        {
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(text, source, diagnostics);
            return Declarations(syntax, new CssValueParser(syntax, atoms), declarations, atoms, diagnostics);
        }

        private static CssDeclaration[] Declarations(CssSyntax syntax, CssValueParser values, CssDeclarationSyntax[] declarations, AtomTable atoms, Diagnostics diagnostics)
        {
            var result = new List<CssDeclaration>(declarations.Length);
            var expanded = new List<(CssProperty Property, CssValue Value)>();
            Span<char> lower = stackalloc char[64];
            foreach (CssDeclarationSyntax declaration in declarations)
            {
                ReadOnlySpan<char> name = syntax.Value(declaration.Name);
                if (name.StartsWith("--", StringComparison.Ordinal))
                {
                    // A custom property's name is case-sensitive, and its value any tokens, kept as written.
                    string text = declaration.ValueEnd > declaration.ValueStart ? Text(syntax, declaration.ValueStart, declaration.ValueEnd) : string.Empty;
                    result.Add(new CssDeclaration(default, default, declaration.Important, atoms.Intern(name), text));
                    continue;
                }
                if (name.Length > lower.Length)
                {
                    diagnostics.Warn(syntax.Locate(declaration.Name), $"'{name}' is not a property the engine supports; ignored");
                    continue;
                }
                Span<char> folded = lower[..name.Length];
                name.ToLowerInvariant(folded);
                int longhand = CssProperties.FindLonghand(folded);
                if (longhand >= 0)
                {
                    if (values.ParseLonghand((CssProperty)longhand, declaration.ValueStart, declaration.ValueEnd, out CssValue value))
                        result.Add(new CssDeclaration((CssProperty)longhand, value, declaration.Important));
                    else
                        diagnostics.Warn(syntax.Locate(values.ErrorToken), $"invalid value for '{folded}': {values.Error}; ignored");
                    continue;
                }
                int shorthand = CssProperties.FindShorthand(folded);
                if (shorthand >= 0)
                {
                    expanded.Clear();
                    if (values.ParseShorthand(shorthand, declaration.ValueStart, declaration.ValueEnd, expanded))
                    {
                        foreach ((CssProperty property, CssValue value) in expanded)
                            result.Add(new CssDeclaration(property, value, declaration.Important));
                    }
                    else
                        diagnostics.Warn(syntax.Locate(values.ErrorToken), $"invalid value for '{folded}': {values.Error}; ignored");
                    continue;
                }
                diagnostics.Warn(syntax.Locate(declaration.Name), $"'{folded}' is not a property the engine supports (UI-Plan.md §4.5); ignored");
            }
            return result.ToArray();
        }

        private static string Text(CssSyntax syntax, int start, int end)
            => syntax.Text.Substring(syntax.Tokens[start].Start, syntax.Tokens[end - 1].Start + syntax.Tokens[end - 1].Length - syntax.Tokens[start].Start);
    }
}

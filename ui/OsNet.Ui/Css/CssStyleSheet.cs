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

    /// <summary>A style rule: its selectors and its declarations in source order; <see cref="Order"/> is its place in its sheet.</summary>
    public sealed class CssStyleRule(Selector[] selectors, CssDeclaration[] declarations, int order, SourceLocation location)
    {
        public Selector[] Selectors { get; } = selectors;
        public CssDeclaration[] Declarations { get; } = declarations;
        public int Order { get; } = order;
        public SourceLocation Location { get; } = location;
    }

    /// <summary>
    /// A stylesheet of U1's subset (UI-Engine-Plan.md §4.4): its style rules with selectors compiled and values typed.
    /// What is outside the subset is reported with its location and otherwise ignored, as CSS ignores what it does not
    /// understand: an unknown property or invalid value drops its declaration, an invalid selector its rule.
    /// </summary>
    public sealed class CssStyleSheet
    {
        private CssStyleSheet(string source, CssOrigin origin, CssStyleRule[] rules)
        {
            Source = source;
            Origin = origin;
            Rules = rules;
        }

        public string Source { get; }
        public CssOrigin Origin { get; }
        public CssStyleRule[] Rules { get; }

        public static CssStyleSheet Parse(string text, string source, CssOrigin origin, AtomTable atoms, Diagnostics diagnostics)
        {
            CssSyntax syntax = CssSyntax.ParseStyleSheet(text, source, diagnostics);
            var values = new CssValueParser(syntax, atoms);
            var rules = new List<CssStyleRule>();
            foreach (CssRuleSyntax rule in syntax.Rules)
            {
                if (rule.IsAtRule)
                {
                    diagnostics.Warn(syntax.Locate(rule.AtKeyword), $"@{syntax.Value(rule.AtKeyword)} is not supported in U1; ignored");
                    continue;
                }
                Selector[] selectors = SelectorParser.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, atoms, diagnostics);
                if (selectors == null)
                    continue;
                CssDeclaration[] declarations = Declarations(syntax, values, rule.Declarations, atoms, diagnostics);
                rules.Add(new CssStyleRule(selectors, declarations, rules.Count, syntax.Locate(rule.PreludeStart)));
            }
            return new CssStyleSheet(source, origin, rules.ToArray());
        }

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

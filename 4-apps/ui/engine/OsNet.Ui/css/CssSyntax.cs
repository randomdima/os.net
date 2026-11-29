using System;
using System.Collections.Generic;

namespace OsNet.Ui.Css
{
    /// <summary>A declaration as CSS Syntax parses it: its name token and its value's tokens, white space trimmed, without "!important".</summary>
    public readonly record struct CssDeclarationSyntax(int Name, int ValueStart, int ValueEnd, bool Important);

    /// <summary>
    /// A rule as CSS Syntax parses it (§5): an at-rule's name, or a qualified rule; its prelude's tokens; its block's
    /// tokens (none for an at-rule ended by ';'); for a qualified rule, its block as declarations.
    /// </summary>
    public sealed class CssRuleSyntax
    {
        /// <summary>The at-keyword token; -1 for a qualified rule.</summary>
        public int AtKeyword { get; init; } = -1;

        public int PreludeStart { get; init; }
        public int PreludeEnd { get; init; }

        /// <summary>The tokens between the braces; -1 when there is no block.</summary>
        public int BlockStart { get; init; } = -1;
        public int BlockEnd { get; init; } = -1;

        public CssDeclarationSyntax[] Declarations { get; init; } = [];

        /// <summary>For an at-rule whose block holds rules (<c>@media</c>), those rules.</summary>
        public CssRuleSyntax[] Rules { get; init; } = [];

        public bool IsAtRule => AtKeyword >= 0;
    }

    /// <summary>
    /// A stylesheet as CSS Syntax Level 3 parses it (§5.3.3, §5.4): rules over tokens, before selectors and values mean
    /// anything. Whatever the spec drops in error recovery is dropped here too, with a warning that says where.
    /// </summary>
    public sealed class CssSyntax
    {
        private readonly Diagnostics _diagnostics;
        private readonly LineMap _lines;

        private CssSyntax(string text, CssToken[] tokens, LineMap lines, Diagnostics diagnostics)
        {
            Text = text;
            Tokens = tokens;
            _lines = lines;
            _diagnostics = diagnostics;
        }

        /// <summary>The preprocessed source the tokens refer to.</summary>
        public string Text { get; }

        public CssToken[] Tokens { get; }
        public CssRuleSyntax[] Rules { get; private set; } = [];
        public LineMap Lines => _lines;

        public static CssSyntax ParseStyleSheet(string source, string name, Diagnostics diagnostics)
        {
            string text = CssTokenizer.Preprocess(source);
            var syntax = new CssSyntax(text, CssTokenizer.Tokenize(text), new LineMap(name, text), diagnostics);
            syntax.Rules = syntax.ConsumeRules(0, syntax.Tokens.Length - 1, topLevel: true).ToArray();
            return syntax;
        }

        /// <summary>A style attribute's declarations (§5.3.6, a list of declarations without braces).</summary>
        public static (CssSyntax Syntax, CssDeclarationSyntax[] Declarations) ParseDeclarations(string source, string name, Diagnostics diagnostics)
        {
            string text = CssTokenizer.Preprocess(source);
            var syntax = new CssSyntax(text, CssTokenizer.Tokenize(text), new LineMap(name, text), diagnostics);
            return (syntax, syntax.ConsumeDeclarations(0, syntax.Tokens.Length - 1));
        }

        public SourceLocation Locate(int token) => _lines.Locate(Tokens[token].Start);

        public ReadOnlySpan<char> Value(int token) => Tokens[token].Value(Text);

        private void Warn(int token, string message) => _diagnostics.Warn(Locate(token), message);

        /// <summary>The index after the component value at <paramref name="i"/>: a block or function with its contents, else one token.</summary>
        public int SkipComponentValue(int i, int end)
        {
            CssTokenKind close = Tokens[i].Kind switch
            {
                CssTokenKind.LeftBrace => CssTokenKind.RightBrace,
                CssTokenKind.LeftSquare => CssTokenKind.RightSquare,
                CssTokenKind.LeftParenthesis or CssTokenKind.Function => CssTokenKind.RightParenthesis,
                _ => CssTokenKind.EndOfFile,
            };
            if (close == CssTokenKind.EndOfFile)
                return i + 1;
            i++;
            while (i < end && Tokens[i].Kind != close)
                i = SkipComponentValue(i, end);
            return i < end ? i + 1 : end;           // an unclosed block ends with the input (§5.4.8)
        }

        /// <summary>The block opened at <paramref name="open"/>: where its contents end, and the index after its '}' (the end of input if unclosed).</summary>
        private int Block(int open, int end, out int contentEnd)
        {
            int i = open + 1;
            while (i < end && Tokens[i].Kind != CssTokenKind.RightBrace)
                i = SkipComponentValue(i, end);
            contentEnd = i;
            return i < end ? i + 1 : end;
        }

        private List<CssRuleSyntax> ConsumeRules(int i, int end, bool topLevel)
        {
            var rules = new List<CssRuleSyntax>();
            while (i < end)
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind == CssTokenKind.Whitespace || (topLevel && kind is CssTokenKind.Cdo or CssTokenKind.Cdc))
                    i++;
                else if (kind == CssTokenKind.AtKeyword)
                    rules.Add(ConsumeAtRule(ref i, end));
                else
                {
                    CssRuleSyntax rule = ConsumeQualifiedRule(ref i, end);
                    if (rule != null)
                        rules.Add(rule);
                }
            }
            return rules;
        }

        private CssRuleSyntax ConsumeAtRule(ref int i, int end)
        {
            int keyword = i++;
            int preludeStart = i;
            while (i < end)
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind == CssTokenKind.Semicolon)
                {
                    var rule = new CssRuleSyntax { AtKeyword = keyword, PreludeStart = preludeStart, PreludeEnd = i };
                    i++;
                    return rule;
                }
                if (kind == CssTokenKind.LeftBrace)
                {
                    int after = Block(i, end, out int contentEnd);
                    var rule = new CssRuleSyntax
                    {
                        AtKeyword = keyword,
                        PreludeStart = preludeStart,
                        PreludeEnd = i,
                        BlockStart = i + 1,
                        BlockEnd = contentEnd,
                        Rules = Tokens[keyword].Is(CssTokenKind.AtKeyword, Text, "media") ? ConsumeRules(i + 1, contentEnd, topLevel: false).ToArray() : [],
                    };
                    i = after;
                    return rule;
                }
                i = SkipComponentValue(i, end);
            }
            return new CssRuleSyntax { AtKeyword = keyword, PreludeStart = preludeStart, PreludeEnd = i };
        }

        private CssRuleSyntax ConsumeQualifiedRule(ref int i, int end)
        {
            int start = i;
            while (i < end)
            {
                if (Tokens[i].Kind == CssTokenKind.LeftBrace)
                {
                    int blockEnd = Block(i, end, out int contentEnd);
                    var rule = new CssRuleSyntax
                    {
                        PreludeStart = start,
                        PreludeEnd = i,
                        BlockStart = i + 1,
                        BlockEnd = contentEnd,
                        Declarations = ConsumeDeclarations(i + 1, contentEnd),
                    };
                    i = blockEnd;
                    return rule;
                }
                i = SkipComponentValue(i, end);
            }
            Warn(start, "a rule without a block: dropped");
            return null;
        }

        /// <summary>A block's contents as declarations (§5.4.5); an at-rule or anything else that is not a declaration is dropped with a warning.</summary>
        private CssDeclarationSyntax[] ConsumeDeclarations(int i, int end)
        {
            var declarations = new List<CssDeclarationSyntax>();
            while (i < end)
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind is CssTokenKind.Whitespace or CssTokenKind.Semicolon)
                {
                    i++;
                    continue;
                }
                int start = i;
                while (i < end && Tokens[i].Kind != CssTokenKind.Semicolon)
                    i = SkipComponentValue(i, end);
                if (kind == CssTokenKind.AtKeyword)
                    Warn(start, $"@{Value(start)} inside a block: dropped");
                else if (kind != CssTokenKind.Ident)
                    Warn(start, "a declaration must start with a property name: dropped up to the next ';'");
                else if (Declaration(start, i) is CssDeclarationSyntax declaration)
                    declarations.Add(declaration);
            }
            return declarations.ToArray();
        }

        /// <summary>§5.4.6: the name, ':' and the value, with a trailing "!important" taken off.</summary>
        private CssDeclarationSyntax? Declaration(int name, int end)
        {
            int i = name + 1;
            while (i < end && Tokens[i].Kind == CssTokenKind.Whitespace)
                i++;
            if (i >= end || Tokens[i].Kind != CssTokenKind.Colon)
            {
                Warn(name, $"'{Value(name)}' is not followed by ':': dropped");
                return null;
            }
            int valueStart = i + 1;
            while (valueStart < end && Tokens[valueStart].Kind == CssTokenKind.Whitespace)
                valueStart++;
            int valueEnd = TrimEnd(valueStart, end);
            bool important = false;
            if (valueEnd - valueStart >= 2 && Tokens[valueEnd - 1].Is(CssTokenKind.Ident, Text, "important"))
            {
                int bang = TrimEnd(valueStart, valueEnd - 1);
                if (bang > valueStart && Tokens[bang - 1].Kind == CssTokenKind.Delim && Tokens[bang - 1].Delim == '!')
                {
                    important = true;
                    valueEnd = TrimEnd(valueStart, bang - 1);
                }
            }
            return new CssDeclarationSyntax(name, valueStart, valueEnd, important);
        }

        private int TrimEnd(int start, int end)
        {
            while (end > start && Tokens[end - 1].Kind == CssTokenKind.Whitespace)
                end--;
            return end;
        }
    }
}

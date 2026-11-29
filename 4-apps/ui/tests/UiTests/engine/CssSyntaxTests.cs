using System.Globalization;
using OsNet.Ui.Css;

namespace OsNet.Ui.Tests;

/// <summary>CSS Syntax Level 3's tokenizer (§4) and parser (§5), the cases the spec's algorithms name.</summary>
public class CssSyntaxTests
{
    /// <summary>The tokens of <paramref name="css"/> in a compact form, without the end of input.</summary>
    private static string Tokens(string css)
    {
        string text = CssTokenizer.Preprocess(css);
        return string.Join(" ", CssTokenizer.Tokenize(text).SkipLast(1).Select(t => Describe(t, text)));
    }

    private static string Describe(CssToken t, string text)
    {
        string number = t.Number.ToString(CultureInfo.InvariantCulture);
        return t.Kind switch
        {
            CssTokenKind.Ident => $"ident({t.Value(text)})",
            CssTokenKind.Function => $"fn({t.Value(text)})",
            CssTokenKind.AtKeyword => $"at({t.Value(text)})",
            CssTokenKind.Hash => $"hash{(t.IsIdentifierHash ? "" : "?")}({t.Value(text)})",
            CssTokenKind.String => $"str({t.Value(text)})",
            CssTokenKind.Url => $"url({t.Value(text)})",
            CssTokenKind.Delim => $"'{t.Delim}'",
            CssTokenKind.Number => $"{(t.IsInteger ? "int" : "num")}({number})",
            CssTokenKind.Percentage => $"pct({number})",
            CssTokenKind.Dimension => $"dim({number}{t.Value(text)})",
            CssTokenKind.Whitespace => "_",
            CssTokenKind.Colon => ":",
            CssTokenKind.Semicolon => ";",
            CssTokenKind.Comma => ",",
            CssTokenKind.LeftBrace => "{",
            CssTokenKind.RightBrace => "}",
            CssTokenKind.LeftParenthesis => "(",
            CssTokenKind.RightParenthesis => ")",
            CssTokenKind.LeftSquare => "[",
            CssTokenKind.RightSquare => "]",
            _ => t.Kind.ToString(),
        };
    }

    [Theory]
    [InlineData("a-b _x -foo --custom", "ident(a-b) _ ident(_x) _ ident(-foo) _ ident(--custom)")]
    [InlineData("\\31 a \\41\\42  \\@x", "ident(1a) _ ident(AB) _ ident(@x)")]          // an escape takes one white space after it
    [InlineData("\\41\\42 \\@x", "ident(AB@x)")]
    [InlineData("é \\1F600", "ident(é) _ ident(😀)")]
    [InlineData("12 +3 -4.5 .5 1e3 1E-2 2e +.5e1", "int(12) _ int(3) _ num(-4.5) _ num(0.5) _ num(1000) _ num(0.01) _ dim(2e) _ num(5)")]
    [InlineData("10px 1.5em 50% -0 3e2px 1.e2", "dim(10px) _ dim(1.5em) _ pct(50) _ int(-0) _ dim(300px) _ int(1) '.' ident(e2)")]
    [InlineData("#main #1x #-a", "hash(main) _ hash?(1x) _ hash(-a)")]
    [InlineData("\"a b\" 'it''s' \"a\\\"b\" \"x\\\ny\"", "str(a b) _ str(it) str(s) _ str(a\"b) _ str(xy)")]
    [InlineData("\"open\nnext", "BadString _ ident(next)")]
    [InlineData("url(img.png) url( a\\)b ) url(\"q.png\") URL(x)", "url(img.png) _ url(a)b) _ fn(url) str(q.png) ) _ url(x)")]
    [InlineData("url(a b) x", "BadUrl _ ident(x)")]
    [InlineData("rgb(1,2) @media !important", "fn(rgb) int(1) , int(2) ) _ at(media) _ '!' ident(important)")]
    [InlineData("a/**/b /* x */ c", "ident(a) ident(b) _ _ ident(c)")]
    [InlineData("<!-- --> -->", "Cdo _ Cdc _ Cdc")]
    [InlineData("a{b:c;}[d]", "ident(a) { ident(b) : ident(c) ; } [ ident(d) ]")]
    [InlineData("\r\n\f a\0", "_ ident(a�)")]
    public void TokensAreTheSpecs(string css, string expected) => Assert.Equal(expected, Tokens(css));

    private static (CssSyntax Syntax, Diagnostics Diagnostics) Parse(string css)
    {
        var diagnostics = new Diagnostics();
        return (CssSyntax.ParseStyleSheet(css, "test.css", diagnostics), diagnostics);
    }

    private static string Range(CssSyntax syntax, int start, int end)
        => string.Join(" ", syntax.Tokens[start..end].Select(t => Describe(t, syntax.Text)));

    [Fact]
    public void RulesHaveTheirPreludesAndDeclarations()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("body { margin: 0 auto; color: red !important ; }\n.a > b, #c { --x: { 1 } ; width: calc(100% - 2px) }\n@import \"x.css\";\n@media (min-width: 600px) { p { } }");
        Assert.Equal(0, diagnostics.Count);
        Assert.Equal(4, syntax.Rules.Length);

        CssRuleSyntax body = syntax.Rules[0];
        Assert.Equal("ident(body) _", Range(syntax, body.PreludeStart, body.PreludeEnd));
        Assert.Equal(2, body.Declarations.Length);
        Assert.Equal("int(0) _ ident(auto)", Range(syntax, body.Declarations[0].ValueStart, body.Declarations[0].ValueEnd));
        Assert.Equal("ident(red)", Range(syntax, body.Declarations[1].ValueStart, body.Declarations[1].ValueEnd));
        Assert.True(body.Declarations[1].Important && !body.Declarations[0].Important);

        CssRuleSyntax second = syntax.Rules[1];
        Assert.Equal("--x", syntax.Value(second.Declarations[0].Name).ToString());
        Assert.Equal("{ _ int(1) _ }", Range(syntax, second.Declarations[0].ValueStart, second.Declarations[0].ValueEnd));
        Assert.Equal("fn(calc) pct(100) _ '-' _ dim(2px) )", Range(syntax, second.Declarations[1].ValueStart, second.Declarations[1].ValueEnd));

        Assert.Equal("import", syntax.Value(syntax.Rules[2].AtKeyword).ToString());
        Assert.Equal(-1, syntax.Rules[2].BlockStart);
        CssRuleSyntax media = syntax.Rules[3];
        Assert.Equal("_ ( ident(min-width) : _ dim(600px) ) _", Range(syntax, media.PreludeStart, media.PreludeEnd));
        Assert.Equal("_ ident(p) _ { _ } _", Range(syntax, media.BlockStart, media.BlockEnd));
    }

    [Fact]
    public void ErrorsAreRecoveredAsTheSpecSaysAndReportedWhere()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("p {\n  color red;\n  12px: x;\n  @nested;\n  width: 1px\n}\nh1 { a: (b; c) ; d: e }\ndangling");
        Assert.Equal(2, syntax.Rules.Length);
        Assert.Equal(["width"], syntax.Rules[0].Declarations.Select(d => syntax.Value(d.Name).ToString()));
        // ';' inside parentheses does not end the declaration: "a" keeps all of "(b; c)".
        Assert.Equal(["a", "d"], syntax.Rules[1].Declarations.Select(d => syntax.Value(d.Name).ToString()));
        Assert.Equal(
            [
                "test.css:2:3: warning: 'color' is not followed by ':': dropped",
                "test.css:3:3: warning: a declaration must start with a property name: dropped up to the next ';'",
                "test.css:4:3: warning: @nested inside a block: dropped",
                "test.css:8:1: warning: a rule without a block: dropped",
            ],
            Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString()));
    }

    [Fact]
    public void AnUnclosedBlockEndsWithTheInput()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("a { b { c: d } e: f");
        Assert.Single(syntax.Rules);
        // In a declaration list, "b { c: d } e: f" is one declaration without its ':'.
        Assert.Equal(1, diagnostics.Count);
        Assert.Equal("test.css:1:5: warning: 'b' is not followed by ':': dropped", diagnostics[0].ToString());
        Assert.Equal("_ ident(b) _ { _ ident(c) : _ ident(d) _ } _ ident(e) : _ ident(f)", Range(syntax, syntax.Rules[0].BlockStart, syntax.Rules[0].BlockEnd));
    }

    [Fact]
    public void AStyleAttributeIsADeclarationList()
    {
        var diagnostics = new Diagnostics();
        (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations("color: red; margin : 0 !IMPORTANT", "style", diagnostics);
        Assert.Equal(2, declarations.Length);
        Assert.True(declarations[1].Important);
        Assert.Equal("int(0)", Range(syntax, declarations[1].ValueStart, declarations[1].ValueEnd));
    }
}

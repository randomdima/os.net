using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Parsing;

namespace OsNet.Ui.Tests;

/// <summary>The property registry, typed values, shorthands and stylesheets of U1's subset (UI-Engine-Plan.md §4.4).</summary>
public class CssValueTests
{
    private readonly AtomTable _atoms = new AtomTable();

    private (CssDeclaration[] Declarations, Diagnostics Diagnostics) Declarations(string css)
    {
        var diagnostics = new Diagnostics();
        return (CssStyleSheet.ParseStyleAttribute(css, "style", _atoms, diagnostics), diagnostics);
    }

    /// <summary>The declarations of <paramref name="css"/> as "property=value" in order, failing on any diagnostic.</summary>
    private string Values(string css)
    {
        (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations(css);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        return string.Join(" ", declarations.Select(d => $"{CssProperties.Name(d.Property)}={Show(d.Value)}"));
    }

    private string Show(CssValue value) => value.Kind switch
    {
        CssValueKind.Keyword => _atoms.Name(value.Keyword),
        CssValueKind.FontFamilies => string.Join(",", ((FontFamily[])value.Data!).Select(f => f.IsGeneric ? "<" + f.Name + ">" : f.Name)),
        CssValueKind.LinearGradient => Gradient((LinearGradient)value.Data!),
        _ => value.ToString(),
    };

    private string Gradient(LinearGradient g)
        => $"lg({(g.Corner != GradientCorner.None ? g.Corner.ToString() : g.AngleDegrees + "deg")}|{string.Join("|", g.Stops.Select(s => Show(s.Color) + (s.Position.Kind == CssValueKind.None ? "" : " " + Show(s.Position))))})";

    [Fact]
    public void EveryInitialValueParsesWithItsOwnGrammar()
    {
        for (int i = 0; i < CssProperties.Count; i++)
        {
            var property = (CssProperty)i;
            (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations($"{CssProperties.Name(property)}: {CssProperties.InitialText(property)}");
            Assert.True(diagnostics.Count == 0, $"{CssProperties.Name(property)}: {(diagnostics.Count > 0 ? diagnostics[0].ToString() : "")}");
            Assert.Equal(property, Assert.Single(declarations).Property);
        }
        Assert.True(CssProperties.IsInherited(CssProperty.Color) && !CssProperties.IsInherited(CssProperty.MarginTop));
        Assert.Equal(CssGroup.Flex, CssProperties.Group(CssProperty.FlexGrow));
    }

    [Theory]
    [InlineData("width: 120px; height: 50%; margin-left: -1.5em; top: 2rem; left: 10vw; bottom: 0; min-height: 5vh",
                "width=120px height=50% margin-left=-1.5em top=2rem left=10vw bottom=0px min-height=5vh")]
    [InlineData("width: auto; max-width: none; z-index: -3; order: 2; flex-grow: 0.5; opacity: 50%; line-height: 1.5",
                "width=auto max-width=none z-index=-3 order=2 flex-grow=0.5 opacity=0.5 line-height=1.5")]
    [InlineData("display: INLINE-block; position: absolute; white-space: pre; vertical-align: -2px; border-top-width: thick",
                "display=inline-block position=absolute white-space=pre vertical-align=-2px border-top-width=thick")]
    [InlineData("color: #F00; background-color: #11223344; border-top-color: #abcd; text-decoration-color: rebeccapurple",
                "color=#ff0000ff background-color=#11223344 border-top-color=#aabbccdd text-decoration-color=#663399ff")]
    [InlineData("color: rgb(255, 128, 0); background-color: rgb(100% 0% 0% / 25%); border-top-color: rgba(0,0,255,.5)",
                "color=#ff8000ff background-color=#ff000040 border-top-color=#0000ff80")]
    [InlineData("color: hsl(120, 100%, 25%); background-color: hsl(0.5turn 50% 50%); border-top-color: transparent; text-decoration-color: currentColor",
                "color=#008000ff background-color=#40bfbfff border-top-color=#00000000 text-decoration-color=currentcolor")]
    [InlineData("font-family: \"Liberation Sans\", Liberation Mono, sans-serif; font-weight: 700; font-size: x-large",
                "font-family=Liberation Sans,Liberation Mono,<sans-serif> font-weight=700 font-size=x-large")]
    [InlineData("text-decoration-line: underline line-through; flex-basis: content; row-gap: normal",
                "text-decoration-line=5 flex-basis=content row-gap=normal")]
    [InlineData("background-image: linear-gradient(to right, #1f4e79, #00a3ad 80%)",
                "background-image=lg(90deg|#1f4e79ff|#00a3adff 80%)")]
    [InlineData("background-image: linear-gradient(45deg, red 0 20px, blue)",
                "background-image=lg(45deg|#ff0000ff 0px|#ff0000ff 20px|#0000ffff)")]
    [InlineData("background-image: linear-gradient(to top left, red, blue)", "background-image=lg(TopLeft|#ff0000ff|#0000ffff)")]
    public void LonghandsParseIntoTypedValues(string css, string expected) => Assert.Equal(expected, Values(css));

    [Theory]
    [InlineData("margin: 1px 2px 3px", "margin-top=1px margin-right=2px margin-bottom=3px margin-left=2px")]
    [InlineData("padding: 4px", "padding-top=4px padding-right=4px padding-bottom=4px padding-left=4px")]
    [InlineData("border-radius: 1px 2px", "border-top-left-radius=1px border-top-right-radius=2px border-bottom-right-radius=1px border-bottom-left-radius=2px")]
    [InlineData("border-top: solid 2px #000", "border-top-width=2px border-top-style=solid border-top-color=#000000ff")]
    [InlineData("border-left: dashed", "border-left-width=initial border-left-style=dashed border-left-color=initial")]
    [InlineData("overflow: hidden; gap: 4px 8px", "overflow-x=hidden overflow-y=hidden row-gap=4px column-gap=8px")]
    [InlineData("flex: 1", "flex-grow=1 flex-shrink=1 flex-basis=0px")]
    [InlineData("flex: 2 3 10%", "flex-grow=2 flex-shrink=3 flex-basis=10%")]
    [InlineData("flex: none", "flex-grow=0 flex-shrink=0 flex-basis=auto")]
    [InlineData("flex: 30px", "flex-grow=1 flex-shrink=1 flex-basis=30px")]
    [InlineData("flex-flow: wrap column", "flex-direction=column flex-wrap=wrap")]
    [InlineData("background: linear-gradient(red, blue) #fff", "background-color=#ffffffff background-image=lg(180deg|#ff0000ff|#0000ffff)")]
    [InlineData("text-decoration: underline red", "text-decoration-line=1 text-decoration-color=#ff0000ff")]
    [InlineData("font: italic bold 14px/1.5 \"Liberation Mono\", monospace",
                "font-style=italic font-weight=bold font-size=14px line-height=1.5 font-family=Liberation Mono,<monospace>")]
    [InlineData("font: 12px sans-serif", "font-style=initial font-weight=initial font-size=12px line-height=initial font-family=<sans-serif>")]
    public void ShorthandsExpandIntoTheirLonghands(string css, string expected) => Assert.Equal(expected, Values(css));

    [Fact]
    public void BorderSetsEverySide()
    {
        string values = Values("border: 1px solid #d1d5db");
        Assert.Equal(12, values.Split(' ').Length);
        Assert.Contains("border-left-color=#d1d5dbff", values);
        Assert.Contains("border-bottom-style=solid", values);
    }

    [Fact]
    public void VarAndWideKeywordsWaitForTheCascade()
    {
        (CssDeclaration[] declarations, _) = Declarations("--accent: #2e6da4 ; color: var(--accent); margin: 0 var(--gap, 4px); width: inherit; height: unset; top: initial");
        Assert.True(declarations[0].IsCustom);
        Assert.Equal("--accent", _atoms.Name(declarations[0].CustomName));
        Assert.Equal("#2e6da4", declarations[0].CustomText);
        Assert.Equal(CssValueKind.Unresolved, declarations[1].Value.Kind);
        Assert.Equal("var(--accent)", ((UnresolvedValue)declarations[1].Value.Data!).Text);
        var margin = declarations.Where(d => d.Property is CssProperty.MarginTop or CssProperty.MarginLeft).ToArray();
        Assert.Equal(2, margin.Length);
        Assert.All(margin, d => Assert.Equal(CssProperties.FindShorthand("margin"), ((UnresolvedValue)d.Value.Data!).Shorthand));
        Assert.Equal([CssValueKind.Inherit, CssValueKind.Unset, CssValueKind.Initial], declarations[^3..].Select(d => d.Value.Kind));
    }

    [Theory]
    [InlineData("width: -4px", "style:1:8: warning: invalid value for 'width': a negative value is not allowed here; ignored")]
    [InlineData("width: 10pt", "style:1:8: warning: invalid value for 'width': the unit 'pt' is not supported (px, em, rem, vw, vh); ignored")]
    [InlineData("display: grid", "style:1:10: warning: invalid value for 'display': 'grid' is not a valid keyword here; ignored")]
    [InlineData("box-shadow: none", "style:1:1: warning: 'box-shadow' is not a property the engine supports (UI-Plan.md §4.5); ignored")]
    [InlineData("color: #12345", "style:1:8: warning: invalid value for 'color': a hex colour has 3, 4, 6 or 8 digits; ignored")]
    [InlineData("margin: 1px 2px 3px 4px 5px", "style:1:25: warning: invalid value for 'margin': one to four values; ignored")]
    [InlineData("border: 1px 2px", "style:1:13: warning: invalid value for 'border': '2px' fits none of the shorthand's properties, or one given twice; ignored")]
    [InlineData("background-image: linear-gradient(red)", "style:1:19: warning: invalid value for 'background-image': a gradient needs two colour stops; ignored")]
    public void InvalidValuesAreDroppedWithAReason(string css, string message)
    {
        (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations(css);
        Assert.Empty(declarations);
        Assert.Equal(message, diagnostics[0].ToString());
    }

    [Fact]
    public void StyleSheetsKeepRulesInOrderAndReportWhatTheyDrop()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("@media print { p { } }\na:indeterminate { color: red }\n.a, #b > c { margin: 0; color: blue !important }\np { width: 1px }",
            "page.css", CssOrigin.Author, _atoms, diagnostics);
        Assert.Equal(2, sheet.Rules.Length);
        Assert.Equal([0, 1], sheet.Rules.Select(r => r.Order));
        Assert.Equal(2, sheet.Rules[0].Selectors.Length);
        Assert.Equal(5, sheet.Rules[0].Declarations.Length);
        Assert.True(sheet.Rules[0].Declarations[^1].Important);
        Assert.Equal("page.css:3:1", sheet.Rules[0].Location.ToString());
        Assert.Equal(
            ["page.css:1:1: warning: @media is not supported in U1; ignored",
             "page.css:2:3: warning: ':indeterminate' is not a pseudo-class the engine knows; the rule is dropped"],
            Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString()));
    }

    [Fact]
    public void TheUserAgentStyleSheetIsInTheSubset()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = UserAgentStyleSheet.Parse(_atoms, diagnostics);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        Assert.True(sheet.Rules.Length > 20);
        Assert.Equal(CssOrigin.UserAgent, sheet.Origin);
    }

    public static TheoryData<string> Pages => MarkupParserTests.Pages;

    /// <summary>Every reference page's stylesheet is inside U1's subset: nothing in it is dropped.</summary>
    [Theory]
    [MemberData(nameof(Pages))]
    public void ReferencePageStyleSheetsAreInTheSubset(string page)
    {
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(File.ReadAllText(Repository.Path("tests", "ui-reference", "pages", page + ".html")), page + ".html", _atoms, diagnostics)!;
        Element head = document.DocumentElement!.FirstElementChild!;
        for (Element element = head.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, page + ".html <style>", CssOrigin.Author, _atoms, diagnostics);
        }
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
    }
}

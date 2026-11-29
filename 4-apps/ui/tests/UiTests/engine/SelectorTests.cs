using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Parsing;

namespace OsNet.Ui.Tests;

/// <summary>U1's selectors (UI-Plan.md §4.5): parsing, specificity, the ancestor atoms, and matching on a parsed document.</summary>
public class SelectorTests
{
    private const string Page = """
        <html><body>
        <div id="panel" class="panel active">
          <h2 class="title">Display</h2>
          <div class="setting" data-state="off"><span class="name">Night light</span><span class="value">Off</span></div>
          <div class="setting" data-state="on" lang="en-GB"><span class="name">Refresh</span><span class="value">60 Hz</span></div>
          <p class="note"></p>
        </div>
        <section><div class="setting"><span class="value">outside</span></div></section>
        </body></html>
        """;

    private readonly AtomTable _atoms = new AtomTable();
    private readonly Document _document;

    public SelectorTests()
    {
        var diagnostics = new Diagnostics();
        _document = MarkupParser.Parse(Page, "page.html", _atoms, diagnostics)!;
    }

    private Selector[] Parse(string selectors, Diagnostics diagnostics = null)
    {
        CssSyntax syntax = CssSyntax.ParseStyleSheet(selectors + " {}", "test.css", new Diagnostics());
        CssRuleSyntax rule = syntax.Rules[0];
        return SelectorParser.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, _atoms, diagnostics ?? new Diagnostics());
    }

    /// <summary>What the selector matches, each element as its tag and its first class (or text), in document order.</summary>
    private string Matching(string selector)
    {
        Selector parsed = Assert.Single(Parse(selector));
        var found = new List<string>();
        void Walk(Element element)
        {
            if (parsed.Matches(element))
                found.Add(_atoms.Name(element.Tag) + (element.Classes.Length > 0 ? "." + _atoms.Name(element.Classes[0]) : "")
                          + (element.FirstChild is TextNode { Data: var text } && element.FirstElementChild == null ? $"({text})" : ""));
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                Walk(child);
        }
        Walk(_document.DocumentElement!);
        return string.Join(" ", found);
    }

    [Theory]
    [InlineData("span", "span.name(Night light) span.value(Off) span.name(Refresh) span.value(60 Hz) span.value(outside)")]
    [InlineData("#panel", "div.panel")]
    [InlineData(".panel.active > .setting .value", "span.value(Off) span.value(60 Hz)")]
    [InlineData("#panel .value", "span.value(Off) span.value(60 Hz)")]
    [InlineData("div > span:first-child", "span.name(Night light) span.name(Refresh) span.value(outside)")]
    [InlineData(".setting[data-state=\"off\"] .value", "span.value(Off)")]
    [InlineData("[data-state] > :last-child", "span.value(Off) span.value(60 Hz)")]
    [InlineData("[DATA-STATE=ON i]", "div.setting")]
    [InlineData("[lang|=en]", "div.setting")]
    [InlineData("[class~=active]", "div.panel")]
    [InlineData("[class^=pan][class$=ive][class*=\"l a\"]", "div.panel")]
    [InlineData("h2 + .setting", "div.setting")]
    [InlineData("h2 ~ div", "div.setting div.setting")]
    [InlineData(".setting + .setting .name", "span.name(Refresh)")]
    [InlineData("p:empty", "p.note")]
    [InlineData(":root", "html")]
    [InlineData("section :only-child", "div.setting span.value(outside)")]
    [InlineData("div:last-of-type", "div.panel div.setting div.setting")]
    [InlineData("body * .value", "span.value(Off) span.value(60 Hz) span.value(outside)")]   // backtracks past the first candidate ancestor
    [InlineData("DIV#panel", "div.panel")]
    public void SelectorsMatchWhatCssSays(string selector, string expected) => Assert.Equal(expected, Matching(selector));

    [Fact]
    public void SpecificityAncestorsAndSubjectKeys()
    {
        Selector[] list = Parse("#a .b > c, div, *, .x:first-child[y]");
        Assert.Equal(4, list.Length);
        Assert.Equal(1 << 20 | 1 << 10 | 1, list[0].Specificity);
        Assert.Equal(1, list[1].Specificity);
        Assert.Equal(0, list[2].Specificity);
        Assert.Equal(3 << 10, list[3].Specificity);
        Assert.Equal([_atoms.Find("b"), _atoms.Find("a")], list[0].AncestorAtoms);
        Assert.Equal(SimpleSelectorKind.Type, list[0].SubjectKey!.Value.Kind);
        Assert.Null(list[2].SubjectKey);
        Assert.Equal(SimpleSelectorKind.Class, list[3].SubjectKey!.Value.Kind);
        Assert.Empty(Parse("a + b ~ c")![0].AncestorAtoms);                 // siblings are not ancestors
    }

    [Theory]
    [InlineData("a:indeterminate", "test.css:1:3: warning: ':indeterminate' is not a pseudo-class the engine knows; the rule is dropped")]
    [InlineData("a::before", "test.css:1:2: warning: pseudo-elements are not supported; the rule is dropped")]
    [InlineData("a:nth-child(2)", "test.css:1:3: warning: ':nth-child()' is not supported in U1; the rule is dropped")]
    [InlineData("a, , b", "test.css:1:4: warning: a selector is missing; the rule is dropped")]
    [InlineData("a $ b", "test.css:1:3: warning: a selector was expected here; the rule is dropped")]
    [InlineData("a >", "test.css:1:3: warning: a combinator with no selector after it; the rule is dropped")]
    [InlineData("#1x", "test.css:1:1: warning: '#1x' is not a valid id selector; the rule is dropped")]
    [InlineData("[a=]", "test.css:1:4: warning: an attribute selector's value must be a name or a string; the rule is dropped")]
    [InlineData("ns|a", "test.css:1:3: warning: namespaces in selectors are not supported; the rule is dropped")]
    [InlineData("a:unknown", "test.css:1:3: warning: ':unknown' is not a pseudo-class the engine knows; the rule is dropped")]
    public void AnInvalidSelectorDropsItsRuleAndSaysWhere(string selector, string message)
    {
        var diagnostics = new Diagnostics();
        Assert.Null(Parse(selector, diagnostics));
        Assert.Equal(message, Assert.Single(Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString())));
    }
}

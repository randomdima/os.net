using System.Text.Json;
using OsNet.Ui.Dom;
using OsNet.Ui.Parsing;

namespace OsNet.Ui.Tests;

/// <summary>The strict markup parser (UI-Engine-Plan.md §4.3): what it accepts, what it refuses and where, and its trees against Chromium's.</summary>
public class MarkupParserTests
{
    private static (Document Document, Diagnostics Diagnostics) Parse(string markup)
    {
        var diagnostics = new Diagnostics();
        return (MarkupParser.Parse(markup, "test.html", new AtomTable(), diagnostics), diagnostics);
    }

    private static Document Accept(string markup)
    {
        (Document document, Diagnostics diagnostics) = Parse(markup);
        Assert.True(document != null, diagnostics.Count > 0 ? diagnostics[0].ToString() : "no document");
        return document;
    }

    private static Element Body(Document document) => document.DocumentElement!.FirstElementChild!.NextElementSibling!;

    private const string Head = "<!DOCTYPE html>\n<html><head><title>t</title></head><body>";
    private const string Tail = "</body></html>\n";

    [Fact]
    public void AWellFormedPageBecomesItsTree()
    {
        Document document = Accept(Head + "<div id=\"main\" class=\"a b\"><p>One <b>two</b></p><img src=\"x.png\" alt=\"\"><br/></div>" + Tail);
        Assert.True(document.HasDoctype);
        Element div = Body(document).FirstElementChild!;
        Assert.Equal(KnownAtoms.Div, div.Tag);
        Assert.Equal(document.Atoms.Find("main"), div.Id);
        Assert.Equal(2, div.Classes.Length);
        Element p = div.FirstElementChild!;
        Assert.Equal("One ", ((TextNode)p.FirstChild!).Data);
        Assert.Equal("two", ((TextNode)p.LastChild!.As<Element>().FirstChild!).Data);
        Element img = p.NextElementSibling!;
        Assert.Equal(KnownAtoms.Img, img.Tag);
        Assert.Null(img.FirstChild);
        Assert.Equal("", img.GetAttribute(KnownAtoms.Alt));
        Assert.Equal(KnownAtoms.Br, img.NextElementSibling!.Tag);
    }

    [Fact]
    public void ReferencesLineBreaksAndRawTextDecodeAsHtmlDoes()
    {
        Document document = Accept(Head + "<p title=\"a&amp;b\">x &lt; y &#215; &#x1F600; &notin; a & b</p>\r\n<pre>\nkept\r\n</pre>"
                                   + "<style>p > b { content: \"</b>&amp;\" }</style>" + Tail);
        Element p = Body(document).FirstElementChild!;
        Assert.Equal("a&b", p.GetAttribute(document.Atoms.Find("title")));
        Assert.Equal("x < y × 😀 ∉ a & b", ((TextNode)p.FirstChild!).Data);
        Assert.Equal("\n", ((TextNode)p.NextSibling!).Data);                   // CR LF becomes LF
        Element pre = p.NextElementSibling!;
        Assert.Equal("kept\n", ((TextNode)pre.FirstChild!).Data);               // the line break after <pre> is dropped
        Element style = pre.NextElementSibling!;
        Assert.Equal("p > b { content: \"</b>&amp;\" }", ((TextNode)style.FirstChild!).Data);   // raw text: no tags, no references
        Assert.Equal(KnownAtoms.Title, document.DocumentElement!.FirstElementChild!.FirstElementChild!.Tag);
    }

    [Fact]
    public void NamesFoldToLowerCaseAndUnknownElementsAreWarnedAbout()
    {
        (Document document, Diagnostics diagnostics) = Parse("<HTML><Body><DIV CLASS=\"x\"></div><my-widget></my-widget><script>let a = 1 < 2;</script></body></html>");
        Assert.NotNull(document);
        Element div = document.DocumentElement!.FirstElementChild!.FirstElementChild!;
        Assert.Equal(KnownAtoms.Div, div.Tag);
        Assert.Equal("x", div.GetAttribute(KnownAtoms.Class));
        Assert.Equal(2, diagnostics.Count);
        Assert.Equal(0, diagnostics.Errors);
        Assert.Equal("test.html:1:34: warning: <my-widget> is not an element the engine knows; it is laid out as a plain element", diagnostics[0].ToString());
        Assert.StartsWith("test.html:1:57: warning: <script> never runs", diagnostics[1].ToString());
    }

    [Theory]
    [InlineData("<html><body><div></span></body></html>", "1:18", "</span> closes <div>")]
    [InlineData("<html><body><div>\n<p>\n</body></html>", "3:1", "</body> closes <p>")]
    [InlineData("<html><body>\n  <div>", "2:8", "<div> is not closed")]
    [InlineData("<html><body><div class=x></div></body></html>", "1:24", "the value of 'class' must be quoted")]
    [InlineData("<html><body><div id=\"a\" id=\"b\"></div></body></html>", "1:25", "attribute 'id' given twice")]
    [InlineData("<html><body><div id=\"a\"class=\"b\"></div></body></html>", "1:24", "attributes must be separated by white space")]
    [InlineData("<html><body><div/></body></html>", "1:13", "<div/>: only void elements may close themselves")]
    [InlineData("<html><body><br></br></body></html>", "1:17", "</br>: a void element has no end tag")]
    [InlineData("<html><body>a &copy b</body></html>", "1:15", "character reference '&copy' needs a closing ';'")]
    [InlineData("<html><body>&nosuch;</body></html>", "1:13", "unknown character reference '&nosuch;'")]
    [InlineData("<html><body>&#xD800;</body></html>", "1:13", "character reference to U+D800, which is not a character")]
    [InlineData("<html><body>1 < 2</body></html>", "1:15", "'<' starts no tag; write &lt; for the character")]
    [InlineData("<html></html><p></p>", "1:14", "a second element outside the root element")]
    [InlineData("hello <html></html>", "1:1", "text outside the root element")]
    [InlineData("<html><!-- open", "1:7", "comment not closed with -->")]
    [InlineData("<html><body><style>p {}</body></html>", "1:13", "<style> is not closed")]
    [InlineData("<html></html><!DOCTYPE html>", "1:14", "only <!DOCTYPE html> may start with <!, once, before the root element")]
    [InlineData("", "1:1", "no root element")]
    public void MalformedMarkupIsRefusedWhereItGoesWrong(string markup, string at, string message)
    {
        (Document document, Diagnostics diagnostics) = Parse(markup);
        Assert.Null(document);
        Assert.Equal(1, diagnostics.Errors);
        Assert.Equal($"test.html:{at}: error: {message}", diagnostics[0].ToString());
    }

    public static TheoryData<string> Pages => new TheoryData<string>(
        Directory.GetFiles(Repository.Path("4-apps/ui/tests/reference/pages"), "*.html").Select(Path.GetFileNameWithoutExtension).Order());

    /// <summary>
    /// Each reference page parses without a diagnostic into the tree Chromium built: the same elements by path, and the
    /// same text, in document order. White-space-only text is left out: HTML5's tree builder moves some of it (between
    /// &lt;/head&gt; and &lt;body&gt;, after &lt;/body&gt;) where nothing renders it either way.
    /// </summary>
    [Theory]
    [MemberData(nameof(Pages))]
    public void ReferencePagesParseIntoChromiumsTree(string page)
    {
        string path = Repository.Path("4-apps/ui/tests/reference/pages", page + ".html");
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(File.ReadAllText(path), page + ".html", new AtomTable(), diagnostics);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);

        var ours = new List<string>();
        Walk(document.DocumentElement!, "html:0", ours);
        var chromiums = new List<string>();
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/expected", page + ".json")));
        foreach (JsonElement node in reference.RootElement.GetProperty("nodes").EnumerateArray())
        {
            string nodePath = node.GetProperty("path").GetString()!;
            chromiums.Add(node.TryGetProperty("text", out JsonElement text) ? nodePath[..nodePath.LastIndexOf(">#text:", StringComparison.Ordinal)] + " " + JsonSerializer.Serialize(text.GetString()) : nodePath);
        }
        Assert.Equal(chromiums, ours);
    }

    private static void Walk(Element element, string path, List<string> nodes)
    {
        nodes.Add(path);
        var counts = new Dictionary<int, int>();
        AtomTable atoms = element.Document.Atoms;
        bool textCounts = element.Tag is not (KnownAtoms.Style or KnownAtoms.Script or KnownAtoms.Title);
        for (Node child = element.FirstChild; child != null; child = child.NextSibling)
        {
            if (child is Element e)
            {
                counts[e.Tag] = counts.GetValueOrDefault(e.Tag) + 1;
                Walk(e, $"{path}>{atoms.Name(e.Tag)}:{counts[e.Tag] - 1}", nodes);
            }
            else if (child is TextNode text && textCounts && text.Data.Any(c => !char.IsWhiteSpace(c)))
                nodes.Add(path + " " + JsonSerializer.Serialize(text.Data));
        }
    }
}

internal static class NodeExtensions
{
    public static T As<T>(this Node node) where T : Node => (T)node;
}

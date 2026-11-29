using System.Text.Json;
using OsNet.Ui.Dom;
using OsNet.Ui.Images;
using OsNet.Ui.Layout;
using OsNet.Ui.Paint;

namespace OsNet.Ui.Tests;

/// <summary>
/// The change paths (Interaction-Plan.md U3.0): after a mutation, <see cref="DocumentView"/> redoes only what it needs,
/// and its display list equals a full pass over the same mutated document.
/// </summary>
[Collection(TextPorts.Collection)]
public class IncrementalTests
{
    public static TheoryData<string> Pages => PaintTests.Pages;

    /// <summary>A reference page in a view, brought up to date once at the reference viewport.</summary>
    internal static (DocumentView View, float Width, float Height) View(string page)
    {
        (Document document, Style.StyleEngine style, _, Diagnostics diagnostics) = StyleTests.Style(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/expected", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var images = new ImageStore();
        images.LoadAsync(document, Repository.Path("4-apps/ui/tests/reference/pages", page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var view = new DocumentView(document, style, new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images });
        (float width, float height) = (viewport[0].GetSingle(), viewport[1].GetSingle());
        Assert.Equal(ViewChange.LaidOut, view.Update(width, height));
        return (view, width, height);
    }

    private static string Dump(DocumentView view) => DisplayListDump.Write(view.List, TextPorts.Vendored);

    /// <summary>Every third element, by document order: a spread of boxes, texts and nesting depths.</summary>
    private static List<Element> Targets(Document document)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where((_, i) => i % 3 == 1).ToList();

    /// <summary>Adds <paramref name="declarations"/> after the element's own inline style, which stays in effect.</summary>
    private static void SetStyle(Element element, string declarations)
    {
        int style = element.Document.Atoms.Intern("style");
        string own = element.GetAttribute(style);
        element.SetAttribute(style, string.IsNullOrEmpty(own) ? declarations : own + "; " + declarations);
    }

    /// <summary>The mutation applied to one view incrementally and to a fresh one before its first pass; both lists must match.</summary>
    private static void AssertEqualsFullPass(string page, Action<Document> mutate, ViewChange expected)
    {
        (DocumentView incremental, float width, float height) = View(page);
        mutate(incremental.Document);
        Assert.Equal(expected, incremental.Update(width, height));
        (DocumentView full, _, _) = ViewMutated(page, mutate);
        Assert.Equal(Dump(full), Dump(incremental));
    }

    private static (DocumentView, float, float) ViewMutated(string page, Action<Document> mutate)
    {
        (Document document, Style.StyleEngine style, _, Diagnostics diagnostics) = StyleTests.Style(page);
        mutate(document);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/expected", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var images = new ImageStore();
        images.LoadAsync(document, Repository.Path("4-apps/ui/tests/reference/pages", page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var view = new DocumentView(document, style, new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images });
        view.Update(viewport[0].GetSingle(), viewport[1].GetSingle());
        return (view, viewport[0].GetSingle(), viewport[1].GetSingle());
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void PaintOnlyChangesRepaintWithoutLayoutAndMatchAFullPass(string page)
        => AssertEqualsFullPass(page, document =>
        {
            foreach (Element element in Targets(document))
                SetStyle(element, "background-color: #12ab34; border-top-color: #fe0000; color: #0000c8; opacity: 0.5; border-top-left-radius: 3px");
        }, ViewChange.Repainted);

    [Theory]
    [MemberData(nameof(Pages))]
    public void LayoutChangesLayOutAgainAndMatchAFullPass(string page)
        => AssertEqualsFullPass(page, document =>
        {
            foreach (Element element in Targets(document))
                SetStyle(element, "padding-left: 3px; color: #0000c8");
        }, ViewChange.LaidOut);

    [Fact]
    public void AnInheritedColourReachesTextAndAnonymousBoxesWithoutLayout()
        => AssertEqualsFullPass("02-text", document => SetStyle(document.DocumentElement!, "color: #c80000"), ViewChange.Repainted);

    [Fact]
    public void ATextChangeLaysOutAgain()
        => AssertEqualsFullPass("02-text", document =>
        {
            TextNode text = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element.FirstChild).OfType<TextNode>().First(t => t.Data.Trim().Length > 0);
            text.Data += " and more";
        }, ViewChange.LaidOut);

    [Fact]
    public void NothingDirtyOrTheSameValuesAgainCostNothing()
    {
        (DocumentView view, float width, float height) = View("04-panel");
        string before = Dump(view);
        Assert.Equal(ViewChange.None, view.Update(width, height));
        Element element = Targets(view.Document)[3];
        SetStyle(element, "");                                 // restyled, to the values it had
        Assert.Equal(ViewChange.None, view.Update(width, height));
        Assert.Equal(before, Dump(view));
    }

    [Fact]
    public void ANewViewportSizeLaysOutAgain()
    {
        (DocumentView view, float width, float height) = View("03-flex");
        Assert.Equal(ViewChange.LaidOut, view.Update(width - 100, height));
        Assert.Equal(ViewChange.None, view.Update(width - 100, height));
    }
}

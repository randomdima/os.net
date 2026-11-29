using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Layout;
using OsNet.Ui.Paint;
using OsNet.Ui.Parsing;
using OsNet.Ui.Style;

namespace OsNet.Ui.Tests;

/// <summary>Hit testing (Interaction-Plan.md §4.3): the topmost region in paint order holding a point, clipped as it is painted.</summary>
[Collection(TextPorts.Collection)]
public class HitTestTests
{
    /// <summary>A document from markup, styled, laid out at 400×300 and painted.</summary>
    internal static (Document Document, DocumentView View) Page(string markup, Action<DocumentView> before = null)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(markup, "test.html", atoms, diagnostics)!;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, "test.html", CssOrigin.Author, atoms, diagnostics));
        }
        Assert.True(diagnostics.Errors == 0, string.Join("\n", diagnostics));
        var view = new DocumentView(document, new StyleEngine(atoms, sheets, 400, 300, diagnostics), new LayoutEngine(TextPorts.Vendored, diagnostics));
        before?.Invoke(view);
        view.Update(400, 300);
        return (document, view);
    }

    internal static Element ById(Document document, string id)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Single(e => e.Id == document.Atoms.Intern(id));

    private static (int X, int Y) Middle(LayoutRect box) => ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);

    [Fact]
    public void ThePointFindsTheDeepestBoxThatHoldsIt()
    {
        (Document document, LayoutEngine engine) = LayoutTests.Layout("01-boxes");
        var list = new DisplayList();
        new Painter(engine).Paint(list);
        Element html = document.DocumentElement!;
        Element body = html.FirstElementChild!.NextElementSibling!;
        Element fixedBox = body.FirstElementChild!;
        Element boxed = fixedBox.NextElementSibling!.NextElementSibling!;
        Element inner = boxed.FirstElementChild!;

        (int x, int y) = Middle(engine.BoxOf(fixedBox));
        Assert.Same(fixedBox, list.HitTest(x, y).Element);
        (x, y) = Middle(engine.BoxOf(inner));
        Assert.Same(inner, list.HitTest(x, y).Element);
        LayoutRect boxedBox = engine.BoxOf(boxed);
        Assert.Same(boxed, list.HitTest(boxedBox.X / 64 + 1, boxedBox.Y / 64 + 1).Element);     // its padding, outside the inner box
        Assert.Same(html, list.HitTest(2, 2).Element);                                         // in the body's margin

        Element relative = body.FirstElementChild!;
        while (relative.NextElementSibling is { } next)
            relative = next;
        LayoutRect moved = engine.BoxOf(relative);
        Assert.Same(relative, list.HitTest(moved.X / 64 + 2, moved.Y / 64 + 2).Element);
        Assert.NotSame(relative, list.HitTest(moved.X / 64 - 1, moved.Y / 64 + 2).Element);    // where it would be unmoved, 30 px left
    }

    [Fact]
    public void StackingOrderClipsAndPointerEventsDecideWhatIsHit()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; }
            .layer { position: absolute; top: 0; width: 100px; height: 100px; }
            #high { left: 0; z-index: 2; }
            #low { left: 50px; z-index: 1; }
            #clip { position: absolute; top: 150px; left: 0; width: 50px; height: 50px; overflow: hidden; }
            #wide { width: 200px; height: 20px; }
            #glass { position: absolute; top: 150px; left: 200px; width: 100px; height: 100px; pointer-events: none; }
            #ghost { position: absolute; top: 150px; left: 300px; width: 50px; height: 50px; visibility: hidden; }
            #under { position: absolute; top: 150px; left: 200px; width: 150px; height: 100px; z-index: -1; }
            </style></head>
            <body><div class="layer" id="high"></div><div class="layer" id="low"></div>
            <div id="clip"><div id="wide"></div></div><div id="under"></div><div id="glass"></div><div id="ghost"></div></body></html>
            """);
        DisplayList list = view.List;
        Assert.Same(ById(document, "high"), list.HitTest(75, 50).Element);          // both cover it: the higher z-index wins, though earlier
        Assert.Same(ById(document, "low"), list.HitTest(120, 50).Element);
        Assert.Same(ById(document, "wide"), list.HitTest(40, 155).Element);
        Assert.NotSame(ById(document, "wide"), list.HitTest(100, 155).Element);     // outside its parent's overflow clip
        Assert.Same(ById(document, "under"), list.HitTest(250, 200).Element);       // through pointer-events: none
        Assert.Same(ById(document, "under"), list.HitTest(310, 160).Element);       // and through a hidden box
    }

    [Fact]
    public void TextIsHitAsItsElementAndSaysSo()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } p { margin: 0; width: 300px; }</style></head>
            <body><p id="p">Words <span id="s">in a span</span></p></body></html>
            """);
        HitResult overText = view.List.HitTest(5, 8);
        Assert.Same(ById(document, "p"), overText.Element);
        Assert.True(overText.OverText);
        HitResult past = view.List.HitTest(290, 8);
        Assert.Same(ById(document, "p"), past.Element);
        Assert.False(past.OverText);
        LayoutRect span = view.Layout.BoxOf(ById(document, "s"));
        Assert.Same(ById(document, "s"), view.List.HitTest(span.X / 64 + 3, 8).Element);
    }

    [Fact]
    public void ATransformedBoxIsHitWhereItIsDrawn()
    {
        (Document document, DocumentView view) = Page("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } #bar { margin: 100px 0 0 100px; width: 200px; height: 20px; transform: rotate(90deg); }</style></head>
            <body><div id="bar"></div></body></html>
            """);
        Element bar = ById(document, "bar");
        // 200 x 20 at (100, 100), turned about its centre (200, 110): it now stands from y 10 to 210 at x 190 to 210.
        Assert.Same(bar, view.List.HitTest(200, 30).Element);
        Assert.NotSame(bar, view.List.HitTest(120, 110).Element);
    }
}

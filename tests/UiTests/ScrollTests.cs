using OsNet.Ui.Dom;

namespace OsNet.Ui.Tests;

/// <summary>Scrolling (Interaction-Plan.md U3.3): offsets apart from layout, the wheel and keys, scrolling into view.</summary>
[Collection(TextPorts.Collection)]
public class ScrollTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        #box { width: 200px; height: 100px; overflow: auto; }
        .item { height: 40px; background-color: #cccccc; }
        #fixed { position: fixed; left: 300px; top: 0; width: 50px; height: 50px; background-color: #ff0000; }
        #spacer { height: 1000px; }
        </style></head>
        <body><div id="box"><div class="item" id="i0"></div><div class="item" id="i1"></div><div class="item" id="i2"></div>
        <div class="item" id="i3"></div><div class="item" id="i4"></div><a href="#x" id="inner">inner</a></div>
        <div id="spacer"></div><p id="far">far</p><a href="#far" id="last">last</a><div id="fixed"></div></body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction) Setup()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        return (document, view, new Interaction(view, view.Style));
    }

    private static Element Id(Document d, string id) => HitTestTests.ById(d, id);

    [Fact]
    public void RangesAreWhatTheContentOverflows()
    {
        (Document document, DocumentView view, _) = Setup();
        (int _, int boxY) = view.Scroll.Range(Id(document, "box"));
        Assert.InRange(boxY, 200 + 10 - 100, 200 + 30 - 100);      // five 40 px items and a line of text, in 100 px
        (int _, int rootY) = view.Scroll.Range(document.DocumentElement!);
        Assert.InRange(rootY, 100 + 1000 - 300, 100 + 1000 + 100 - 300);
        Assert.False(view.Scroll.IsScroller(Id(document, "spacer")));
    }

    [Fact]
    public void TheWheelScrollsTheInnermostScrollerThenItsAncestorsAndOnlyRepaints()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        Element box = Id(document, "box");
        Assert.Same(Id(document, "i1"), view.List.HitTest(10, 50).Element);
        interaction.Wheel(0, 1, 10, 50);
        Assert.Equal((0, Interaction.WheelStep), view.Scroll.Offset(box));
        Assert.Equal(default, view.Scroll.Offset(document.DocumentElement!));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Same(Id(document, "i2"), view.List.HitTest(10, 50).Element);  // 50 + 60 = 110: the third item
        Assert.Same(box, view.List.HitTest(10, 50).Element.Parent);

        for (int i = 0; i < 10; i++)
            interaction.Wheel(0, 1, 10, 50);                         // past the box's end: the viewport takes the rest
        Assert.Equal(view.Scroll.Range(box), view.Scroll.Offset(box));
        Assert.True(view.Scroll.Offset(document.DocumentElement!).Y > 0);
        view.Update(400, 300);
        Assert.Same(Id(document, "fixed"), view.List.HitTest(310, 10).Element);   // fixed stays where it was
    }

    [Fact]
    public void APanScrollsTheScrollerUnderTheFingerByItsPixels()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        Element box = Id(document, "box");
        interaction.Pan(0, 7, 10, 50);
        Assert.Equal((0, 7), view.Scroll.Offset(box));
        interaction.Pan(0, -3, 10, 50);
        Assert.Equal((0, 4), view.Scroll.Offset(box));
        Assert.Equal(default, view.Scroll.Offset(document.DocumentElement!));
    }

    [Fact]
    public void TouchActionDecidesWhichPansATouchMayMakeUpToTheScrollerThatMoves()
    {
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; }
            #body { height: 200px; overflow: auto; touch-action: pan-y; }
            #strip { width: 100px; height: 30px; overflow-x: auto; overflow-y: hidden; }
            #plain { height: 40px; }
            #pad { height: 40px; touch-action: none; }
            </style></head>
            <body><div id="body"><div id="strip"><div style="width: 400px; height: 20px"></div></div><div id="plain"></div>
            <div id="pad"></div><div style="height: 1000px"></div></div></body></html>
            """);
        var interaction = new Interaction(view, view.Style);
        Assert.False(interaction.TouchPans(10, 50, horizontally: true));     // pan-y above it, and nothing scrolls sideways first
        Assert.True(interaction.TouchPans(10, 50, horizontally: false));
        Assert.True(interaction.TouchPans(10, 10, horizontally: true));      // the strip scrolls sideways before pan-y is reached
        Assert.False(interaction.TouchPans(10, 90, horizontally: false));    // none
        Assert.False(interaction.TouchPans(10, 90, horizontally: true));
    }

    [Fact]
    public void KeysScrollTheViewportOrTheHoveredScroller()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        Element root = document.DocumentElement!;
        interaction.KeyDown(UiKey.PageDown, UiModifiers.None);
        Assert.Equal((0, 300 - Interaction.ArrowStep), view.Scroll.Offset(root));
        interaction.KeyDown(UiKey.End, UiModifiers.None);
        Assert.Equal(view.Scroll.Range(root), view.Scroll.Offset(root));
        interaction.KeyDown(UiKey.Home, UiModifiers.None);
        Assert.Equal(default, view.Scroll.Offset(root));
        interaction.PointerMove(10, 50);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        Assert.Equal((0, Interaction.ArrowStep), view.Scroll.Offset(Id(document, "box")));
    }

    [Fact]
    public void AFragmentScrollsItsTargetToTheTopAndFocusJustIntoView()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        Element root = document.DocumentElement!;
        interaction.SetTarget("far");
        // Its top at the viewport's, as far as the page goes: the end of the page is within the last 300 px.
        Assert.Equal(Math.Min(view.Layout.BoxOf(Id(document, "far")).Y / 64, view.Scroll.Range(root).Y), view.Scroll.Offset(root).Y);
        Assert.True(view.Scroll.Offset(root).Y > 800);
        interaction.KeyDown(UiKey.Home, UiModifiers.None);
        interaction.Focus(Id(document, "inner"), visible: true);     // at the bottom of the box: the box scrolls just enough
        (int _, int boxY) = view.Scroll.Offset(Id(document, "box"));
        Layout.LayoutRect inner = view.Layout.BoxOf(Id(document, "inner"));
        Assert.Equal((inner.Y + inner.Height) / 64 - 100, boxY);
        Assert.Equal(default, view.Scroll.Offset(root));
    }

    [Fact]
    public void ALayoutThatShrinksTheContentClampsTheOffset()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        Element box = Id(document, "box");
        view.Scroll.ScrollTo(box, 0, 1000);
        (int _, int before) = view.Scroll.Offset(box);
        Assert.True(before > 100);
        for (int i = 2; i <= 4; i++)
            box.RemoveChild(Id(document, $"i{i}"));
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.True(view.Scroll.Offset(box).Y < before);
        Assert.Equal(view.Scroll.Range(box), view.Scroll.Offset(box));
    }

    [Fact]
    public void AHoveredScrollerShowsAThumbThatDragsItsContent()
    {
        (Document document, DocumentView view, Interaction interaction) = Setup();
        Element box = Id(document, "box");
        static bool HasThumb(DocumentView v) => v.List.Commands.Any(c => c.Kind == Paint.DisplayCommandKind.Rect && c.Color == ScrollState.ThumbColor);
        Assert.False(HasThumb(view));
        interaction.PointerMove(10, 50);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Paint.HitResult thumb = view.List.HitTest(200 - ScrollState.ThumbInset - 4, 10);
        Assert.Equal(Paint.HitPart.VerticalThumb, thumb.Part);
        Assert.Same(box, thumb.Element);

        (int _, int range) = view.Scroll.Range(box);
        int track = 100 - 2 * ScrollState.ThumbInset;
        interaction.PointerDown(Interaction.PrimaryButton, 196, 10);
        Assert.Null(interaction.Focused);                            // a thumb is not content: no focus, no :active
        interaction.PointerMove(196, 30);                            // captured: 20 px of track
        Assert.Equal(20 * range / (track - thumb.Rect.Height), view.Scroll.Offset(box).Y);
        interaction.PointerMove(196, 500);                           // far outside the box, still dragging, clamped
        Assert.Equal(range, view.Scroll.Offset(box).Y);
        interaction.PointerUp(Interaction.PrimaryButton, 196, 500);
        interaction.PointerMove(10, 250);                            // off the box: its thumb goes (the viewport's shows)
        view.Update(400, 300);
        Assert.NotEqual(Paint.HitPart.VerticalThumb, view.List.HitTest(196, 10).Part);
        Assert.Equal(Paint.HitPart.VerticalThumb, view.List.HitTest(400 - ScrollState.ThumbInset - 4, 2).Part);
    }
}

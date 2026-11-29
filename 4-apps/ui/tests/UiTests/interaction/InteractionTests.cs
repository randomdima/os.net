using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Paint;

namespace OsNet.Ui.Tests;

/// <summary>Pointer interaction (Interaction-Plan.md U3.1): hover and active chains, state invalidation, click targets and the cursor.</summary>
[Collection(TextPorts.Collection)]
public class InteractionTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        .card { width: 200px; height: 100px; background-color: #eeeeee; }
        .card:hover, .card.hovered { background-color: #3366cc; }
        .card:hover .label, .card.hovered .label { color: #ffffff; }
        .button:active { background-color: #ff0000; }
        .tip:hover + .note { color: #00aa00; }
        .button { width: 80px; height: 30px; }
        .note, .tip { width: 100px; height: 20px; }
        </style></head>
        <body><div class="card" id="card"><p class="label" id="label">Label text</p><div class="button" id="button"></div></div>
        <div class="tip" id="tip"></div><div class="note" id="note">note</div><div id="plain" style="height: 50px"></div><a href="next.html" id="link">a link</a></body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<UiEvent> Events) Setup()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        var interaction = new Interaction(view, view.Style);
        var events = new List<UiEvent>();
        interaction.Dispatched += events.Add;
        return (document, view, interaction, events);
    }

    private static (int X, int Y) Inside(DocumentView view, Element element)
    {
        Layout.LayoutRect box = view.Layout.BoxOf(element);
        return (box.X / 64 + 2, box.Y / 64 + 2);
    }

    [Fact]
    public void HoverReachesTheChainRestylesWithoutLayoutAndEqualsTheSameStyleWrittenAsAClass()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element card = HitTestTests.ById(document, "card"), label = HitTestTests.ById(document, "label");
        (int x, int y) = Inside(view, label);
        interaction.PointerMove(x, y);
        Assert.Same(label, interaction.Hovered);
        Assert.True(label.State.HasFlag(ElementState.Hover) && card.State.HasFlag(ElementState.Hover) && document.DocumentElement!.State.HasFlag(ElementState.Hover));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));

        (Document classed, DocumentView classedView) = HitTestTests.Page(Markup);
        HitTestTests.ById(classed, "card").SetAttribute(classed.Atoms.Intern("class"), "card hovered");
        classedView.Update(400, 300);
        Assert.Equal(DisplayListDump.Write(classedView.List, TextPorts.Vendored), DisplayListDump.Write(view.List, TextPorts.Vendored));

        interaction.PointerMove(390, 290);                             // the canvas: only the root is hovered
        Assert.False(card.State.HasFlag(ElementState.Hover));
        Assert.True(document.DocumentElement!.State.HasFlag(ElementState.Hover));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
    }

    [Fact]
    public void AStateChangeRestylesOnlyWhatASelectorCanNowMatch()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        int styled = view.Style.ElementsStyled;
        (int x, int y) = Inside(view, HitTestTests.ById(document, "plain"));
        interaction.PointerMove(x, y);                                 // no rule tests :hover on it or its ancestors' compounds
        Assert.Equal(ViewChange.None, view.Update(400, 300));
        Assert.Equal(styled, view.Style.ElementsStyled);

        (x, y) = Inside(view, HitTestTests.ById(document, "tip"));
        interaction.PointerMove(x, y);                                 // .tip:hover + .note: the next sibling restyles, the tip needs nothing
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal(styled + 1, view.Style.ElementsStyled);
        Assert.Equal(0x00AA00FFu, Colour(HitTestTests.ById(document, "note").Style.Color));
    }

    [Fact]
    public void ActiveFollowsThePrimaryButtonAndAClickGoesToTheCommonAncestor()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        Element button = HitTestTests.ById(document, "button"), label = HitTestTests.ById(document, "label"), card = HitTestTests.ById(document, "card");
        (int x, int y) = Inside(view, button);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        Assert.True(button.State.HasFlag(ElementState.Active) && card.State.HasFlag(ElementState.Active));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        (int lx, int ly) = Inside(view, label);
        interaction.PointerUp(Interaction.PrimaryButton, lx, ly);
        Assert.False(button.State.HasFlag(ElementState.Active));
        Assert.Equal([UiEventType.PointerDown, UiEventType.PointerUp, UiEventType.Click], events.Where(e => e.Type is UiEventType.PointerDown or UiEventType.PointerUp or UiEventType.Click).Select(e => e.Type));
        Assert.Same(card, events.Single(e => e.Type == UiEventType.Click).Target);

        events.Clear();
        interaction.PointerDown(2, x, y);                              // a secondary button activates nothing and clicks nothing
        interaction.PointerUp(2, x, y);
        Assert.False(button.State.HasFlag(ElementState.Active));
        Assert.Equal([UiEventType.PointerDown, UiEventType.PointerUp], events.Where(e => e.Type is UiEventType.PointerDown or UiEventType.PointerUp or UiEventType.Click).Select(e => e.Type));
    }

    [Fact]
    public void TheCursorFollowsTheHoveredElementsCursorProperty()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        HitResult text = default;
        int tx = 0, ty = 0;
        for (tx = 0; tx < 200 && !(text = view.List.HitTest(tx, ty = Inside(view, HitTestTests.ById(document, "label")).Y + 4)).OverText; tx++)
        {
        }
        interaction.PointerMove(tx, ty);
        Assert.Equal(CssKeywords.Text, interaction.Cursor);
        (int x, int y) = Inside(view, HitTestTests.ById(document, "button"));
        interaction.PointerMove(x, y);
        Assert.Equal(CssKeywords.Default, interaction.Cursor);
        (x, y) = Inside(view, HitTestTests.ById(document, "link"));
        interaction.PointerMove(x + 2, y + 4);
        Assert.Equal(CssKeywords.Pointer, interaction.Cursor);
    }

    private static uint Colour(CompactValue value) => value.Rgba;
}

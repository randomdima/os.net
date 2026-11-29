using OsNet.Ui.Dom;

namespace OsNet.Ui.Tests;

/// <summary>Listeners and dispatch (Components-Plan.md U4.0): phases, stopping, cancelling the engine's default actions, hover events.</summary>
[Collection(TextPorts.Collection)]
public class EventTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; } .box { width: 200px; height: 40px; } .lit { background-color: #ffcc00; }</style></head>
        <body><div id="outer"><div class="box" id="inner"><a href="next.html" id="link">a link</a></div></div>
        <input type="checkbox" id="check"> <input id="field" value="ab"><div style="height: 2000px"></div></body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<string> Navigations) Setup()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        var interaction = new Interaction(view, view.Style);
        var navigations = new List<string>();
        interaction.NavigationRequested += navigations.Add;
        return (document, view, interaction, navigations);
    }

    private static Element Id(Document d, string id) => HitTestTests.ById(d, id);

    private static (int X, int Y) Inside(DocumentView view, Element element)
    {
        Layout.LayoutRect box = view.Layout.BoxOf(element);
        return ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
    }

    private static void Click(DocumentView view, Interaction interaction, Element element)
    {
        (int x, int y) = Inside(view, element);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
    }

    [Fact]
    public void ACancelledPressReleasesWithoutAClick()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element inner = Id(document, "inner");
        int clicks = 0;
        inner.AddEventListener(UiEventType.Click, _ => clicks++);
        (int x, int y) = Inside(view, inner);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        Assert.True(inner.State.HasFlag(ElementState.Active));
        interaction.PointerCancel();
        Assert.False(inner.State.HasFlag(ElementState.Active));
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Assert.Equal(0, clicks);
    }

    [Fact]
    public void ListenersRunCapturingDownThenAtTheTargetThenBubblingUp()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        var order = new List<string>();
        Element outer = Id(document, "outer"), inner = Id(document, "inner"), link = Id(document, "link");
        outer.AddEventListener(UiEventType.Click, e => order.Add($"outer {e.Phase}"), capture: true);
        outer.AddEventListener(UiEventType.Click, e => order.Add($"outer {e.Phase}"));
        inner.AddEventListener(UiEventType.Click, e => order.Add($"inner {e.Phase}"));
        link.AddEventListener(UiEventType.Click, e =>
        {
            order.Add($"link {e.Phase} {e.CurrentTarget!.Id == document.Atoms.Intern("link")}");
            link.AddEventListener(UiEventType.Click, _ => order.Add("added during dispatch"));
            e.PreventDefault();
        });
        Click(view, interaction, link);
        Assert.Equal(["outer Capturing", "link AtTarget True", "inner Bubbling", "outer Bubbling"], order);
        order.Clear();
        inner.AddEventListener(UiEventType.Click, e => e.StopPropagation(), capture: true);
        Click(view, interaction, link);
        Assert.Equal(["outer Capturing"], order);                    // stopped on the way down at inner
    }

    [Fact]
    public void PreventingDefaultsKeepsTheEngineFromActing()
    {
        (Document document, DocumentView view, Interaction interaction, List<string> navigations) = Setup();
        Element link = Id(document, "link"), check = Id(document, "check"), field = Id(document, "field");
        link.AddEventListener(UiEventType.Click, e => e.PreventDefault());
        Click(view, interaction, link);
        Assert.Empty(navigations);
        Assert.Same(link, interaction.Focused);                      // the press still focused it

        check.AddEventListener(UiEventType.Click, e => e.PreventDefault());
        Click(view, interaction, check);
        Assert.False(check.State.HasFlag(ElementState.Checked));

        field.AddEventListener(UiEventType.PointerDown, e => e.PreventDefault());
        Click(view, interaction, field);
        Assert.NotSame(field, interaction.Focused);                  // no focusing on a prevented press
        interaction.Focus(field, visible: true);
        field.AddEventListener(UiEventType.KeyDown, e => { if (e.Text == 'x') e.PreventDefault(); });
        interaction.KeyDown(UiKey.Other, UiModifiers.None, 'x');
        interaction.KeyDown(UiKey.Other, UiModifiers.None, 'y');
        Assert.Equal("yab", field.Control!.Value);                    // focus kept the caret where it was: the start

        document.DocumentElement!.AddEventListener(UiEventType.Wheel, e => e.PreventDefault());
        interaction.Wheel(0, 1, 10, 300);
        Assert.Equal(default, view.Scroll.Offset(document.DocumentElement));
        Element tabbed = interaction.Focused!;
        document.DocumentElement.AddEventListener(UiEventType.KeyDown, e => { if (e.Key == UiKey.Tab) e.PreventDefault(); });
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Same(tabbed, interaction.Focused);
    }

    [Fact]
    public void AHandlersChangesShowInTheNextUpdate()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element inner = Id(document, "inner");
        inner.AddEventListener(UiEventType.Click, e => ((Element)e.CurrentTarget!).ToggleClass("lit"));
        (int x, int y) = Inside(view, inner);
        interaction.PointerDown(Interaction.PrimaryButton, x + 90, y);
        interaction.PointerUp(Interaction.PrimaryButton, x + 90, y);
        Assert.True(inner.HasClass("lit"));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal(0xFFCC00FFu, inner.Style!.BackgroundColor.Rgba);
        inner.TextContent = "changed";
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal("changed", inner.TextContent);
    }

    [Fact]
    public void ThePointerRaisesOutLeaveOverEnterInThatOrder()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        var order = new List<string>();
        foreach (string id in new[] { "outer", "inner", "link" })
        {
            Element e = Id(document, id);
            foreach (UiEventType type in new[] { UiEventType.PointerOver, UiEventType.PointerOut, UiEventType.PointerEnter, UiEventType.PointerLeave })
                e.AddEventListener(type, ev => { if (ev.CurrentTarget == ev.Target) order.Add($"{type} {id}"); });
        }
        (int lx, int ly) = Inside(view, Id(document, "link"));
        interaction.PointerMove(lx, ly);
        Assert.Equal(["PointerOver link", "PointerEnter outer", "PointerEnter inner", "PointerEnter link"], order);
        order.Clear();
        (int ix, int iy) = Inside(view, Id(document, "inner"));
        interaction.PointerMove(ix + 90, iy);                        // off the link, still in inner
        Assert.Equal(["PointerOut link", "PointerLeave link", "PointerOver inner"], order);
    }

    [Fact]
    public void FocusAndBlurDoNotBubble()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        var seen = new List<string>();
        Element outer = Id(document, "outer");
        outer.AddEventListener(UiEventType.Focus, e => seen.Add("bubbled"));
        outer.AddEventListener(UiEventType.Focus, e => seen.Add("captured"), capture: true);
        interaction.Focus(Id(document, "link"), visible: true);
        Assert.Equal(["captured"], seen);
    }
}

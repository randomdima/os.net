using OsNet.Ui.Css;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Tests;

/// <summary>Focus, activation and links (Interaction-Plan.md U3.2).</summary>
[Collection(TextPorts.Collection)]
public class FocusTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        .box { width: 100px; height: 20px; }
        #panel:focus-within { background-color: #eeeeee; }
        #fragment:target { color: #ff0000; }
        a:focus-visible { outline: 3px solid #00ff00; outline-offset: 2px; }
        a:link { color: #0000ff; }
        a:visited, #never { color: #800080; }
        </style></head>
        <body>
        <div id="panel"><a href="second.html" id="first">first</a> <button id="button">press</button></div>
        <div class="box" tabindex="2" id="two"></div><div class="box" tabindex="1" id="one"></div>
        <div class="box" tabindex="-1" id="minus"></div><div class="box" tabindex="0" id="zero"></div>
        <div style="display: none"><a href="hidden.html" id="hidden">hidden</a></div>
        <a href="#fragment" id="jump">jump</a><p id="fragment">target</p><span id="never">never</span>
        </body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<UiEvent> Events, List<string> Navigations) Setup()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        var interaction = new Interaction(view, view.Style);
        var events = new List<UiEvent>();
        var navigations = new List<string>();
        interaction.Dispatched += events.Add;
        interaction.NavigationRequested += navigations.Add;
        return (document, view, interaction, events, navigations);
    }

    private static Element Id(Document document, string id) => HitTestTests.ById(document, id);

    [Fact]
    public void TabFollowsTabindexThenDocumentOrderAndSkipsWhatIsNotRendered()
    {
        (Document document, _, Interaction interaction, _, _) = Setup();
        var order = new List<string>();
        for (int i = 0; i < 7; i++)
        {
            interaction.KeyDown(UiKey.Tab, UiModifiers.None);
            order.Add(interaction.Focused == null ? "none" : document.Atoms.Name(interaction.Focused.Id));
        }
        Assert.Equal(["one", "two", "first", "button", "zero", "jump", "none"], order);
        interaction.KeyDown(UiKey.Tab, UiModifiers.Shift);
        Assert.Same(Id(document, "jump"), interaction.Focused);
        interaction.KeyDown(UiKey.Tab, UiModifiers.Shift);
        Assert.Same(Id(document, "zero"), interaction.Focused);
    }

    [Fact]
    public void KeyboardFocusShowsAndFocusWithinReachesTheAncestors()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        interaction.Focus(Id(document, "first"), visible: true);
        Element link = Id(document, "first"), panel = Id(document, "panel");
        Assert.True(link.State.HasFlag(ElementState.Focus | ElementState.FocusVisible));
        Assert.True(panel.State.HasFlag(ElementState.FocusWithin) && document.DocumentElement!.State.HasFlag(ElementState.FocusWithin));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));              // the outline and the panel's background: no layout
        Assert.Equal(0xEEEEEEFFu, panel.Style.BackgroundColor.Rgba);
        Assert.Equal(3, link.Style.OutlineWidth.Number);
        Assert.Contains(view.List.Commands, c => c.Kind == Paint.DisplayCommandKind.Border && view.List.Borders[c.Index].TopColor == 0x00FF00FFu);

        interaction.Focus(Id(document, "zero"), visible: true);
        Assert.False(panel.State.HasFlag(ElementState.FocusWithin));
        Assert.False(link.State.HasFlag(ElementState.Focus));
    }

    [Fact]
    public void APressFocusesTheNearestFocusableWithoutShowingIt()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        Layout.LayoutRect box = view.Layout.BoxOf(Id(document, "two"));
        interaction.PointerDown(Interaction.PrimaryButton, box.X / 64 + 2, box.Y / 64 + 2);
        Assert.Same(Id(document, "two"), interaction.Focused);
        Assert.False(Id(document, "two").State.HasFlag(ElementState.FocusVisible));
        interaction.PointerUp(Interaction.PrimaryButton, box.X / 64 + 2, box.Y / 64 + 2);
        interaction.PointerDown(Interaction.PrimaryButton, 390, 290);          // the canvas: nothing focusable, so the focus goes
        Assert.Null(interaction.Focused);
    }

    [Fact]
    public void LinksAreFollowedByClickOrEnterAndFragmentsSetTheTarget()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events, List<string> navigations) = Setup();
        Layout.LayoutRect first = view.Layout.BoxOf(Id(document, "first"));
        interaction.PointerDown(Interaction.PrimaryButton, first.X / 64 + 2, first.Y / 64 + 4);
        interaction.PointerUp(Interaction.PrimaryButton, first.X / 64 + 2, first.Y / 64 + 4);
        Assert.Equal(["second.html"], navigations);

        interaction.Focus(Id(document, "jump"), visible: true);
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Single(navigations);                                          // a fragment of this document: no load
        Assert.Same(Id(document, "fragment"), interaction.Target);
        view.Update(400, 300);
        Assert.Equal(0xFF0000FFu, Id(document, "fragment").Style.Color.Rgba);

        events.Clear();
        interaction.Focus(Id(document, "button"), visible: true);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        Assert.DoesNotContain(events, e => e.Type == UiEventType.Click);
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.Contains(events, e => e.Type == UiEventType.Click && e.Target == Id(document, "button"));
    }

    [Fact]
    public void LinksMatchAnyLinkAndNothingIsVisited()
    {
        (Document document, _, _, _, _) = Setup();
        Assert.Equal(0x0000FFFFu, Id(document, "first").Style.Color.Rgba);
        Assert.Equal(0x800080FFu, Id(document, "never").Style.Color.Rgba);       // a list naming :visited keeps its other selectors
    }

    [Fact]
    public void AFocusedElementThatIsRemovedLosesTheFocus()
    {
        (Document document, _, Interaction interaction, _, _) = Setup();
        Element button = Id(document, "button");
        interaction.Focus(button, visible: true);
        button.Parent!.RemoveChild(button);
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Same(Id(document, "one"), interaction.Focused);        // Tab starts again from the start
    }

    [Fact]
    public void TabFindsElementsMadeSinceTheLastFrame()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        Element made = document.CreateElement("button");
        made.SetAttribute("id", "made");
        made.TextContent = "new";
        document.DocumentElement!.FirstElementChild!.NextElementSibling!.AppendChild(made);   // the end of the body, no frame since
        interaction.Focus(Id(document, "jump"), visible: true);
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Same(made, interaction.Focused);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));     // laid out already: the frame paints it
    }
}

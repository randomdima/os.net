using OsNet.Ui.Dom;
using OsNet.Ui.Paint;

namespace OsNet.Ui.Tests;

/// <summary>Form controls (Interaction-Plan.md U3.4): their boxes, their state, and what activating them does.</summary>
[Collection(TextPorts.Collection)]
public class FormTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        input:checked + span { color: #00aa00; }
        :disabled { color: #999999; }
        #plain { appearance: none; }
        </style></head>
        <body>
        <input id="name" value="abc"> <input id="empty" placeholder="Search" size="10"> <textarea id="notes" cols="30" rows="3">first line</textarea>
        <p><input type="checkbox" id="box"><span id="boxlabel">box</span> <input type="checkbox" id="plain" checked></p>
        <p><input type="radio" name="size" id="small" checked> <input type="radio" name="size" id="large"> <input type="radio" name="other" id="other" checked></p>
        <p><label for="box" id="forlabel">for the box</label> <label id="wrap"><input type="checkbox" id="inner"> wrapped</label></p>
        <p><input type="checkbox" id="off" disabled> <button id="button" disabled>no</button> <input type="hidden" id="secret" value="x"></p>
        </body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<UiEvent> Events) Setup()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        var interaction = new Interaction(view, view.Style);
        var events = new List<UiEvent>();
        interaction.Dispatched += events.Add;
        return (document, view, interaction, events);
    }

    private static Element Id(Document d, string id) => HitTestTests.ById(d, id);

    private static void ClickOn(DocumentView view, Interaction interaction, Element element)
    {
        Layout.LayoutRect box = view.Layout.BoxOf(element);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        view.Update(400, 300);
    }

    [Fact]
    public void CheckingFromCodeRestylesWhatSelectorsOnCheckedMatchAndFiresNoEvent()
    {
        (Document document, DocumentView view, _, List<UiEvent> events) = Setup();
        Element box = Id(document, "box"), label = Id(document, "boxlabel");
        box.Control.Checked = true;
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal(0x00AA00FFu, label.Style.Color.Rgba);                       // input:checked + span, a sibling's selector
        Id(document, "large").Control.Checked = true;
        Assert.False(Id(document, "small").Control.Checked);                // its radio group's other unchecked
        Assert.True(Id(document, "other").Control.Checked);                 // another group's left alone
        Assert.Empty(events);
    }

    [Fact]
    public void AnInputWhoseTypeChangesBecomesThatControl()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        Element name = Id(document, "name");
        Assert.True(name.Control.IsText);
        name.SetAttribute("type", "checkbox");
        Assert.Equal(ControlKind.Checkbox, name.Control.Kind);
        view.Update(400, 300);
        Assert.Equal(13 * 64, view.Layout.BoxOf(name).Width);
        ClickOn(view, interaction, name);
        Assert.True(name.Control.Checked);
    }

    [Fact]
    public void ControlsAreSizedByTheirAttributesAndShowTheirValue()
    {
        (Document document, DocumentView view, _, _) = Setup();
        Layout.LayoutRect name = view.Layout.BoxOf(Id(document, "name")), empty = view.Layout.BoxOf(Id(document, "empty"));
        // 20 and 10 columns of "0" (7.41 px at 13.333 px), with 2 px padding and 2 px borders on each side.
        Assert.InRange(name.Width / 64f - 8, 20 * 7f, 20 * 7.8f);
        Assert.InRange(empty.Width / 64f - 8, 10 * 7f, 10 * 7.8f);
        Layout.LayoutRect notes = view.Layout.BoxOf(Id(document, "notes"));
        Assert.InRange(notes.Height / 64f - 6, 3 * 14f, 3 * 17f);    // three lines of 13.333 px monospace
        Assert.Equal(13 * 64, view.Layout.BoxOf(Id(document, "box")).Width);
        Assert.Equal(default, view.Layout.BoxOf(Id(document, "secret")));

        List<GlyphRun> runs = view.List.Runs;
        Assert.Contains(runs, r => r.GlyphCount == 3 && r.Color == 0x000000FFu);      // "abc"
        Assert.Contains(runs, r => r.GlyphCount == 6 && r.Color == 0x757575FFu);      // the placeholder, greyed
        Assert.Contains(runs, r => r.GlyphCount == 10);                               // the text area's "first line"
    }

    [Fact]
    public void ACheckboxTogglesOnClickAndSpaceAndShowsItsMarkUnlessAppearanceIsNone()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        Element box = Id(document, "box");
        int MarkCount() => view.List.Commands.Count(c => c.Kind == DisplayCommandKind.Rect && c.Color == 0x0075FFFFu);
        Assert.Equal(2, MarkCount());                                 // the two checked radio buttons; #plain is checked but has appearance: none
        ClickOn(view, interaction, box);
        Assert.True(box.State.HasFlag(ElementState.Checked));
        Assert.Equal(0x00AA00FFu, Id(document, "boxlabel").Style.Color.Rgba);
        Assert.Equal(3, MarkCount());
        Assert.Contains(events, e => e.Type == UiEventType.Change && e.Target == box);
        Assert.Same(box, interaction.Focused);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        Assert.True(box.State.HasFlag(ElementState.Checked));         // on the release, not the press
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.False(box.State.HasFlag(ElementState.Checked));
    }

    [Fact]
    public void RadioButtonsOfOneNameAreCheckedOneAtATime()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        ClickOn(view, interaction, Id(document, "large"));
        Assert.True(Id(document, "large").State.HasFlag(ElementState.Checked));
        Assert.False(Id(document, "small").State.HasFlag(ElementState.Checked));
        Assert.True(Id(document, "other").State.HasFlag(ElementState.Checked));    // another name
        ClickOn(view, interaction, Id(document, "large"));
        Assert.True(Id(document, "large").State.HasFlag(ElementState.Checked));    // a checked radio stays checked
    }

    [Fact]
    public void LabelsPassTheClickToTheirControl()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        ClickOn(view, interaction, Id(document, "forlabel"));
        Assert.True(Id(document, "box").State.HasFlag(ElementState.Checked));
        Assert.Same(Id(document, "box"), interaction.Focused);
        ClickOn(view, interaction, Id(document, "wrap"));
        Assert.True(Id(document, "inner").State.HasFlag(ElementState.Checked));
        ClickOn(view, interaction, Id(document, "inner"));                         // on the control itself: once, not twice
        Assert.False(Id(document, "inner").State.HasFlag(ElementState.Checked));
    }

    [Fact]
    public void DisabledControlsTakeNeitherFocusNorClicks()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        ClickOn(view, interaction, Id(document, "off"));
        Assert.False(Id(document, "off").State.HasFlag(ElementState.Checked));
        Assert.DoesNotContain(events, e => e.Type == UiEventType.Click && e.Target == Id(document, "off"));
        Assert.Equal(0x999999FFu, Id(document, "button").Style.Color.Rgba);
        for (int i = 0; i < 12; i++)
        {
            interaction.KeyDown(UiKey.Tab, UiModifiers.None);
            Assert.NotSame(Id(document, "off"), interaction.Focused);
            Assert.NotSame(Id(document, "button"), interaction.Focused);
        }
    }

    [Fact]
    public void ATextFieldShowsItsFocusWhenPressedAndKeepsItsKeys()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        ClickOn(view, interaction, Id(document, "name"));
        Assert.Same(Id(document, "name"), interaction.Focused);
        Assert.True(Id(document, "name").State.HasFlag(ElementState.FocusVisible));
        interaction.KeyDown(UiKey.End, UiModifiers.None);
        Assert.Equal(default, view.Scroll.Offset(document.DocumentElement!));      // End is the field's, not the page's
    }
}

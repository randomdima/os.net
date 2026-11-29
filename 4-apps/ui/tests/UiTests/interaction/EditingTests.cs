using OsNet.Ui.Dom;
using OsNet.Ui.Paint;

namespace OsNet.Ui.Tests;

/// <summary>Text editing in fields and text areas (Interaction-Plan.md U3.5).</summary>
[Collection(TextPorts.Collection)]
public class EditingTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; } #narrow { width: 60px; }</style></head>
        <body><input id="field" value="hello world"> <input id="narrow"> <textarea id="area">one
        two</textarea></body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<UiEvent> Events) Setup()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Markup);
        var interaction = new Interaction(view, view.Style);
        var events = new List<UiEvent>();
        interaction.Dispatched += events.Add;
        return (document, view, interaction, events);
    }

    private static FormControl Control(Document d, string id) => HitTestTests.ById(d, id).Control!;

    private static void Type(Interaction interaction, string text)
    {
        foreach (char c in text)
            interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
    }

    [Fact]
    public void TabSelectsTheFieldAndTypingReplacesIt()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events) = Setup();
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        FormControl field = Control(document, "field");
        Assert.Equal((0, 11), (field.SelectionStart, field.SelectionEnd));
        view.Update(400, 300);
        Assert.Contains(view.List.Commands, c => c.Kind == DisplayCommandKind.Rect && c.Color == 0xB4D5FEFFu);    // the selection
        Type(interaction, "hi there");
        Assert.Equal("hi there", field.Value);
        Assert.Equal(8, field.Focus);
        Assert.Equal(8, events.Count(e => e.Type == UiEventType.Input));
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Contains(view.List.Runs, r => r.GlyphCount == 8);                                                      // "hi there", its space kept (pre)
        Assert.Contains(view.List.Commands, c => c.Kind == DisplayCommandKind.Rect && c.Rect.Width == 1);              // the caret
    }

    [Fact]
    public void KeysMoveDeleteAndSelectByCharactersAndWords()
    {
        (Document document, _, Interaction interaction, _) = Setup();
        FormControl field = Control(document, "field");
        interaction.Focus(field.Element, visible: true);
        field.Select(11);
        interaction.KeyDown(UiKey.Backspace, UiModifiers.Control);       // "hello "
        Assert.Equal("hello ", field.Value);
        interaction.KeyDown(UiKey.Home, UiModifiers.None);
        interaction.KeyDown(UiKey.ArrowRight, UiModifiers.Shift);
        interaction.KeyDown(UiKey.ArrowRight, UiModifiers.Shift);
        Assert.Equal("he", field.SelectedText);
        interaction.KeyDown(UiKey.ArrowRight, UiModifiers.None);         // collapses to the selection's end
        Assert.Equal((2, 2), (field.Anchor, field.Focus));
        interaction.KeyDown(UiKey.Delete, UiModifiers.None);
        Assert.Equal("helo ", field.Value);
        interaction.KeyDown(UiKey.End, UiModifiers.Shift);
        Assert.Equal("lo ", field.SelectedText);
        interaction.KeyDown(UiKey.ArrowLeft, UiModifiers.Control);       // from the end, past the space, to the word's start
        Assert.Equal(0, field.Focus);
    }

    [Fact]
    public void CutCopyAndPasteGoThroughTheClipboard()
    {
        (Document document, _, Interaction interaction, _) = Setup();
        FormControl field = Control(document, "field"), narrow = Control(document, "narrow");
        interaction.Focus(field.Element, visible: true);
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'a');
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'c');
        Assert.Equal("hello world", Interaction.Clipboard);
        field.SelectRange(0, 6);
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'x');
        Assert.Equal("world", field.Value);
        Assert.Equal("hello ", Interaction.Clipboard);
        interaction.Focus(narrow.Element, visible: true);
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'v');
        Assert.Equal("hello ", narrow.Value);
    }

    [Fact]
    public void ATextAreaBreaksLinesAndMovesBetweenThem()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        FormControl area = Control(document, "area");
        Assert.Equal("one\ntwo", area.Value);
        interaction.Focus(area.Element, visible: true);
        area.Select(2);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        Assert.Equal(6, area.Focus);                                     // the same column on the next line
        interaction.KeyDown(UiKey.End, UiModifiers.None);
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Type(interaction, "three");
        Assert.Equal("one\ntwo\nthree", area.Value);
        interaction.KeyDown(UiKey.ArrowUp, UiModifiers.None);
        Assert.Equal(7, area.Focus);                                     // column 5 is past "two": its end
        view.Update(400, 300);
        TextNode text = view.Layout.BoxFor(area.Element)!.Children[0].Text!;
        Assert.Equal(3, view.Layout.FragmentsOf(text).Select(f => f.Rect.Y).Distinct().Count());
    }

    [Fact]
    public void TheCaretBlinksWhileFocusedThenStaysOn()
    {
        (Document document, _, Interaction interaction, _) = Setup();
        long now = 1000;
        interaction.Clock = () => now;
        FormControl field = Control(document, "field");
        Assert.Equal(-1, interaction.Tick());                            // nothing focused: no timer
        interaction.Focus(field.Element, visible: true);
        Assert.Equal(500, interaction.Tick());
        now += 600;
        Assert.Equal(400, interaction.Tick());
        Assert.False(field.CaretVisible);
        Type(interaction, "!");                                          // a key shows it again and starts over
        Assert.True(field.CaretVisible);
        now += Interaction.BlinkMilliseconds;
        Assert.Equal(-1, interaction.Tick());
        Assert.True(field.CaretVisible);
    }

    [Fact]
    public void ChangeComesWhenTheEditedFieldLosesTheFocus()
    {
        (Document document, _, Interaction interaction, List<UiEvent> events) = Setup();
        FormControl field = Control(document, "field");
        interaction.Focus(field.Element, visible: true);
        interaction.Focus(Control(document, "narrow").Element, visible: true);
        Assert.DoesNotContain(events, e => e.Type == UiEventType.Change);
        interaction.Focus(field.Element, visible: true);
        Type(interaction, "!");
        interaction.Focus(null, visible: false);
        Assert.Contains(events, e => e.Type == UiEventType.Change && e.Target == field.Element);
    }

    [Fact]
    public void ANarrowFieldScrollsItsTextToShowTheCaret()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        FormControl narrow = Control(document, "narrow");
        interaction.Focus(narrow.Element, visible: true);
        Type(interaction, "a rather long piece of text");
        view.Update(400, 300);
        Assert.True(narrow.ScrollX > 60);
        interaction.KeyDown(UiKey.Home, UiModifiers.None);
        view.Update(400, 300);
        Assert.Equal(0, narrow.ScrollX);
    }

    [Fact]
    public void ASurrogatePairIsOneCharacter()
    {
        (Document document, _, Interaction interaction, _) = Setup();
        FormControl narrow = Control(document, "narrow");
        interaction.Focus(narrow.Element, visible: true);
        interaction.KeyDown(UiKey.Other, UiModifiers.None, 0x1F600);
        Assert.Equal(2, narrow.Value.Length);
        interaction.KeyDown(UiKey.ArrowLeft, UiModifiers.None);
        Assert.Equal(0, narrow.Focus);
        interaction.KeyDown(UiKey.Delete, UiModifiers.None);
        Assert.Equal("", narrow.Value);
    }

    /// <summary>Where, on the screen, the boundary before character <paramref name="index"/> of a control's first line is (its vertical middle).</summary>
    private static (int X, int Y) Boundary(DocumentView view, FormControl control, int index)
    {
        HitRegion painted = view.List.HitRegions.Last(r => r.Element == control.Element && r.Part == HitPart.Box);
        Layout.TextFragment fragment = view.Layout.BoxFor(control.Element)!.Children[0].Fragments[0];
        float pen = 0;
        for (int i = 0; i < index - fragment.Start; i++)
            pen += fragment.Glyphs[i].Advance;
        return (painted.Rect.X + (int)Math.Round(fragment.Rect.X / 64f + pen), painted.Rect.Y + (fragment.Rect.Y + fragment.Rect.Height / 2) / 64);
    }

    [Fact]
    public void APressPlacesTheCaretADragSelectsAndADoubleClickTakesAWord()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        long now = 0;
        interaction.Clock = () => now;
        FormControl field = Control(document, "field");
        (int x0, int y) = Boundary(view, field, 0);
        (int x5, _) = Boundary(view, field, 5);
        (int x8, _) = Boundary(view, field, 8);
        interaction.PointerDown(Interaction.PrimaryButton, x5 + 1, y);
        Assert.Same(field.Element, interaction.Focused);
        Assert.Equal((5, 5), (field.Anchor, field.Focus));
        interaction.PointerMove(x0 - 1, y);                              // dragging left past the start
        interaction.PointerUp(Interaction.PrimaryButton, x0 - 1, y);
        Assert.Equal("hello", field.SelectedText);
        interaction.PointerMove(x8, y);                                  // released: moves no longer select
        Assert.Equal("hello", field.SelectedText);

        now += 1000;
        interaction.PointerDown(Interaction.PrimaryButton, x8, y);
        interaction.PointerUp(Interaction.PrimaryButton, x8, y);
        now += 200;
        interaction.PointerDown(Interaction.PrimaryButton, x8 + 1, y);
        interaction.PointerUp(Interaction.PrimaryButton, x8 + 1, y);
        Assert.Equal("world", field.SelectedText);
    }

    [Fact]
    public void APressInATextAreaFindsItsLine()
    {
        (Document document, DocumentView view, Interaction interaction, _) = Setup();
        FormControl area = Control(document, "area");
        (int x, int y) = Boundary(view, area, 0);
        Layout.TextFragment first = view.Layout.BoxFor(area.Element)!.Children[0].Fragments[0];
        int lineHeight = first.Rect.Height / 64;
        interaction.PointerDown(Interaction.PrimaryButton, x + 1, y + lineHeight);    // the second line's start: "two"
        Assert.Equal(4, area.Focus);
        interaction.PointerUp(Interaction.PrimaryButton, x + 1, y + lineHeight);
    }
}

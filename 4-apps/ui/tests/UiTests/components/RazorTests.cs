using System.Diagnostics;
using OsNet.Ui.Components;
using OsNet.Ui.Dom;
using Microsoft.AspNetCore.Components;
using Xunit.Abstractions;

namespace OsNet.Ui.Tests;

/// <summary>Razor components in the engine's DOM (Components-Plan.md U4.3): the render, its edits, events back to the component, and the costs.</summary>
[Collection(TextPorts.Collection)]
public class RazorTests(ITestOutputHelper output)
{
    private const string Shell = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; } input { width: 200px; }</style></head><body><div id="app"></div></body></html>
        """;

    private static List<string> Items(Document document)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.Tag == document.Atoms.Intern("li"))
            .Select(li => ((TextNode)li.FirstChild!).Data).ToList();

    private void Type(Interaction interaction, string text)
    {
        foreach (char c in text)
            interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
    }

    [Fact]
    public async Task TheComponentRendersIntoTheDomAndItsHandlersReRenderIt()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Shell);
        long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<RazorTasks.TaskList>(document.GetElementById("app"));
        output.WriteLine($"first render {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1024} KiB");
        Assert.Equal(["Write report", "Buy bread", "Call Jane", "Water plants"], Items(document));
        Assert.Equal("4 of 4 shown", document.GetElementById("count").TextContent);
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));

        var interaction = new Interaction(view, view.Style);
        interaction.Focus(document.GetElementById("new"), visible: true);
        Type(interaction, "buy milk");
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Equal(["Write report", "Buy bread", "Call Jane", "Water plants", "buy milk"], Items(document));
        Assert.Equal("", document.GetElementById("new").Control.Value);             // the bound field emptied by the component
        output.WriteLine($"add: {renderer.LastEventMilliseconds:F3} ms, {renderer.LastEventAllocated} B");

        interaction.Focus(document.GetElementById("filter"), visible: true);
        Type(interaction, "bu");
        Assert.Equal(["Buy bread", "buy milk"], Items(document));
        output.WriteLine($"filter keystroke: {renderer.LastEventMilliseconds:F3} ms, {renderer.LastEventAllocated} B");

        view.Update(400, 300);
        Element remove = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.HasClass("remove"));
        Layout.LayoutRect box = view.Layout.BoxOf(remove);
        interaction.PointerDown(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        interaction.PointerUp(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        Assert.Equal(["buy milk"], Items(document));                                // keyed: the right item went
        Assert.Equal("1 of 4 shown", document.GetElementById("count").TextContent);
        Assert.NotEqual(ViewChange.None, view.Update(400, 300));
    }

    private static void Click(DocumentView view, Interaction interaction, Element element)
    {
        view.Update(400, 300);
        Layout.LayoutRect box = view.Layout.BoxOf(element);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
    }

    private static async Task<(Document, DocumentView, Interaction, DomRenderer)> Probe(Dictionary<string, object> parameters)
    {
        (Document document, DocumentView view) = HitTestTests.Page(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<Components.Probe>(document.GetElementById("app"), ParameterView.FromDictionary(parameters));
        return (document, view, new Interaction(view, view.Style), renderer);
    }

    [Fact]
    public async Task StaticMarkupBecomesElementsNotText()
    {
        (Document document, _, _, _) = await Probe([]);
        Element title = document.GetElementById("title");
        Assert.NotNull(title);
        Assert.Equal("Static markup & more", title.TextContent);
        Assert.Equal("em", document.Atoms.Name(title.FirstElementChild.Tag));
        Assert.NotNull(document.GetElementById("light"));                         // what follows the markup lands after it
    }

    [Fact]
    public async Task ABoundCheckboxFollowsTheUserAndTheComponent()
    {
        (Document document, DocumentView view, Interaction interaction, _) = await Probe([]);
        Element dark = document.GetElementById("dark"), status = document.GetElementById("status");
        Click(view, interaction, dark);
        Assert.Equal("dark, idle", status.TextContent);
        Assert.True(dark.Control.Checked);
        Assert.Equal("dark, idle", status.TextContent);
        Click(view, interaction, document.GetElementById("light"));               // the component unchecks it
        Assert.False(dark.Control.Checked);
        Assert.Equal("light, idle", status.TextContent);
        Assert.NotEqual(ViewChange.None, view.Update(400, 300));                  // the unchecked box repainted
    }

    [Fact]
    public async Task EventFlagsActOnTheEnginesEvent()
    {
        var log = new List<Components.Probe.Line>();
        (Document document, DocumentView view, Interaction interaction, _) = await Probe(new() { ["Log"] = log });
        var navigations = new List<string>();
        interaction.NavigationRequested += navigations.Add;
        Click(view, interaction, document.GetElementById("link"));
        Assert.Empty(navigations);                                                // preventDefault: the link not followed
        Click(view, interaction, document.GetElementById("inner"));
        Assert.Equal([Components.Probe.Line.Link, Components.Probe.Line.Inner], log);   // stopPropagation: the outer handler not reached
        Click(view, interaction, document.GetElementById("outer"));
        Assert.Equal(Components.Probe.Line.Outer, log[^1]);
    }

    [Fact]
    public async Task AReferenceNamesItsElement()
    {
        ElementReference captured = default;
        (Document document, _, _, DomRenderer renderer) = await Probe(new() { ["Captured"] = (Action<ElementReference>)(r => captured = r) });
        Assert.Same(document.GetElementById("name"), renderer.ElementOf(captured));
    }

    [Fact]
    public async Task AnAwaitingHandlerDoesNotHoldTheUiThreadAndFinishesWhenPumped()
    {
        var gate = new TaskCompletionSource();
        (Document document, DocumentView view, Interaction interaction, DomRenderer renderer) = await Probe(new() { ["Gate"] = gate.Task });
        Element status = document.GetElementById("status");
        Click(view, interaction, document.GetElementById("slow"));
        Assert.Equal("light, working", status.TextContent);                       // rendered at the first await
        gate.SetResult();
        Assert.Equal("light, working", status.TextContent);                       // the continuation waits for the UI thread's turn
        renderer.Pump();
        Assert.Equal("light, done", status.TextContent);
    }

    [Fact]
    public async Task AnErrorBoundaryShowsItsErrorContent()
    {
        (Document document, DocumentView view, Interaction interaction, _) = await Probe([]);
        Click(view, interaction, document.GetElementById("break"));
        Assert.Equal("That part failed.", document.GetElementById("error")?.TextContent);
        Assert.NotNull(document.GetElementById("status"));                        // the rest of the component lives on
    }

    [Fact]
    public async Task TheSettingsPanelInRazorBehavesLikeTheDirectApiOneByKeyboard()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<RazorSettings.SettingsPanel>(document.GetElementById("app"));
        view.Update(800, 600);
        var interaction = new Interaction(view, view.Style);
        void Press(UiKey key, UiModifiers modifiers = UiModifiers.None, int text = 0)
        {
            interaction.KeyDown(key, modifiers, text);
            interaction.KeyUp(key, modifiers);
        }
        // 4-apps/ui/apps/settings/Settings's guest step (common/tests/system-test.py drive_settings): the theme, the larger text, the name, Save.
        Press(UiKey.Tab);
        Press(UiKey.Space);
        Press(UiKey.Tab);
        Press(UiKey.Tab);
        Press(UiKey.Tab);
        Press(UiKey.Space);
        Press(UiKey.Tab);
        Type(interaction, "Ann");
        Press(UiKey.Tab);
        Press(UiKey.Enter);
        Assert.Equal("Saved: Ann, 18 px, dark, notifications on", document.GetElementById("status").TextContent);
        Assert.True(document.GetElementById("app").FirstElementChild.HasClass("dark"));
        Assert.Equal("18", document.GetElementById("size").TextContent);
        Assert.NotEqual(ViewChange.None, view.Update(800, 600));
    }
}

using System.Diagnostics;
using OsNet.Ui.Components;
using OsNet.Ui.Dom;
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
}

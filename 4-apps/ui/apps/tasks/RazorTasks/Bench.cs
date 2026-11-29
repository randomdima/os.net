using System.Diagnostics;
using Microsoft.AspNetCore.Components;
using OsNet.Ui;
using OsNet.Ui.App;
using OsNet.Ui.Components;
using OsNet.Ui.Dom;

namespace RazorTasks;

/// <summary>
/// <c>razortasks --bench N</c> (Components-Plan.md U4.5): one row of a 1,000-row list changed N times. Razor re-renders
/// its component, diffs it and applies the edits; the direct API sets the text itself. Both are then brought up to date
/// (style, layout, paint); presenting is the frame's, which the U3.7 timings give. Off screen: no device is needed.
/// </summary>
public static class Bench
{
    private const int Rows = 1000;

    private const string Shell = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; font-family: sans-serif; }
        ul { margin: 0; padding: 0; width: 600px; }
        li { padding: 2px 8px; border-bottom: 1px solid #e5e7eb; }
        </style></head>
        <body><div id="app"></div><ul id="direct-rows"></ul></body></html>
        """;

    public static int Run(string app, int changes, string fonts)
    {
        (var text, var glyphs) = fonts != null ? UiHost.LoadText(fonts) : UiHost.LoadText();
        var page = new UiPage(Path.Combine(AppContext.BaseDirectory, app + "-bench.html"), Shell, text, glyphs);
        Document document = page.Document;
        DocumentView view = page.View;
        using var renderer = new DomRenderer(document);
        RazorBench component = null;
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object> { ["Count"] = Rows, ["Ready"] = (Action<RazorBench>)(c => component = c) });
        Task rendered = renderer.AddComponentAsync<RazorBench>(document.GetElementById("app"), parameters);
        if (rendered.IsFaulted || component == null)
        {
            Console.WriteLine($"{app}: bench: the component did not render ({rendered.Status}): {rendered.Exception?.InnerException}");
            return 1;
        }
        Element direct = document.GetElementById("direct-rows");
        var cells = new TextNode[Rows];
        for (int i = 0; i < Rows; i++)
        {
            Element li = document.CreateElement("li");
            li.AppendChild(cells[i] = document.CreateText($"Row {i}"));
            direct.AppendChild(li);
        }
        view.Update(1280, 800);

        string[] texts = ["Changed row", "Row changed again"];
        var razor = new double[changes];
        var razorUpdate = new double[changes];
        var directUpdate = new double[changes];
        long razorAllocated = 0, directAllocated = 0;
        for (int i = 0; i < 2 * changes; i++)
        {
            int row = i * 37 % Rows, slot = i - changes;
            string next = texts[i % 2];
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            component.Change(row, next);
            long diffed = Stopwatch.GetTimestamp();
            view.Update(1280, 800);
            long updated = Stopwatch.GetTimestamp(), between = GC.GetAllocatedBytesForCurrentThread();
            cells[row].Data = next;
            long set = Stopwatch.GetTimestamp();
            view.Update(1280, 800);
            long done = Stopwatch.GetTimestamp(), after = GC.GetAllocatedBytesForCurrentThread();
            if (slot < 0)
                continue;                                                           // warming up
            razor[slot] = Milliseconds(start, diffed);
            razorUpdate[slot] = Milliseconds(diffed, updated);
            directUpdate[slot] = Milliseconds(set, done);
            razorAllocated += between - before;
            directAllocated += after - between;
        }
        Console.WriteLine($"{app}: bench: one of {Rows} rows changed, over {changes}: Razor (re-render, diff, edits) median {Median(razor):F3} ms, then update median {Median(razorUpdate):F3} ms, " +
            $"{razorAllocated / changes} B allocated per change; direct API update median {Median(directUpdate):F3} ms, {directAllocated / changes} B allocated per change");
        return 0;
    }

    private static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }
}

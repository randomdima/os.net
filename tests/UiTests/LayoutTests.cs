using System.Text.Json;
using OsNet.Ui.Dom;
using OsNet.Ui.Layout;

namespace OsNet.Ui.Tests;

/// <summary>Layout against Chromium's geometry of the reference pages (UI-Engine-Plan.md §9): every element's border box, exactly in 1/64 px.</summary>
public class LayoutTests
{
    internal static (Document Document, LayoutEngine Engine) Layout(string page)
    {
        (Document document, _, _, Diagnostics diagnostics) = StyleTests.Style(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests", "ui-reference", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var engine = new LayoutEngine(TextPorts.Vendored, diagnostics);
        engine.Layout(document, viewport[0].GetSingle(), viewport[1].GetSingle());
        return (document, engine);
    }

    /// <summary>The elements whose box differs from Chromium's, as "path: ours, Chromium's" in px.</summary>
    internal static List<string> Differences(string page)
    {
        (Document document, LayoutEngine engine) = Layout(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests", "ui-reference", page + ".json")));
        var chromium = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("box", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("box").EnumerateArray().Select(v => (int)Math.Round(v.GetDouble() * 64)).ToArray());
        var differences = new List<string>();
        foreach ((string path, Element element) in StyleTests.Elements(document.DocumentElement!, "html:0"))
        {
            LayoutRect box = engine.BoxOf(element);
            int[] ours = [box.X, box.Y, box.Width, box.Height];
            int[] theirs = chromium[path];
            if (!ours.SequenceEqual(theirs))
                differences.Add($"{path}: [{string.Join(", ", ours.Select(v => v / 64.0))}], Chromium [{string.Join(", ", theirs.Select(v => v / 64.0))}]");
        }
        return differences;
    }

    [Theory]
    [InlineData("01-boxes")]
    public void BoxesMatchChromiumExactly(string page)
    {
        List<string> differences = Differences(page);
        Assert.True(differences.Count == 0, $"{differences.Count} differ:\n" + string.Join("\n", differences.Take(30)));
    }
}

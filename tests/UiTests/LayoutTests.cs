using System.Text.Json;
using OsNet.Ui.Dom;
using OsNet.Ui.Images;
using OsNet.Ui.Layout;

namespace OsNet.Ui.Tests;

/// <summary>Layout against Chromium's geometry of the reference pages (UI-Engine-Plan.md §9): every element's border box, exactly in 1/64 px.</summary>
[Collection(TextPorts.Collection)]
public class LayoutTests
{
    internal static (Document Document, LayoutEngine Engine) Layout(string page)
    {
        (Document document, _, _, Diagnostics diagnostics) = StyleTests.Style(page);
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests", "ui-reference", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var images = new ImageStore();
        images.LoadAsync(document, Repository.Path("tests", "ui-reference", "pages", page + ".html"), new FileResources(), diagnostics).GetAwaiter().GetResult();
        var engine = new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images };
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
        var lines = geometry.RootElement.GetProperty("nodes").EnumerateArray().Where(n => n.TryGetProperty("lines", out _))
            .ToDictionary(n => n.GetProperty("path").GetString()!, n => n.GetProperty("lines").EnumerateArray()
                .Select(l => l.EnumerateArray().Select(v => (int)Math.Round(v.GetDouble() * 64)).ToArray()).ToArray());
        var differences = new List<string>();
        foreach ((string path, Element element) in StyleTests.Elements(document.DocumentElement!, "html:0"))
        {
            LayoutRect box = engine.BoxOf(element);
            int[] ours = [box.X, box.Y, box.Width, box.Height];
            int[] theirs = chromium[path];
            if (!ours.SequenceEqual(theirs))
                differences.Add($"{path}: [{Px(ours)}], Chromium [{Px(theirs)}]");
            int textIndex = 0;
            for (Node child = element.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is not TextNode text)
                    continue;
                string textPath = $"{path}>#text:{textIndex++}";
                if (!lines.TryGetValue(textPath, out int[][] expected))
                    continue;
                int[][] actual = engine.FragmentsOf(text).Select(f => new[] { f.Rect.X, f.Rect.Y, f.Rect.Width, f.Rect.Height }).ToArray();
                if (actual.Length != expected.Length || actual.Zip(expected).Any(p => !p.First.SequenceEqual(p.Second)))
                    differences.Add($"{textPath} lines: {string.Join(" ", actual.Select(r => "[" + Px(r) + "]"))}, Chromium {string.Join(" ", expected.Select(r => "[" + Px(r) + "]"))}");
            }
        }
        return differences;
    }

    private static string Px(int[] values) => string.Join(", ", values.Select(v => v / 64.0));

    [Theory]
    [InlineData("01-boxes")]
    [InlineData("02-text")]
    [InlineData("03-flex")]
    [InlineData("04-panel")]
    [InlineData("05-flex-cases")]
    [InlineData("06-baselines")]
    [InlineData("07-images")]
    public void BoxesMatchChromiumExactly(string page)
    {
        List<string> differences = Differences(page);
        Assert.True(differences.Count == 0, $"{differences.Count} differ:\n" + string.Join("\n", differences.Take(30)));
    }
}

/// <summary>The element under a point (Input-Plan.md I5): the deepest box that holds it.</summary>
[Collection(TextPorts.Collection)]
public class HitTestTests
{
    private static (int X, int Y) Middle(LayoutRect box) => (box.X + box.Width / 2, box.Y + box.Height / 2);

    [Fact]
    public void ThePointFindsTheDeepestElementWhoseBorderBoxHoldsIt()
    {
        (Document document, LayoutEngine engine) = LayoutTests.Layout("01-boxes");
        Element html = document.DocumentElement!;
        Element body = html.FirstElementChild!.NextElementSibling!;
        Element fixedBox = body.FirstElementChild!;
        Element boxed = fixedBox.NextElementSibling!.NextElementSibling!;
        Element inner = boxed.FirstElementChild!;

        (int x, int y) = Middle(engine.BoxOf(fixedBox));
        Assert.Same(fixedBox, engine.ElementAt(document, x, y));
        (x, y) = Middle(engine.BoxOf(inner));
        Assert.Same(inner, engine.ElementAt(document, x, y));
        LayoutRect boxedBox = engine.BoxOf(boxed);
        Assert.Same(boxed, engine.ElementAt(document, boxedBox.X + 64, boxedBox.Y + 64));     // its padding, outside the inner box
        Assert.Same(html, engine.ElementAt(document, 2 * 64, 2 * 64));                        // in the body's margin
    }

    [Fact]
    public void ARelativelyPositionedElementIsFoundWhereItWasMoved()
    {
        (Document document, LayoutEngine engine) = LayoutTests.Layout("01-boxes");
        Element body = document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        Element relative = body.FirstElementChild!;
        while (relative.NextElementSibling is { } next)
            relative = next;
        LayoutRect box = engine.BoxOf(relative);
        Assert.Same(relative, engine.ElementAt(document, box.X + 2 * 64, box.Y + 2 * 64));
        Assert.NotSame(relative, engine.ElementAt(document, box.X - 64, box.Y + 2 * 64));    // where it would be unmoved, 30 px left
    }
}

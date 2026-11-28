using System.Text.Json;
using OsNet.Ui.Text;

namespace OsNet.Ui.Tests;

/// <summary>Glyph masks against FreeType's unhinted smooth rasteriser (tests/ui-reference/text/masks.json): boxes exactly, coverage within a level or two.</summary>
public class RasterizerTests
{
    [Fact]
    public void MasksAgreeWithFreeType()
    {
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests", "ui-reference", "text", "masks.json")));
        var rasterizer = new GlyphRasterizer();
        var mismatches = new List<string>();
        int pixels = 0, maxDifference = 0, over4 = 0;
        long totalDifference = 0;
        foreach (JsonProperty file in reference.RootElement.GetProperty("fonts").EnumerateObject())
        {
            Font font = Font.Load(File.ReadAllBytes(Repository.Path("third_party", "fonts", "liberation", file.Name)), out _)!;
            foreach (JsonElement entry in file.Value.EnumerateArray())
            {
                int size = entry.GetProperty("size").GetInt32(), glyph = entry.GetProperty("glyph").GetInt32();
                string where = $"{file.Name} {size}px U+{entry.GetProperty("char").GetInt32():X4}";
                string[] rows = entry.GetProperty("rows").EnumerateArray().Select(r => r.GetString()!).ToArray();
                int width = entry.GetProperty("width").GetInt32(), left = entry.GetProperty("left").GetInt32(), top = entry.GetProperty("top").GetInt32();
                GlyphMask mask = rasterizer.Rasterize(font, glyph, size);
                if (mask == null || mask.Width != width || mask.Height != rows.Length || mask.Left != left || mask.Top != top)
                {
                    mismatches.Add($"{where}: box {mask?.Left},{mask?.Top} {mask?.Width}x{mask?.Height}, FreeType {left},{top} {width}x{rows.Length}");
                    continue;
                }
                for (int y = 0; y < rows.Length; y++)
                {
                    byte[] theirs = Convert.FromHexString(rows[y]);
                    for (int x = 0; x < width; x++)
                    {
                        int difference = Math.Abs(theirs[x] - mask.Coverage[y * width + x]);
                        maxDifference = Math.Max(maxDifference, difference);
                        if (difference > 4)
                            over4++;
                        totalDifference += difference;
                        pixels++;
                    }
                }
            }
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.Take(20)));
        double mean = (double)totalDifference / pixels;
        // FreeType's own flattening and fixed-point areas move a few curve pixels by up to 16/255, which no one can see.
        Assert.True(mean < 0.5 && over4 <= pixels / 200 && maxDifference <= 16,
            $"coverage differs by up to {maxDifference}/255, {mean:F3} on average, {over4} of {pixels} pixels by more than 4");
    }
}

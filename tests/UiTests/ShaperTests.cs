using System.Text.Json;
using OsNet.Ui.Text;

namespace OsNet.Ui.Tests;

/// <summary>U1's shaper against HarfBuzz's shaping of the reference pages' texts and kerning probes (tests/ui-reference/text/shaping.json).</summary>
public class ShaperTests
{
    [Theory]
    [MemberData(nameof(FontFileTests.Fonts), MemberType = typeof(FontFileTests))]
    public void ShapingAgreesWithHarfBuzz(string file)
    {
        Font font = Font.Load(File.ReadAllBytes(Repository.Path("third_party", "fonts", "liberation", file)), out _)!;
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.Path("tests", "ui-reference", "text", "shaping.json")));
        string[] texts = reference.RootElement.GetProperty("texts").EnumerateArray().Select(t => t.GetString()!).ToArray();
        JsonElement[] runs = reference.RootElement.GetProperty("fonts").GetProperty(file).EnumerateArray().ToArray();
        var glyphs = new List<ShapedGlyph>();
        var mismatches = new List<string>();
        int kerned = 0;
        for (int t = 0; t < texts.Length; t++)
        {
            Shaper.Shape(font, texts[t], glyphs);
            int[][] theirs = runs[t].EnumerateArray().Select(g => g.EnumerateArray().Select(v => v.GetInt32()).ToArray()).ToArray();
            int[][] ours = glyphs.Select(g => new[] { g.Glyph, g.Cluster, g.Advance, g.OffsetX, g.OffsetY }).ToArray();
            kerned += glyphs.Count(g => g.Advance != font.Advance(g.Glyph));
            if (ours.Length != theirs.Length)
            {
                mismatches.Add($"\"{texts[t]}\": {ours.Length} glyphs, HarfBuzz {theirs.Length}");
                continue;
            }
            for (int i = 0; i < ours.Length; i++)
            {
                if (!ours[i].SequenceEqual(theirs[i]))
                {
                    mismatches.Add($"\"{texts[t]}\" glyph {i}: [{string.Join(",", ours[i])}], HarfBuzz [{string.Join(",", theirs[i])}]");
                    break;
                }
            }
        }
        Assert.True(mismatches.Count == 0, $"{mismatches.Count} of {texts.Length} texts differ:\n" + string.Join("\n", mismatches.Take(15)));
        Assert.Equal(file.StartsWith("LiberationSans", StringComparison.Ordinal), kerned > 0);
    }
}

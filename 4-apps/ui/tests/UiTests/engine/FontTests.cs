using System.Text.Json;
using OsNet.Ui.Text;

namespace OsNet.Ui.Tests;

/// <summary>The font reader against HarfBuzz (4-apps/ui/tests/reference/text, 4-apps/ui/tests/tools/text_reference.py): metrics, characters, advances, extents and outlines.</summary>
public class FontTests
{
    public static TheoryData<string> Fonts => FontFileTests.Fonts;

    [Theory]
    [MemberData(nameof(Fonts))]
    public void TheReaderAgreesWithHarfBuzz(string file)
    {
        Font font = Font.Load(File.ReadAllBytes(Repository.Path("4-apps/ui/engine/fonts", file)), out string error);
        Assert.True(font != null, error);
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/text", Path.ChangeExtension(file, ".json"))));
        JsonElement root = reference.RootElement;
        Assert.Equal(root.GetProperty("upem").GetInt32(), font.UnitsPerEm);
        Assert.Equal(root.GetProperty("glyph_count").GetInt32(), font.GlyphCount);
        int[] extents = root.GetProperty("h_extents").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        Assert.Equal(extents, new[] { font.Ascender, font.Descender, font.LineGap });

        var steps = new List<OutlineStep>();
        var mismatches = new List<string>();
        foreach (JsonElement glyph in root.GetProperty("glyphs").EnumerateArray())
        {
            int code = glyph.GetProperty("char").GetInt32();
            int id = font.GlyphFor(code);
            string where = $"U+{code:X4}";
            if (id != glyph.GetProperty("glyph").GetInt32())
            {
                mismatches.Add($"{where}: glyph {id}, HarfBuzz {glyph.GetProperty("glyph").GetInt32()}");
                continue;
            }
            if (id == 0)
                continue;
            if (font.Advance(id) != glyph.GetProperty("advance").GetInt32())
                mismatches.Add($"{where}: advance {font.Advance(id)}, HarfBuzz {glyph.GetProperty("advance").GetInt32()}");
            GlyphExtents box = font.Extents(id);
            int[] theirs = glyph.GetProperty("extents").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            if (!theirs.SequenceEqual([box.Left, box.Top, box.Width, box.Height]))
                mismatches.Add($"{where}: extents {box}, HarfBuzz [{string.Join(", ", theirs)}]");
            steps.Clear();
            font.Outline(id, steps);
            JsonElement[] outline = glyph.GetProperty("outline").EnumerateArray().ToArray();
            string difference = CompareOutline(steps, outline);
            if (difference != null)
                mismatches.Add($"{where}: {difference}");
        }
        Assert.True(mismatches.Count == 0, $"{mismatches.Count} differ:\n" + string.Join("\n", mismatches.Take(20)));
    }

    private static string CompareOutline(List<OutlineStep> ours, JsonElement[] theirs)
    {
        if (ours.Count != theirs.Length)
            return $"{ours.Count} outline steps, HarfBuzz {theirs.Length}";
        for (int i = 0; i < ours.Count; i++)
        {
            OutlineStep step = ours[i];
            double[] values = theirs[i].EnumerateArray().Skip(1).Select(v => v.GetDouble()).ToArray();
            string kind = theirs[i][0].GetString()!;
            (string ourKind, float[] ourValues) = step.Kind switch
            {
                OutlineStepKind.Move => ("M", new[] { step.X, step.Y }),
                OutlineStepKind.Line => ("L", new[] { step.X, step.Y }),
                OutlineStepKind.Quadratic => ("Q", new[] { step.ControlX, step.ControlY, step.X, step.Y }),
                _ => ("Z", Array.Empty<float>()),
            };
            // HarfBuzz's values were rounded to integers when written; an implied midpoint may end in .5.
            if (ourKind != kind || ourValues.Length != values.Length || ourValues.Zip(values).Any(p => Math.Abs(p.First - p.Second) > 0.5))
                return $"step {i}: {ourKind} [{string.Join(", ", ourValues)}], HarfBuzz {theirs[i]}";
        }
        return null;
    }
}

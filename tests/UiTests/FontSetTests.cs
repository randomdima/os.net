using OsNet.Ui.Text;

namespace OsNet.Ui.Tests;

/// <summary>Font matching (CSS Fonts §5.2) over the vendored faces, the shaping cache, and atlas packing.</summary>
public class FontSetTests
{
    private static FontSet Load()
    {
        var errors = new List<string>();
        FontSet set = FontSet.Load(Repository.Path("third_party", "fonts", "liberation"), errors);
        Assert.Empty(errors);
        return set;
    }

    [Fact]
    public void FacesKnowTheirFamilyWeightAndStyle()
    {
        Assert.Equal(["Liberation Mono 400", "Liberation Sans 400", "Liberation Sans 400 italic", "Liberation Sans 700", "Liberation Sans 700 italic"], Load().Faces.Select(f => f.ToString()));
    }

    [Theory]
    [InlineData(new[] { "Liberation Sans" }, 400, false, "Liberation Sans 400")]
    [InlineData(new[] { "sans-serif" }, 700, false, "Liberation Sans 700")]
    [InlineData(new[] { "sans-serif" }, 600, false, "Liberation Sans 700")]          // above 500: heavier first
    [InlineData(new[] { "sans-serif" }, 500, false, "Liberation Sans 400")]          // 500 falls back to 400
    [InlineData(new[] { "sans-serif" }, 300, false, "Liberation Sans 400")]          // lighter first, none: heavier
    [InlineData(new[] { "sans-serif" }, 700, true, "Liberation Sans 700 italic")]
    [InlineData(new[] { "sans-serif" }, 600, true, "Liberation Sans 700 italic")]
    [InlineData(new[] { "Missing", "monospace" }, 400, false, "Liberation Mono 400")]
    [InlineData(new[] { "monospace" }, 700, true, "Liberation Mono 400")]            // no bold or italic Mono yet: the nearest (style before weight)
    [InlineData(new[] { "Nowhere" }, 400, false, "Liberation Sans 400")]             // nothing matches: sans-serif
    public void MatchingFollowsCssFonts(string[] families, int weight, bool italic, string expected)
        => Assert.Equal(expected, Load().Match(families, weight, italic).ToString());

    [Fact]
    public void ShapedRunsAreCached()
    {
        FontSet set = Load();
        Font font = set.Match(["sans-serif"], 400, false).Font;
        ShapedGlyph[] first = set.Shape(font, "Display");
        Assert.Same(first, set.Shape(font, "Display"));
        Assert.Equal(7, first.Length);
    }

    [Fact]
    public void TheAtlasPacksGlyphsWithoutOverlapAndReusesThem()
    {
        FontSet set = Load();
        var atlas = new GlyphAtlas(pageSize: 128, maxPages: 3);
        var placed = new List<AtlasEntry>();
        foreach (FontFace face in set.Faces)
        {
            foreach (char c in "The quick brown fox jumps over the lazy dog 0123456789")
            {
                AtlasEntry? entry = atlas.Get(face.Font, face.Font.GlyphFor(c), 16, 0.3f);
                if (c == ' ')
                {
                    Assert.Null(entry);
                    continue;
                }
                Assert.NotNull(entry);
                Assert.Equal(entry, atlas.Get(face.Font, face.Font.GlyphFor(c), 16, 0.4f));       // the same subpixel step: cached
                if (!placed.Contains(entry.Value))
                    placed.Add(entry.Value);
            }
        }
        Assert.Equal(0, atlas.Generation);
        foreach (AtlasEntry a in placed)
        {
            Assert.True(a.X >= 1 && a.Y >= 1 && a.X + a.Width < 128 && a.Y + a.Height < 128);
            foreach (AtlasEntry b in placed)
            {
                if (a.Equals(b) || a.Page != b.Page)
                    continue;
                bool apart = a.X + a.Width + 1 <= b.X || b.X + b.Width + 1 <= a.X || a.Y + a.Height + 1 <= b.Y || b.Y + b.Height + 1 <= a.Y;
                Assert.True(apart, $"{a} overlaps {b}");
            }
        }
        Assert.False(atlas.TakeDirty(0).IsEmpty);
        Assert.True(atlas.TakeDirty(0).IsEmpty);
    }
}

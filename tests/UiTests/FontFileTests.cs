using OsNet.Ui.Text;

namespace OsNet.Ui.Tests;

/// <summary>The vendored fonts' table directories (UI-Engine-Plan.md §4.6), and damaged files refused with a reason.</summary>
public class FontFileTests
{
    public static TheoryData<string> Fonts => new TheoryData<string>
    {
        "LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf", "LiberationSans-Italic.ttf", "LiberationMono-Regular.ttf",
    };

    private static byte[] Read(string name) => File.ReadAllBytes(Repository.Path("third_party", "fonts", "liberation", name));

    [Theory]
    [MemberData(nameof(Fonts))]
    public void VendoredFontsHaveWhatU1Reads(string name)
    {
        FontFile font = FontFile.Parse(Read(name), out string error);
        Assert.True(font != null, error);
        foreach (string tag in new[] { "head", "hhea", "hmtx", "maxp", "cmap", "loca", "glyf", "OS/2", "name", "post", "GPOS", "GSUB" })
            Assert.True(font.Has(FontTable.TagOf(tag)), $"{name} has no '{tag}'");
        Assert.Equal(name.StartsWith("LiberationSans", StringComparison.Ordinal), font.Has(FontTable.TagOf("kern")));
        Assert.Equal(0x5F0F3CF5u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(font.Table(FontTable.TagOf("head"))[12..]));     // head.magicNumber
        Assert.True(font.Table(FontTable.TagOf("CFF ")).IsEmpty);
    }

    [Fact]
    public void DamagedFilesAreRefusedWithAReason()
    {
        byte[] font = Read("LiberationMono-Regular.ttf");
        FontFile parsed = FontFile.Parse(font, out _);
        FontTable glyphs = parsed.Tables.ToArray().Single(t => t.Tag == FontTable.TagOf("glyf"));

        byte[] flipped = (byte[])font.Clone();
        flipped[glyphs.Offset + glyphs.Length / 2] ^= 0x40;
        Assert.Null(FontFile.Parse(flipped, out string error));
        Assert.Equal("table 'glyf' does not match its checksum", error);

        Assert.Null(FontFile.Parse(font[..(glyphs.Offset + 16)], out error));
        Assert.Contains("lies outside the file", error);

        byte[] cff = (byte[])font.Clone();
        "OTTO"u8.CopyTo(cff);
        Assert.Null(FontFile.Parse(cff, out error));
        Assert.StartsWith("not a font with TrueType outlines", error);

        Assert.Null(FontFile.Parse(new byte[8], out error));
    }
}

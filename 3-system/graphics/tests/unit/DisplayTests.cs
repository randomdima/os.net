using OsNet.Devices;
using OsNet.Drivers.Display;

namespace OsNet.Kernel.HostTests;

/// <summary>A display surface in memory: pixels as 0x00RRGGBB, the presents it was asked for, and a mode the test requests.</summary>
internal sealed class MemoryDisplay(int width, int height) : IDisplaySurface
{
    private uint[] _pixels = new uint[width * height];
    private (int Width, int Height) _requested = (width, height);

    public int Width { get; private set; } = width;
    public int Height { get; private set; } = height;
    public List<(int X, int Y, int Width, int Height)> Presents { get; } = new();

    public uint Pack(uint rgb) => rgb;
    public Span<uint> Row(int y) => _pixels.AsSpan(y * Width, Width);
    public void Present(int x, int y, int w, int h) => Presents.Add((x, y, w, h));
    public uint Pixel(int x, int y) => _pixels[y * Width + x];

    public event Action ModeRequested;

    public void Request(int w, int h)
    {
        _requested = (w, h);
        ModeRequested?.Invoke();
    }

    public bool ApplyRequestedMode()
    {
        if (_requested == (Width, Height))
            return false;
        (Width, Height) = _requested;
        _pixels = new uint[Width * Height];
        return true;
    }
}

public class DisplayTests
{
    private const int GlyphWidth = 8;
    private const int GlyphHeight = 16;

    /// <summary>A PSF2 font of 128 glyphs, 8x16, without a Unicode table: each printable glyph is a solid block.</summary>
    private static byte[] BlockFont()
    {
        var font = new byte[32 + 128 * GlyphHeight];
        BitConverter.GetBytes(0x864A_B572u).CopyTo(font, 0);
        BitConverter.GetBytes(0u).CopyTo(font, 4);
        BitConverter.GetBytes(32u).CopyTo(font, 8);
        BitConverter.GetBytes(0u).CopyTo(font, 12);
        BitConverter.GetBytes(128u).CopyTo(font, 16);
        BitConverter.GetBytes((uint)GlyphHeight).CopyTo(font, 20);
        BitConverter.GetBytes((uint)GlyphHeight).CopyTo(font, 24);
        BitConverter.GetBytes((uint)GlyphWidth).CopyTo(font, 28);
        for (int glyph = '!'; glyph < 127; glyph++)
            font.AsSpan(32 + glyph * GlyphHeight, GlyphHeight).Fill(0xFF);
        return font;
    }

    private static bool CellLit(MemoryDisplay display, int column, int row)
        => display.Pixel(column * GlyphWidth + 3, row * GlyphHeight + 8) == TextScreen.Foreground;

    [Fact]
    public void LaysOutTheGridAndPresentsTheWholeScreenFirst()
    {
        var display = new MemoryDisplay(100, 50);
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        Assert.Equal((12, 3), (screen.Columns, screen.Rows));
        Assert.Equal([(0, 0, 100, 50)], display.Presents);
        Assert.Equal(TextScreen.Background, display.Pixel(99, 49));       // margins too
    }

    /// <summary>At the Ryzen 7 255 mini PC's 2560x1440 the font is drawn at twice its size (Hardware-Plan.md H1).</summary>
    [Fact]
    public void ScalesTheFontOnTallScreens()
    {
        var display = new MemoryDisplay(2560, 1440);
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        Assert.Equal((160, 45), (screen.Columns, screen.Rows));
        screen.Write("\n !");
        Assert.Equal(TextScreen.Background, display.Pixel(3, 2 * GlyphHeight + 8));                         // the space at (0, 1)
        Assert.Equal(TextScreen.Foreground, display.Pixel(2 * GlyphWidth * 2 - 1, 2 * GlyphHeight * 2 - 1));      // the last pixel of '!' at (1, 1)
    }

    [Fact]
    public void PresentsOnlyTheBandOfRowsAWriteTouched()
    {
        var display = new MemoryDisplay(80, 64);
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        display.Presents.Clear();
        screen.Write("ab\ncd");
        Assert.Equal([(0, 0, 80, 2 * GlyphHeight)], display.Presents);
        Assert.True(CellLit(display, 0, 0) && CellLit(display, 1, 1) && !CellLit(display, 2, 0));

        display.Presents.Clear();
        screen.Write("e");
        Assert.Equal([(0, GlyphHeight, 80, GlyphHeight)], display.Presents);
    }

    [Fact]
    public void ScrollingRedrawsEveryRow()
    {
        var display = new MemoryDisplay(80, 32);
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        screen.Write("x\ny");
        display.Presents.Clear();
        screen.Write("\nz");
        Assert.Equal([(0, 0, 80, 2 * GlyphHeight)], display.Presents);
        Assert.True(CellLit(display, 0, 0) && CellLit(display, 0, 1));          // "y", then "z"
    }

    [Fact]
    public void ARequestedModeLaysTheGridOutAgainKeepingTheCursorsRow()
    {
        var display = new MemoryDisplay(160, 128);                    // 20x8 cells
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        screen.Write("0\n1\n2\n3\n4\n5 last");
        display.Presents.Clear();

        display.Request(80, 48);                                      // 10x3 cells: rows 3..5 stay
        Assert.Equal((10, 3, 1), (screen.Columns, screen.Rows, screen.ModeChanges));
        Assert.Equal([(0, 0, 80, 48)], display.Presents);
        Assert.True(CellLit(display, 0, 0) && CellLit(display, 0, 2) && CellLit(display, 5, 2));
        Assert.False(CellLit(display, 6, 2));

        screen.Write("!");
        Assert.True(CellLit(display, 6, 2));                          // the cursor kept its place in the row

        display.Presents.Clear();
        display.Request(80, 48);                                      // the same mode: nothing to do
        Assert.Empty(display.Presents);
        Assert.Equal(1, screen.ModeChanges);
    }

    [Fact]
    public void AFontThatIsNotPsfIsRefused()
        => Assert.Null(TextScreen.Create(new MemoryDisplay(8, 16), new byte[64]));

    [Fact]
    public void EdidPreferredModeComesFromTheFirstDetailedTiming()
    {
        var edid = new byte[128];
        new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 }.CopyTo(edid, 0);
        edid[54] = 0x01;                                // pixel clock, non-zero
        edid[56] = 1920 & 0xFF;
        edid[58] = (1920 >> 8) << 4;
        edid[59] = 1080 & 0xFF;
        edid[61] = (1080 >> 8) << 4;
        Assert.True(Edid.TryPreferredMode(edid, out int width, out int height));
        Assert.Equal((1920, 1080), (width, height));

        edid[54] = 0;                                   // a display descriptor, not a timing
        Assert.False(Edid.TryPreferredMode(edid, out _, out _));
        Assert.False(Edid.TryPreferredMode(edid.AsSpan(0, 100), out _, out _));
    }

    [Fact]
    public void EdidRefreshRateIsThePixelClockOverTheFramesTotalPixels()
    {
        // CEA-861 1080p60: 148.5 MHz over 2200 x 1125 pixels.
        var edid = new byte[128];
        new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 }.CopyTo(edid, 0);
        edid[54] = 14850 & 0xFF;
        edid[55] = 14850 >> 8;
        edid[56] = 1920 & 0xFF;
        edid[57] = 280 & 0xFF;
        edid[58] = (1920 >> 8) << 4 | 280 >> 8;
        edid[59] = 1080 & 0xFF;
        edid[60] = 45;
        edid[61] = (1080 >> 8) << 4;
        Assert.True(Edid.TryRefreshMillihertz(edid, out int millihertz));
        Assert.Equal(60_000, millihertz);

        edid[54] = edid[55] = 0;
        Assert.False(Edid.TryRefreshMillihertz(edid, out _));
    }
}

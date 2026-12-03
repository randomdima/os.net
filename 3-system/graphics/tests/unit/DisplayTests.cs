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

    /// <summary>
    /// An EDID 1.4 base block as a 27-inch QHD monitor sends it: maker "JSM", product 0x1234, a CVT reduced-blanking
    /// 2560×1440 timing (241.5 MHz, 2720×1481 total, as the device's firmware runs), its image 597×336 mm, the basic block's
    /// 60×34 cm, a serial number in the header and in a 0xFF descriptor, and the name "Jane 27Q".
    /// </summary>
    internal static byte[] MonitorEdid(int widthMm = 597, int heightMm = 336, int widthCm = 60, int heightCm = 34)
    {
        var edid = new byte[128];
        new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 }.CopyTo(edid, 0);
        int letters = ('J' - 'A' + 1) << 10 | ('S' - 'A' + 1) << 5 | ('M' - 'A' + 1);
        (edid[8], edid[9]) = ((byte)(letters >> 8), (byte)letters);
        (edid[10], edid[11]) = (0x34, 0x12);
        (edid[12], edid[13], edid[14], edid[15]) = (0x78, 0x56, 0x34, 0x12);         // the serial number
        (edid[18], edid[19], edid[21], edid[22]) = (1, 4, (byte)widthCm, (byte)heightCm);
        Span<byte> timing = edid.AsSpan(54, 18);
        (timing[0], timing[1]) = (24150 & 0xFF, 24150 >> 8);
        (timing[2], timing[3], timing[4]) = (2560 & 0xFF, 160, (2560 >> 8) << 4);
        (timing[5], timing[6], timing[7]) = (1440 & 0xFF, 41, (1440 >> 8) << 4);
        (timing[12], timing[13], timing[14]) = ((byte)widthMm, (byte)heightMm, (byte)((widthMm >> 8) << 4 | heightMm >> 8));
        edid[72 + 3] = 0xFF;
        "SN0001234567\n"u8.CopyTo(edid.AsSpan(72 + 5));
        edid[90 + 3] = 0xFC;
        "Jane 27Q\n    "u8.CopyTo(edid.AsSpan(90 + 5));
        edid[108 + 3] = 0x10;                                                           // a dummy descriptor
        edid[127] = (byte)(256 - edid.Take(127).Sum(b => (int)b) % 256);
        return edid;
    }

    [Fact]
    public void EdidParsesTheMonitorsNameSizeAndPreferredTimingButNoSerial()
    {
        EdidInfo monitor = Edid.Parse(MonitorEdid());
        Assert.NotNull(monitor);
        Assert.Equal(("JSM", (ushort)0x1234, "Jane 27Q", 1, 4), (monitor.Manufacturer, monitor.ProductCode, monitor.Name, monitor.Version, monitor.Revision));
        EdidTiming preferred = Assert.Single(monitor.Timings);
        Assert.Equal((241_500_000L, 2560, 1440, 2720, 1481), (preferred.PixelClockHertz, preferred.Width, preferred.Height, preferred.HorizontalTotal, preferred.VerticalTotal));
        Assert.Equal(59_951, preferred.RefreshMillihertz);
        Assert.Equal((597, 336), monitor.SizeMillimetres(preferred));
        Assert.Same(preferred, monitor.Find(2560, 1440, 2720, 1481));
        Assert.Null(monitor.Find(2560, 1440, 2720, 1500));
        Assert.Equal(new DisplayIdentity("Jane 27Q", 597, 336, 2560, 1440, 59_951), monitor.Identity());
        string described = monitor.Describe();
        Assert.Contains("597x336 mm", described);
        Assert.Contains("59.951 Hz", described);
        Assert.Contains("109 dpi", described);
        Assert.DoesNotContain("SN0001234567", described);
        Assert.DoesNotContain("12345678", described);
    }

    [Fact]
    public void EdidSizeFallsBackToTheBasicBlockAndAnAspectRatioIsNoSize()
    {
        EdidTiming timing;
        EdidInfo placeholder = Edid.Parse(MonitorEdid(widthMm: 16, heightMm: 9));     // a descriptor size the block disagrees with
        timing = placeholder.Preferred;
        Assert.Equal((600, 340), placeholder.SizeMillimetres(timing));
        EdidInfo aspect = Edid.Parse(MonitorEdid(widthMm: 0, heightMm: 0, widthCm: 0x4F, heightCm: 0));   // E-EDID 1.4: an aspect ratio
        Assert.Equal((0, 0), aspect.SizeMillimetres(aspect.Preferred));
        Assert.Equal((0, 0), (aspect.Identity().WidthMillimetres, aspect.Identity().HeightMillimetres));
    }

    [Fact]
    public void EdidWithABadChecksumIsRefused()
    {
        byte[] edid = MonitorEdid();
        edid[127]++;
        Assert.Null(Edid.Parse(edid));
        Assert.Null(Edid.Parse(edid.AsSpan(0, 100)));
    }

    [Fact]
    public void EdidReadsTheCtaExtensionsTimings()
    {
        byte[] base_ = MonitorEdid();
        base_[126] = 1;
        base_[127] = 0;
        base_[127] = (byte)(256 - base_.Take(127).Sum(b => (int)b) % 256);
        var extension = new byte[128];
        (extension[0], extension[1], extension[2]) = (0x02, 3, 4);
        Span<byte> timing = extension.AsSpan(4, 18);                                // CEA-861 1080p60
        (timing[0], timing[1]) = (14850 & 0xFF, 14850 >> 8);
        (timing[2], timing[3], timing[4]) = (1920 & 0xFF, 280 & 0xFF, (1920 >> 8) << 4 | 280 >> 8);
        (timing[5], timing[6], timing[7]) = (1080 & 0xFF, 45, (1080 >> 8) << 4);
        extension[127] = (byte)(256 - extension.Take(127).Sum(b => (int)b) % 256);
        EdidInfo monitor = Edid.Parse([.. base_, .. extension]);
        Assert.Equal(2, monitor.Timings.Count);
        Assert.Equal(60_000, monitor.Find(1920, 1080, 2200, 1125).RefreshMillihertz);
        Assert.Equal(2560, monitor.Preferred.Width);
    }

    /// <summary>
    /// A 144 Hz monitor: the range limits (48–144 Hz), a standard timing at 75 Hz, and its fast mode in a DisplayID 1.3
    /// type I timing (2560×1440, 2720×1525 total at 597.33 MHz, 144 Hz); and a base block that announces an extension that
    /// did not arrive.
    /// </summary>
    [Fact]
    public void EdidReadsRangeLimitsStandardAndDisplayIdTimingsAndSaysWhatArrived()
    {
        byte[] baseBlock = MonitorEdid();
        baseBlock[108 + 3] = 0xFD;                                                  // range limits instead of the dummy
        (baseBlock[108 + 5], baseBlock[108 + 6], baseBlock[108 + 7], baseBlock[108 + 8], baseBlock[108 + 9]) = (48, 144, 30, 230, 60);
        (baseBlock[38], baseBlock[39]) = ((byte)(1920 / 8 - 31), (byte)(3 << 6 | (75 - 60)));
        for (int at = 40; at < 54; at++)
            baseBlock[at] = 0x01;
        baseBlock[126] = 1;
        baseBlock[127] = 0;
        baseBlock[127] = (byte)(256 - baseBlock.Take(127).Sum(b => (int)b) % 256);

        EdidInfo alone = Edid.Parse(baseBlock);
        Assert.Equal((128, 1, 0), (alone.Bytes, alone.Extensions, alone.ExtensionBlocks.Count));
        Assert.Contains("1 extension block, none arrived", alone.DescribeAll().First());
        Assert.Equal(new EdidRangeLimits(48, 144, 30, 230, 600), alone.RangeLimits);
        Assert.Equal([(1920, 1080, 75)], alone.StandardTimings);
        Assert.Equal(144, alone.HighestRefreshHertz);

        var extension = new byte[128];
        (extension[0], extension[1], extension[2], extension[3], extension[4]) = (0x70, 0x13, 3 + 20, 0, 0);
        (extension[5], extension[6], extension[7]) = (0x03, 0, 20);                // a type I timing block, one descriptor
        Span<byte> t = extension.AsSpan(8, 20);
        int clock = 59733 - 1;                                                       // 597.33 MHz in 10 kHz steps, less one
        (t[0], t[1], t[2]) = ((byte)clock, (byte)(clock >> 8), (byte)(clock >> 16));
        (t[4], t[5], t[6], t[7]) = ((2560 - 1) & 0xFF, (2560 - 1) >> 8, 160 - 1, 0);
        (t[12], t[13], t[14], t[15]) = ((1440 - 1) & 0xFF, (1440 - 1) >> 8, 85 - 1, 0);
        extension[127] = (byte)(256 - extension.Take(127).Sum(b => (int)b) % 256);
        EdidInfo both = Edid.Parse([.. baseBlock, .. extension]);
        Assert.Equal(["DisplayID 1.3"], both.ExtensionBlocks);
        EdidTiming fast = both.Timings.Single(x => x.Source == "DisplayID type I");
        Assert.Equal((2560, 1440, 2720, 1525, 144_000), (fast.Width, fast.Height, fast.HorizontalTotal, fast.VerticalTotal, (fast.RefreshMillihertz + 500) / 1000 * 1000));
        Assert.Contains(both.DescribeAll(), line => line.Contains("2560x1440 at 14") && line.Contains("DisplayID type I"));
    }

    /// <summary>VK_KHR_display reports what the EDID says, and a display that says nothing has no size (0), not a made-up 96 dpi.</summary>
    [Fact]
    public unsafe void VulkanReportsTheEdidsSizeAndNativeResolutionOrNoSize()
    {
        var mode = new OsNet.Vulkan.VkExtent2D { width = 2560, height = 1440 };
        OsNet.Vulkan.VkDisplayPropertiesKHR sized = OsNet.Vulkan.Abi.VulkanAbi.Properties(7, mode, Edid.Parse(MonitorEdid()).Identity());
        Assert.Equal((597u, 336u), (sized.physicalDimensions.width, sized.physicalDimensions.height));
        Assert.Equal((2560u, 1440u), (sized.physicalResolution.width, sized.physicalResolution.height));
        Assert.Equal("Jane 27Q", System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)sized.displayName));

        OsNet.Vulkan.VkDisplayPropertiesKHR unknown = OsNet.Vulkan.Abi.VulkanAbi.Properties(7, mode, null);
        Assert.Equal((0u, 0u), (unknown.physicalDimensions.width, unknown.physicalDimensions.height));
        Assert.Equal((2560u, 1440u), (unknown.physicalResolution.width, unknown.physicalResolution.height));

        OsNet.Vulkan.VkDisplayPropertiesKHR other = OsNet.Vulkan.Abi.VulkanAbi.Properties(7, new OsNet.Vulkan.VkExtent2D { width = 1920, height = 1080 },
            new DisplayIdentity("TV", 1600, 900, 3840, 2160, 60_000));
        Assert.Equal((3840u, 2160u), (other.physicalResolution.width, other.physicalResolution.height));     // the panel's, not the mode shown
        Assert.Equal((1600u, 900u), (other.physicalDimensions.width, other.physicalDimensions.height));        // passed on: the UI's rule rejects an aspect ratio
    }

    /// <summary>GPU-Device-Plan.md R0: the console's surface read back whole, as the display shows it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void CaptureReadsTheSurfaceAsDrawn(int unlockedAttempts)
    {
        var display = new MemoryDisplay(100, 50);
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        screen.Write("ab\ncd");
        var pixels = new uint[100 * 50];
        ScreenCaptureResult result = screen.Capture(pixels, (y, row) => display.Row(y).CopyTo(row), unlockedAttempts, "memory");
        Assert.Equal(new ScreenCaptureResult(ScreenCaptureStatus.Captured, 100, 50, "memory"), result);
        for (int y = 0; y < 50; y++)
            Assert.True(display.Row(y).SequenceEqual(pixels.AsSpan(y * 100, 100)), $"row {y}");
    }

    [Fact]
    public void CaptureIntoTooSmallABufferSaysTheSize()
    {
        var display = new MemoryDisplay(100, 50);
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        int rows = 0;
        ScreenCaptureResult result = screen.Capture([], (_, _) => rows++, 4, "memory");
        Assert.Equal((ScreenCaptureStatus.BufferTooSmall, 100, 50), (result.Status, result.Width, result.Height));
        Assert.Equal(0, rows);
    }

    /// <summary>A draw that begins while the copy runs without the lock makes the copy start again: no torn frame.</summary>
    [Fact]
    public void ADrawDuringAnUnlockedCaptureIsNotTorn()
    {
        var display = new MemoryDisplay(100, 50);
        using TextScreen screen = TextScreen.Create(display, BlockFont());
        var pixels = new uint[100 * 50];
        int copies = 0;
        ScreenCaptureResult result = screen.Capture(pixels, (y, row) =>
        {
            if (y == 25 && copies++ == 0)
                screen.Write("x");                          // lands in row 0, already copied
            display.Row(y).CopyTo(row);
        }, unlockedAttempts: 4, "memory");
        Assert.Equal(ScreenCaptureStatus.Captured, result.Status);
        Assert.Equal(2, copies);
        Assert.True(CellLit(display, 0, 0));
        Assert.Equal(TextScreen.Foreground, pixels[8 * 100 + 3]);   // the cell drawn during the first copy
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 29)]
    [InlineData(1, 64)]
    [InlineData(5, 2560)]   // a row of the device's screen: past the 1024-pixel staging chunk, ending mid-chunk
    public unsafe void StreamingCopyEqualsAPlainOne(int offset, int count)
    {
        uint[] source = Enumerable.Range(1, 2600).Select(i => (uint)i * 2654435761u).ToArray();
        var copy = new uint[count];
        fixed (uint* start = source)
            ScanoutRead.CopyStreaming(start + offset, copy);
        Assert.Equal(source.Skip(offset).Take(count), copy);
    }

    [Fact]
    public void PixelsOfAnotherLayoutReadAsRgb()
    {
        uint[] pixels = [0xAA_11_22_33, 0x00_FF_80_01];
        ScanoutRead.ToRgb(pixels, PixelLayout.Rgb);
        Assert.Equal([0x11_22_33u, 0xFF_80_01u], pixels);

        pixels = [0x00_33_22_11];                           // red in the low byte
        ScanoutRead.ToRgb(pixels, new PixelLayout(0, 8, 8, 8, 16, 8));
        Assert.Equal(0x11_22_33u, pixels[0]);

        pixels = [0b11111_000000_00000u | 0b00000_111111_00000u << 16];  // 5-6-5 red in the low half, green in the high one
        ScanoutRead.ToRgb(pixels, new PixelLayout(11, 5, 21, 6, 0, 5));
        Assert.Equal(0xFF_FF_00u, pixels[0]);
    }
}

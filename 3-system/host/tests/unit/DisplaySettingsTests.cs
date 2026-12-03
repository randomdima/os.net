using OsNet.Devices;
using OsNet.Host;

namespace OsNet.Kernel.HostTests;

/// <summary>The system's display scale (IDisplaySettings): what configuration and the shell may set, and the waits that follow it.</summary>
public sealed class DisplaySettingsTests
{
    [Theory]
    [InlineData("auto", IDisplaySettings.Auto)]
    [InlineData("AUTO", IDisplaySettings.Auto)]
    [InlineData("150", 150)]
    [InlineData("125%", 125)]
    [InlineData(" 400 ", 400)]
    public void ScalesAreAutoOrStepsFrom100To400(string text, int percent)
    {
        Assert.True(DisplaySettingsService.TryParse(text, out int parsed));
        Assert.Equal(percent, parsed);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("75")]
    [InlineData("110")]
    [InlineData("425")]
    [InlineData("-150")]
    [InlineData("1.5")]
    [InlineData("big")]
    public void OtherValuesAreNotScales(string text)
        => Assert.False(DisplaySettingsService.TryParse(text, out _));

    [Fact]
    public void ConfigurationSetsTheStartAndABadValueLeavesTheDefaultLogged()
    {
        var log = new List<string>();
        Assert.Equal(175, new DisplaySettingsService("175", log.Add).ScalePercent);
        Assert.Equal(IDisplaySettings.Auto, new DisplaySettingsService("auto", log.Add).ScalePercent);
        Assert.Equal(200, new DisplaySettingsService(null, log.Add).ScalePercent);
        Assert.Equal(200, new DisplaySettingsService("130", log.Add).ScalePercent);
        Assert.Contains(log, line => line.Contains("Display:Scale=130"));
    }

    private sealed class Screen((int, int) mode, DisplayIdentity display) : IScreen
    {
        public IScreenLease TryAcquire() => null;
        public (int Width, int Height) Mode => mode;
        public int RefreshMillihertz => 60_000;
        public DisplayIdentity Display => display;
    }

    [Theory]
    [InlineData(2560, 1440, 597, 336, 1.0f)]       // 27-inch QHD, 109 dpi: the device's monitor
    [InlineData(2560, 1440, 527, 296, 1.25f)]      // 24-inch QHD, 122 dpi
    [InlineData(3840, 2160, 597, 336, 1.5f)]       // 27-inch 4K, 163 dpi
    [InlineData(2880, 1800, 302, 189, 2.5f)]       // a 14-inch laptop, 242 dpi
    [InlineData(3840, 2160, 1600, 900, 1.0f)]      // a TV's aspect ratio for a size
    [InlineData(2560, 1440, 0, 0, 1.0f)]           // no size
    [InlineData(2560, 1440, 300, 300, 1.0f)]       // not the pixels' shape
    public void AutoIsTheEnginesRuleOverTheDisplaysSize(int width, int height, int widthMm, int heightMm, float ratio)
        => Assert.Equal(ratio, DisplaySettingsService.AutoRatio(width, height, widthMm, heightMm));

    [Fact]
    public void TheRatioIsTheScaleOrForAutoTheDisplays()
    {
        var screen = new Screen((3840, 2160), new DisplayIdentity("Jane 27", 597, 336, 3840, 2160, 60_000));
        var settings = new DisplaySettingsService(null, _ => { }, () => screen);
        Assert.Equal(2f, settings.Ratio);
        settings.SetScale(IDisplaySettings.Auto);
        Assert.Equal(1.5f, settings.Ratio);
        Assert.Equal(1f, new DisplaySettingsService("auto", _ => { }).Ratio);       // no screen
    }

    [Fact]
    public void ACursorIsResampledForTheRatioItsHotSpotWithIt()
    {
        var cursor = new PointerCursor(2, 2, 1, 0, [0xFF000000, 0xFFFFFFFF, 0x00000000, 0xFFFF0000]);
        Assert.Same(cursor, cursor.ScaledTo(1));
        Assert.Same(PointerCursor.Hidden, PointerCursor.Hidden.ScaledTo(2));

        PointerCursor twice = cursor.ScaledTo(2);                                   // whole steps stay sharp
        Assert.Equal((4, 4, 2, 0, 2f), (twice.Width, twice.Height, twice.HotX, twice.HotY, twice.Scale));
        Assert.Equal([0xFF000000, 0xFF000000, 0xFFFFFFFF, 0xFFFFFFFF], twice.Pixels[..4].ToArray());
        Assert.Equal([0u, 0u, 0xFFFF0000, 0xFFFF0000], twice.Pixels[12..].ToArray());
        Assert.Same(twice, twice.ScaledTo(2));

        PointerCursor half = cursor.ScaledTo(1.5f);                                 // a pixel across two: an area mean, alpha weighted
        Assert.Equal((3, 3), (half.Width, half.Height));
        uint between = half.Pixels[1], over = half.Pixels[3];                       // black and white; black and transparent
        Assert.Equal(0xFFu, between >> 24);
        Assert.InRange(between & 0xFF, 127u, 128u);
        Assert.InRange(over >> 24, 127u, 128u);
        Assert.Equal(0u, over & 0x00FFFFFF);                                        // straight alpha: still black, not darkened

        var tall = new PointerCursor(12, 19, 0, 0, new uint[12 * 19]);
        PointerCursor fitted = tall.ScaledTo(4);                                    // 48x76 does not fit 64: as large as fits
        Assert.Equal(64, fitted.Height);
        Assert.True(fitted.Width <= 64 && fitted.Scale < 4);
    }

    [Fact]
    public async Task AChangeMovesTheVersionAndWakesAWaiterAndARefusalChangesNothing()
    {
        var settings = new DisplaySettingsService("auto", _ => { });
        long version = settings.Version;
        Task waiting = settings.WaitForChangeAsync(version);
        Assert.False(waiting.IsCompleted);

        Assert.False(settings.SetScale(90));
        Assert.Equal(version, settings.Version);
        Assert.True(settings.SetScale(150));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(150, settings.ScalePercent);
        Assert.Equal(version + 1, settings.Version);

        Assert.True(settings.SetScale(150));                            // the same scale: no change to wait for
        Assert.Equal(version + 1, settings.Version);
        Assert.True(settings.WaitForChangeAsync(version).IsCompleted);
    }
}

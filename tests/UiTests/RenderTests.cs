using System.Text.Json;
using OsNet.Ui.Dom;
using OsNet.Ui.Layout;
using OsNet.Ui.Paint;
using OsNet.Ui.Text;
using OsNet.Ui.Vulkan;
using Xunit.Abstractions;

namespace OsNet.Ui.Tests;

/// <summary>
/// The renderer's frames of the reference pages on lavapipe against Chromium's screenshots (UI-Engine-Plan.md §9). Without
/// Vulkan the tests pass and say so. OSNET_RENDER_DUMP=1 writes each frame and its difference to .tmp/ui-render.
/// </summary>
[Collection(TextPorts.Collection)]
public class RenderTests(ITestOutputHelper output)
{
    private static readonly Lazy<(UiDevice Device, string Problem)> Device = new(() =>
    {
        try
        {
            return (UiDevice.Create("ui-tests", screen: false, preferredDevice: "llvmpipe"), null);
        }
        catch (Exception e) when (e is VulkanException or DllNotFoundException or InvalidOperationException)
        {
            return (null, e.Message);
        }
    });

    private static readonly Lazy<GlyphCache> Glyphs = new(() => new GlyphCache((TextPort)TextPorts.Vendored));

    /// <summary>The frame of <paramref name="page"/>, or null when there is no Vulkan.</summary>
    internal (uint[] Pixels, int Width, int Height)? Render(string page)
    {
        (UiDevice device, string problem) = Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return null;
        }
        (Document _, LayoutEngine engine) = LayoutTests.Layout(page);
        var list = new DisplayList();
        new Painter(engine).Paint(list);
        using var renderer = new UiRenderer(device, Glyphs.Value, engine.Images);
        renderer.SetDisplayList(list);
        using var target = new UiOffscreen(device, list.Width, list.Height);
        uint[] first = target.Render(renderer).ToArray();
        // Frames again from the same renderer, through its other slots: each must be the first one again.
        for (int again = 0; again < 3; again++)
        {
            renderer.SetDisplayList(list);
            Assert.True(target.Render(renderer).SequenceEqual(first), $"{page}: frame {again + 2} differs from the first");
        }
        uint[] pixels = first;
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] &= 0xFFFFFF;
        output.WriteLine($"{page}: {list.Width}x{list.Height} on {device.Name}: {renderer.QuadCount} quads, {renderer.GlyphCount} glyphs, {renderer.ImageCount} images, {renderer.BatchCount} batches");
        return (pixels, list.Width, list.Height);
    }

    [Theory]
    [MemberData(nameof(PaintTests.Pages), MemberType = typeof(PaintTests))]
    public void FramesMatchChromium(string page)
    {
        if (Render(page) is not var (pixels, width, height))
            return;
        (int refWidth, int refHeight, uint[] reference) = Png.Read(Repository.Path("tests", "ui-reference", page + ".png"));
        Assert.Equal((refWidth, refHeight), (width, height));
        int over8 = 0, over32 = 0, worst = 0;
        var diff = new uint[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            int d = Math.Max(Math.Abs((int)(pixels[i] >> 16) - (int)(reference[i] >> 16)),
                Math.Max(Math.Abs((int)(pixels[i] >> 8 & 0xFF) - (int)(reference[i] >> 8 & 0xFF)), Math.Abs((int)(pixels[i] & 0xFF) - (int)(reference[i] & 0xFF))));
            worst = Math.Max(worst, d);
            over8 += d > 8 ? 1 : 0;
            over32 += d > 32 ? 1 : 0;
            diff[i] = d == 0 ? 0xFFFFFFu : d <= 8 ? 0xC0C0FFu : d <= 32 ? 0xFFC000u : 0xFF0000u;
        }
        double share8 = 100.0 * over8 / pixels.Length, share32 = 100.0 * over32 / pixels.Length;
        output.WriteLine($"{page}: {share8:0.000}% of pixels differ by more than 8, {share32:0.000}% by more than 32, worst {worst}");
        if (Environment.GetEnvironmentVariable("OSNET_RENDER_DUMP") == "1")
        {
            string directory = Repository.Path(".tmp", "ui-render");
            Directory.CreateDirectory(directory);
            Png.Write(Path.Combine(directory, page + ".actual.png"), width, height, pixels);
            Png.Write(Path.Combine(directory, page + ".diff.png"), width, height, diff);
        }
        Assert.True(share32 <= Budget32, $"{page}: {share32:0.000}% of pixels differ by more than 32 (budget {Budget32}%)");
        Assert.True(share8 <= Budget8, $"{page}: {share8:0.000}% of pixels differ by more than 8 (budget {Budget8}%)");
    }

    /// <summary>
    /// Shares of a frame's pixels allowed to differ from Chromium's by more than 8 and 32 of 255. What is left after
    /// layout, paint and text match: anti-aliasing of thin rounded rings and per-glyph rasterisation detail.
    /// </summary>
    private const double Budget8 = 2.0, Budget32 = 0.2;
}

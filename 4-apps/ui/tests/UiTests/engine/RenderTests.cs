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
    internal static readonly Lazy<(UiDevice Device, string Problem)> Device = new(() =>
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

    /// <summary>The same device kept to Vulkan 1.1: a render pass and 1.1's barriers.</summary>
    private static readonly Lazy<UiDevice> Vulkan11 = new(() => UiDevice.Create("ui-tests", surface: null, preferredDevice: "llvmpipe", vulkan13: false));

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
        if (Render(page) is var (pixels, width, height))
            Compare(page, pixels, width, height);
    }

    [Theory]
    [MemberData(nameof(PaintTests.Pages), MemberType = typeof(PaintTests))]
    public void Vulkan11DrawsTheSameFrames(string page)
    {
        (UiDevice device, string problem) = Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        Assert.True(device.Vulkan13, $"{device.Name}: the 1.3 path is the reference");
        Assert.False(Vulkan11.Value.Vulkan13);
        (DocumentView view, float _, float _) = IncrementalTests.View(page);
        Assert.Equal(Frame(device, view), Frame(Vulkan11.Value, view));
    }

    /// <summary>The page's interaction states (its osnet-state metas, Interaction-Plan.md U3.1) by page and variant name.</summary>
    public static TheoryData<string, string> States()
    {
        var data = new TheoryData<string, string>();
        foreach (string page in PaintTests.Pages)
        {
            string html = File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/pages", page + ".html"));
            foreach (System.Text.RegularExpressions.Match state in System.Text.RegularExpressions.Regex.Matches(html, "<meta\\s+name=\"osnet-state\"\\s+content=\"([^ ]+) "))
                data.Add(page, state.Groups[1].Value);
        }
        return data;
    }

    /// <summary>
    /// A state as the engine reaches it: the pointer moved onto the variant's element (just inside its border box's top
    /// left), with the primary button pressed there for :active, or Tab pressed until it has the focus; the frame against Chromium's rendering of that state.
    /// </summary>
    [Theory]
    [MemberData(nameof(States))]
    public void StatesMatchChromium(string page, string state)
    {
        (UiDevice device, string problem) = Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        string html = File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/pages", page + ".html"));
        string[] spec = System.Text.RegularExpressions.Regex.Match(html, $"<meta\\s+name=\"osnet-state\"\\s+content=\"{state} ([^\"]+)\"").Groups[1].Value.Split(' ');
        (DocumentView view, float width, float height) = IncrementalTests.View(page);
        if (spec[0] == "scroll")
        {
            // "scroll #ID|viewport X Y": scrolled as the wheel or keys would leave it, through the same offsets.
            Element scroller = spec[1] == "viewport" ? view.Document.DocumentElement : HitTestTests.ById(view.Document, spec[1].TrimStart('#'));
            Assert.True(view.Scroll.ScrollTo(scroller, int.Parse(spec[2]), int.Parse(spec[3])));
            Assert.Equal((int.Parse(spec[2]), int.Parse(spec[3])), view.Scroll.Offset(scroller));
            Assert.Equal(ViewChange.Repainted, view.Update(width, height));
            Compare($"{page}.{state}", Frame(device, view), view.List.Width, view.List.Height);
            return;
        }
        Element target = HitTestTests.ById(view.Document, spec[1].TrimStart('#'));
        if (spec[0] == "check")
        {
            // "check #ID": a click on the control, as the person would check it.
            Layout.LayoutRect control = view.Layout.BoxOf(target);
            var clicker = new Interaction(view, view.Style);
            clicker.PointerDown(Interaction.PrimaryButton, (control.X + control.Width / 2) / 64, (control.Y + control.Height / 2) / 64);
            clicker.PointerUp(Interaction.PrimaryButton, (control.X + control.Width / 2) / 64, (control.Y + control.Height / 2) / 64);
            clicker.PointerLeave();
            clicker.Focus(null, visible: false);                    // the reference has neither hover nor focus
            Assert.True(target.State.HasFlag(ElementState.Checked));
            view.Update(width, height);
            Compare($"{page}.{state}", Frame(device, view), view.List.Width, view.List.Height);
            return;
        }
        LayoutRect box = view.Layout.BoxOf(target);
        int x = box.X / 64 + 3, y = box.Y / 64 + 3;
        var interaction = new Interaction(view, view.Style);
        string[] states = spec[0].Split(',');
        if (states.Contains("hover"))
        {
            interaction.PointerMove(x, y);
            Assert.Same(target, interaction.Hovered);
        }
        if (states.Contains("active"))
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
        if (states.Contains("focus-visible"))
        {
            while (interaction.Focused != target)                      // as the keyboard gets there
            {
                interaction.KeyDown(UiKey.Tab, UiModifiers.None);
                Assert.NotNull(interaction.Focused);
            }
        }
        Assert.NotEqual(ViewChange.None, view.Update(width, height));
        Compare($"{page}.{state}", Frame(device, view), view.List.Width, view.List.Height);
    }

    internal static uint[] Frame(UiDevice device, DocumentView view)
    {
        using var renderer = new UiRenderer(device, Glyphs.Value, view.Layout.Images);
        renderer.SetDisplayList(view.List);
        using var offscreen = new UiOffscreen(device, view.List.Width, view.List.Height);
        uint[] pixels = offscreen.Render(renderer).ToArray();
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] &= 0xFFFFFF;
        return pixels;
    }

    /// <summary>A frame against the Chromium screenshot <paramref name="name"/>.png, within the budgets below.</summary>
    private void Compare(string name, uint[] pixels, int width, int height)
    {
        string page = name;
        (int refWidth, int refHeight, uint[] reference) = Png.Read(Repository.Path("4-apps/ui/tests/reference/expected", name + ".png"));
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
            string directory = Repository.Path(".tmp/ui-render");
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

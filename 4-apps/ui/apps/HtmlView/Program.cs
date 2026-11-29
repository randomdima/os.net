using System.Diagnostics;
using System.Text;
using OsNet.Ui;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Images;
using OsNet.Ui.Layout;
using OsNet.Ui.Paint;
using OsNet.Ui.Parsing;
using OsNet.Ui.Platform;
using OsNet.Ui.Style;
using OsNet.Ui.Text;
using OsNet.Ui.Vulkan;
using OsNet.Ui.App;

// htmlview PATH [SECONDS] [--size WxH] [--offscreen] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME] [--frames N] [--changes N [--target ID]] [--mailbox]:
// shows a markup file full screen (UI-Engine-Plan.md §4.11), drawing a frame only when something changed: the page, or
// the screen's size. SECONDS (before or after PATH) 0, the default, runs until the app is stopped; --hold ignores the
// stop request. Off screen (--offscreen, or no screen) it renders one frame at --size, or at the page's osnet-viewport.
// --dump writes the first frame as a binary PPM. --check fails when the page has errors. --fonts defaults to the app's
// fonts directory, else /disk/fonts. --device prefers a Vulkan device by name (llvmpipe: lavapipe). --frames N measures
// steady frames: the page painted and presented N more times, with what each costs the app thread and allocates.
// --changes N measures a paint-only and a layout change N times each, with each stage's cost, on the element with id
// --target ID (default: the one under the viewport's middle).
// On the screen it reports each click with the element under it (Input-Plan.md I5).
const string App = "htmlview";
ViewerOptions options = ViewerOptions.Parse(args, out string error);
if (options == null)
{
    Console.WriteLine($"{App}: {error}; usage: {App} PATH [SECONDS] [--size WxH] [--offscreen] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME] [--frames N] [--changes N [--target ID]] [--mailbox]");
    return 2;
}
if (!File.Exists(options.Path))
{
    Console.WriteLine($"{App}: {options.Path}: no such file");
    return 2;
}
if (!Directory.Exists(options.Fonts))
{
    Console.WriteLine($"{App}: no fonts at {options.Fonts} (--fonts DIR)");
    return 2;
}

var clock = Stopwatch.StartNew();
var text = TextPort.Load(options.Fonts);
var page = new UiPage(options.Path, text, new GlyphCache(text));
foreach (Diagnostic diagnostic in page.Diagnostics)
    Console.WriteLine($"{App}: {diagnostic}");
Console.WriteLine($"{App}: {options.Path}: {page.Diagnostics.Errors} errors, {page.Diagnostics.Count - page.Diagnostics.Errors} warnings, loaded in {clock.Elapsed.TotalMilliseconds:F1} ms");
if (options.Check && page.Diagnostics.Errors > 0)
    return 1;

UiSystemCheck.Result check = UiSystemCheck.Run(App, display: !options.Offscreen);
if (!check.Vulkan)
    return 3;
string noDisplay = options.Offscreen ? "asked for" : "the display's requirements are missing";
(int windowWidth, int windowHeight) = options.Size ?? UiHost.WindowSize(page);
using UiPlatform platform = options.Offscreen || !check.Display ? null : UiHost.OpenPlatform(App, windowWidth, windowHeight, out noDisplay);
CancellationToken stopping = options.Hold || platform == null ? CancellationToken.None : platform.Stopping;
// A lost device is made anew once, from the page as it is; a second loss gives the screen back to the console.
for (int attempt = 0; ; attempt++)
{
    try
    {
        return Show(page, options, platform, noDisplay, stopping);
    }
    catch (VulkanException e) when (e.DeviceLost && attempt == 0)
    {
        Console.WriteLine($"{App}: the GPU device was lost: starting again");
    }
    catch (VulkanException e)
    {
        Console.WriteLine($"{App}: {e.Message}");
        return 3;
    }
}

static int Show(UiPage page, ViewerOptions options, UiPlatform platform, string reason, CancellationToken stopping)
{
    using UiDevice device = UiDevice.Create(App, platform?.Surface, options.Device);
    using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
    using UiScreen screen = platform == null ? null : UiHost.OpenScreen(platform, device, renderer, options.Mailbox, out reason);
    if (screen == null)
    {
        (int width, int height) = options.Size ?? page.Viewport ?? (1280, 800);
        Console.WriteLine($"{App}: off screen ({reason}): {width}x{height} on {device.Name}");
        page.Render(renderer, width, height, App);
        using var target = new UiOffscreen(device, width, height);
        long started = Stopwatch.GetTimestamp();
        ReadOnlySpan<uint> frame = target.Render(renderer);
        Console.WriteLine($"{App}: frame drawn in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms (record, submit, wait)");
        if (options.Frames > 0)
        {
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < options.Frames; i++)
            {
                renderer.SetDisplayList(page.List);
                target.Render(renderer);
            }
            Console.WriteLine($"{App}: off screen over {options.Frames} frames: {Stopwatch.GetElapsedTime(start).TotalMilliseconds / options.Frames:F3} ms each (instances, record, submit, wait), " +
                $"{(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / options.Frames} B allocated per frame");
        }
        if (options.Changes > 0)
            page.MeasureChanges(renderer, width, height, () => { long t = Stopwatch.GetTimestamp(); target.Render(renderer); return Stopwatch.GetElapsedTime(t).TotalMilliseconds; }, options.Changes, options.Target, App);
        if (options.Dump != null)
        {
            Ppm.Write(options.Dump, frame, width, height);
            Console.WriteLine($"{App}: frame written to {options.Dump}");
        }
        return 0;
    }

    UiHost.Show(App, platform, device, renderer, screen, page, options.Seconds, stopping, readBack: options.Dump != null, afterFirstFrame: shown =>
    {
        if (options.Frames > 0)
            shown.MeasureFrames(renderer, screen, options.Frames, App);
        if (options.Changes > 0)
            shown.MeasureChanges(renderer, screen.Width, screen.Height, () => screen.Present(), options.Changes, options.Target, App);
        if (options.Dump != null && screen.FrameRead)
        {
            Ppm.Write(options.Dump, screen.Frame, screen.Width, screen.Height);
            Console.WriteLine($"{App}: frame written to {options.Dump}");
        }
    });
    return 0;
}

internal sealed class ViewerOptions
{
    public string Path;
    public int Seconds, Frames, Changes;
    public (int Width, int Height)? Size;
    public bool Offscreen, Check, Hold, Mailbox;
    public string Dump, Device, Target;
    public string Fonts = UiHost.DefaultFonts;

    public static ViewerOptions Parse(string[] args, out string error)
    {
        error = null;
        var options = new ViewerOptions();
        bool seconds = false;
        for (int i = 0; i < args.Length; i++)
        {
            string value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--offscreen":
                    options.Offscreen = true;
                    break;
                case "--check":
                    options.Check = true;
                    break;
                case "--hold":
                    options.Hold = true;
                    break;
                case "--mailbox":
                    options.Mailbox = true;
                    break;
                case "--size" when UiPage.ParseSize(value) is { } size:
                    options.Size = size;
                    i++;
                    break;
                case "--dump" when value != null:
                    options.Dump = value;
                    i++;
                    break;
                case "--fonts" when value != null:
                    options.Fonts = value;
                    i++;
                    break;
                case "--frames" when int.TryParse(value, out int frames) && frames > 0:
                    options.Frames = frames;
                    i++;
                    break;
                case "--changes" when int.TryParse(value, out int changes) && changes > 0:
                    options.Changes = changes;
                    i++;
                    break;
                case "--target" when value != null:
                    options.Target = value;
                    i++;
                    break;
                case "--device" when value != null:
                    options.Device = value;
                    i++;
                    break;
                default:
                    if (!seconds && int.TryParse(args[i], out int count) && count >= 0)
                    {
                        options.Seconds = count;
                        seconds = true;
                        break;
                    }
                    if (options.Path == null && !args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        options.Path = args[i];
                        break;
                    }
                    error = "unexpected argument '" + args[i] + "'";
                    return null;
            }
        }
        if (options.Path == null)
            error = "no file";
        return options.Path == null ? null : options;
    }
}

/// <summary>A frame (B8G8R8A8 words) as a binary PPM, as the samples dump theirs for the GPU harness.</summary>
internal static class Ppm
{
    public static void Write(string path, ReadOnlySpan<uint> pixels, int width, int height)
    {
        string directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        byte[] header = Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        // One write: the FAT driver writes through, so many small writes would each cost a disk round trip.
        var file = new byte[header.Length + width * height * 3];
        header.CopyTo(file, 0);
        int at = header.Length;
        foreach (uint pixel in pixels[..(width * height)])
        {
            file[at++] = (byte)(pixel >> 16);
            file[at++] = (byte)(pixel >> 8);
            file[at++] = (byte)pixel;
        }
        File.WriteAllBytes(path, file);
    }
}

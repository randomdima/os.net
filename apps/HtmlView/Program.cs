using System.Diagnostics;
using System.Text;
using OsNet.Ui;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Images;
using OsNet.Ui.Layout;
using OsNet.Ui.Paint;
using OsNet.Ui.Parsing;
using OsNet.Ui.Style;
using OsNet.Ui.Text;
using OsNet.Ui.Vulkan;

// htmlview PATH [SECONDS] [--size WxH] [--offscreen] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME] [--frames N]:
// shows a markup file full screen (UI-Engine-Plan.md §4.11), drawing a frame only when something changed: the page, or
// the screen's size. SECONDS (before or after PATH) 0, the default, runs until the app is stopped; --hold ignores the
// stop request. Off screen (--offscreen, or no screen) it renders one frame at --size, or at the page's osnet-viewport.
// --dump writes the first frame as a binary PPM. --check fails when the page has errors. --fonts defaults to the app's
// fonts directory, else /disk/fonts. --device prefers a Vulkan device by name (llvmpipe: lavapipe). --frames N measures
// steady frames: the page painted and presented N more times, with what each costs the app thread and allocates.
// On the screen it reports each click with the element under it (Input-Plan.md I5).
const string App = "htmlview";
ViewerOptions options = ViewerOptions.Parse(args, out string error);
if (options == null)
{
    Console.WriteLine($"{App}: {error}; usage: {App} PATH [SECONDS] [--size WxH] [--offscreen] [--dump PATH] [--check] [--hold] [--fonts DIR] [--device NAME]");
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
var page = new Page(options.Path, options.Fonts);
foreach (Diagnostic diagnostic in page.Diagnostics)
    Console.WriteLine($"{App}: {diagnostic}");
Console.WriteLine($"{App}: {options.Path}: {page.Diagnostics.Errors} errors, {page.Diagnostics.Count - page.Diagnostics.Errors} warnings, loaded in {clock.Elapsed.TotalMilliseconds:F1} ms");
if (options.Check && page.Diagnostics.Errors > 0)
    return 1;

CancellationToken stopping = options.Hold ? CancellationToken.None : StopToken.Get();
// A lost device is made anew once, from the page as it is; a second loss gives the screen back to the console.
for (int attempt = 0; ; attempt++)
{
    try
    {
        return Show(page, options, stopping);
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

static int Show(Page page, ViewerOptions options, CancellationToken stopping)
{
    using UiDevice device = UiDevice.Create(App, screen: !options.Offscreen, options.Device);
    using var renderer = new UiRenderer(device, page.Glyphs, page.Images);
    string reason = "asked for";
    using UiScreen screen = options.Offscreen ? null : UiScreen.TryCreate(device, renderer, mailbox: false, out reason);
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
        if (options.Dump != null)
        {
            Ppm.Write(options.Dump, frame, width, height);
            Console.WriteLine($"{App}: frame written to {options.Dump}");
        }
        return 0;
    }

    using PagePointer pointer = PagePointer.Open(page, App);         // before "on the screen": a test clicks once it reads that
    Console.WriteLine($"{App}: {screen.Width}x{screen.Height} on {device.Name}, on the screen");
    page.Render(renderer, screen.Width, screen.Height, App);
    double cost = screen.Present(readBack: options.Dump != null);
    Console.WriteLine($"{App}: first frame presented, {cost:F2} ms on the app thread");
    if (options.Frames > 0)
        page.MeasureFrames(renderer, screen, options.Frames, App);
    if (options.Dump != null && screen.FrameRead)
    {
        Ppm.Write(options.Dump, screen.Frame, screen.Width, screen.Height);
        Console.WriteLine($"{App}: frame written to {options.Dump}");
    }
    var clock = Stopwatch.StartNew();
    int frames = 1;
    // Nothing changes by itself: the screen's size is polled, and a frame is drawn only when it changed.
    while (!stopping.IsCancellationRequested && (options.Seconds == 0 || clock.Elapsed.TotalSeconds < options.Seconds))
    {
        if (!pointer.Process(250))
            stopping.WaitHandle.WaitOne(250);
        if (!screen.CheckResized())
            continue;
        Console.WriteLine($"{App}: the screen is now {screen.Width}x{screen.Height}: laid out again");
        page.Render(renderer, screen.Width, screen.Height, App);
        screen.Present();
        frames++;
    }
    Console.WriteLine($"{App}: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s");
    return 0;
}

/// <summary>A document with its stylesheets, styled, laid out and painted at a viewport's size on demand.</summary>
internal sealed class Page
{
    private readonly Document _document;
    private readonly StyleEngine _style;
    private readonly LayoutEngine _layout;
    private readonly DisplayList _list = new DisplayList();
    private readonly AtomTable _atoms;

    public Page(string path, string fonts)
    {
        var atoms = _atoms = new AtomTable();
        Diagnostics = new Diagnostics();
        string name = System.IO.Path.GetFileName(path);
        _document = MarkupParser.Parse(File.ReadAllText(path), name, atoms, Diagnostics);
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, Diagnostics) };
        Element head = _document.DocumentElement?.FirstElementChild;
        for (Element element = head?.Tag == KnownAtoms.Head ? head.FirstElementChild : null; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style && element.FirstChild is TextNode css)
                sheets.Add(CssStyleSheet.Parse(css.Data, name, CssOrigin.Author, atoms, Diagnostics));
            if (element.Tag == KnownAtoms.Meta && element.GetAttribute(atoms.Intern("name")) == "osnet-viewport")
                Viewport = ParseSize(element.GetAttribute(atoms.Intern("content")));
        }
        var textPort = TextPort.Load(fonts);
        Glyphs = new GlyphCache(textPort);
        _style = new StyleEngine(atoms, sheets, 1280, 800, Diagnostics);
        // U1's pages are static: every image is decoded (off this thread) before the first layout.
        Images.LoadAsync(_document, path, new FileResources(), Diagnostics).GetAwaiter().GetResult();
        _layout = new LayoutEngine(textPort, Diagnostics) { Images = Images };
    }

    public DisplayList List => _list;
    public Diagnostics Diagnostics { get; }
    public IGlyphCache Glyphs { get; }
    public ImageStore Images { get; } = new ImageStore();

    /// <summary>The size the page asks to be seen at (its osnet-viewport), if any.</summary>
    public (int Width, int Height)? Viewport { get; }

    public void Render(UiRenderer renderer, int width, int height, string app)
    {
        long start = Stopwatch.GetTimestamp();
        _style.SetViewport(width, height, _document);
        _style.Style(_document);
        long styled = Stopwatch.GetTimestamp();
        _layout.Layout(_document, width, height);
        long laidOut = Stopwatch.GetTimestamp();
        new Painter(_layout).Paint(_list);
        long painted = Stopwatch.GetTimestamp();
        renderer.SetDisplayList(_list);
        long consumed = Stopwatch.GetTimestamp();
        static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
        Console.WriteLine($"{app}: style {Ms(start, styled):F2} ms, layout {Ms(styled, laidOut):F2} ms, paint {Ms(laidOut, painted):F2} ms " +
            $"({_list.Commands.Count} commands), instances {Ms(painted, consumed):F2} ms ({renderer.QuadCount} quads, {renderer.GlyphCount} glyphs, {renderer.ImageCount} images, {renderer.BatchCount} draws)");
    }

    /// <summary>
    /// Steady frames: the page painted again into its display list, the renderer's instances rebuilt and a frame
    /// presented, <paramref name="frames"/> times after as many to warm up; the app thread's time and allocations per frame.
    /// </summary>
    public void MeasureFrames(UiRenderer renderer, UiScreen screen, int frames, string app)
    {
        var painter = new Painter(_layout);
        double paint = 0, instances = 0, present = 0, acquire = 0;
        long allocated = 0;
        for (int i = 0; i < 2 * frames; i++)
        {
            bool measured = i >= frames;
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            painter.Paint(_list);
            long painted = Stopwatch.GetTimestamp();
            renderer.SetDisplayList(_list);
            long built = Stopwatch.GetTimestamp();
            double presented = screen.Present();
            if (!measured)
                continue;
            paint += Stopwatch.GetElapsedTime(start, painted).TotalMilliseconds;
            instances += Stopwatch.GetElapsedTime(painted, built).TotalMilliseconds;
            present += presented;
            acquire += screen.LastAcquireMilliseconds;
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Console.WriteLine($"{app}: steady over {frames} frames: paint {paint / frames:F3} ms, instances {instances / frames:F3} ms, " +
            $"record, submit and present {present / frames:F3} ms (waiting for an image {acquire / frames:F2} ms), {allocated / frames} B allocated per frame");
    }

    /// <summary>The element under a screen pixel, as a selector would name it (<c>div#id.class</c>); "nothing" when none is.</summary>
    public string ElementAt(int x, int y)
    {
        Element element = _layout.ElementAt(_document, LayoutUnits.FromPixels(x + 0.5f), LayoutUnits.FromPixels(y + 0.5f));
        if (element == null)
            return "nothing";
        var name = new StringBuilder(_atoms.Name(element.Tag));
        if (element.Id != AtomTable.None)
            name.Append('#').Append(_atoms.Name(element.Id));
        foreach (int atom in element.Classes)
            name.Append('.').Append(_atoms.Name(atom));
        return name.ToString();
    }

    public static (int Width, int Height)? ParseSize(string text)
    {
        int x = text?.IndexOf('x') ?? -1;
        return x > 0 && int.TryParse(text.AsSpan(0, x), out int width) && int.TryParse(text.AsSpan(x + 1), out int height)
               && width is > 0 and <= 8192 && height is > 0 and <= 8192 ? (width, height) : null;
    }
}

internal sealed class ViewerOptions
{
    public string Path;
    public int Seconds, Frames;
    public (int Width, int Height)? Size;
    public bool Offscreen, Check, Hold;
    public string Dump, Device;
    public string Fonts = Directory.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "fonts")) ? System.IO.Path.Combine(AppContext.BaseDirectory, "fonts") : "/disk/fonts";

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
                case "--size" when Page.ParseSize(value) is { } size:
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

/// <summary>The app's stop request on os.net; none on stock .NET, where OsNet.Runtime is not there.</summary>
internal static class StopToken
{
    public static CancellationToken Get()
    {
        try
        {
            return FromRuntime();
        }
        catch (FileNotFoundException)
        {
            return CancellationToken.None;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static CancellationToken FromRuntime() => OsNet.Runtime.App.Current?.Stopping ?? CancellationToken.None;
}

/// <summary>
/// The input port on os.net (Input-Plan.md I5): clicks are reported with the element under them, which U3 builds on.
/// Stock .NET has no port (nor OsNet.Abstractions): only methods that are not inlined name its types.
/// </summary>
internal sealed class PagePointer : IDisposable
{
    private readonly Page _page;
    private readonly string _app;
    private readonly IDisposable _queue;

    private PagePointer(Page page, string app, IDisposable queue) => (_page, _app, _queue) = (page, app, queue);

    public static PagePointer Open(Page page, string app)
    {
        try
        {
            return new PagePointer(page, app, OpenQueue());
        }
        catch (FileNotFoundException)
        {
            return new PagePointer(page, app, null);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static IDisposable OpenQueue() => (OsNet.Runtime.App.Services?.GetService(typeof(OsNet.Devices.IInput)) as OsNet.Devices.IInput)?.Open();

    /// <summary>Waits up to <paramref name="milliseconds"/> for input and handles what came; false without a port (nothing waited).</summary>
    public bool Process(int milliseconds) => _queue != null && ProcessQueue(milliseconds);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool ProcessQueue(int milliseconds)
    {
        var queue = (OsNet.Devices.IInputQueue)_queue;
        if (!queue.Wait(milliseconds))
            return true;
        while (queue.TryRead(out OsNet.Devices.InputEvent e))
        {
            if (e.Kind == OsNet.Devices.InputEventKind.ButtonDown)
                Console.WriteLine($"{_app}: click {e.Button} at {e.X},{e.Y} on {_page.ElementAt(e.X, e.Y)}");
        }
        return true;
    }

    public void Dispose() => _queue?.Dispose();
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

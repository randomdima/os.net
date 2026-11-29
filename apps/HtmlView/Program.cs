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
var page = new Page(options.Path, text, new GlyphCache(text));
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
    using UiScreen screen = options.Offscreen ? null : UiScreen.TryCreate(device, renderer, options.Mailbox, out reason);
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

    using PagePointer pointer = PagePointer.Open(page, App);         // before "on the screen": a test clicks once it reads that
    Console.WriteLine($"{App}: {screen.Width}x{screen.Height} on {device.Name}, on the screen");
    page.Render(renderer, screen.Width, screen.Height, App);
    pointer.Settle();
    double cost = screen.Present(readBack: options.Dump != null);
    Console.WriteLine($"{App}: first frame presented, {cost:F2} ms on the app thread");
    if (options.Frames > 0)
        page.MeasureFrames(renderer, screen, options.Frames, App);
    if (options.Changes > 0)
        page.MeasureChanges(renderer, screen.Width, screen.Height, () => screen.Present(), options.Changes, options.Target, App);
    if (options.Dump != null && screen.FrameRead)
    {
        Ppm.Write(options.Dump, screen.Frame, screen.Width, screen.Height);
        Console.WriteLine($"{App}: frame written to {options.Dump}");
    }
    var clock = Stopwatch.StartNew();
    int frames = 1;
    var session = new Session(page, App);
    var timings = new FrameTimings();
    // Allocation per frame is counted after the first second, past first-use costs (JIT, caches filling).
    long loopAllocated = -1;
    int warmFrames = 0;
    // A frame is drawn only when the page changed (Interaction-Plan.md §4.1): input, or the screen's size, which is polled.
    while (!stopping.IsCancellationRequested && (options.Seconds == 0 || clock.Elapsed.TotalSeconds < options.Seconds))
    {
        int blink = pointer.Tick();
        // While something animates, frames follow one another, paced by presentation; otherwise wait for input or the caret.
        int wait = page.View.NeedsFrames ? 0 : blink >= 0 ? Math.Min(250, blink) : 250;
        if (!pointer.Process(wait))
            stopping.WaitHandle.WaitOne(wait);
        pointer.Tick();
        if (pointer.TakeNavigation() is { } navigation && (navigation.Href != null ? session.Follow(navigation.Href) : session.Go(navigation.Steps)) is { } next)
        {
            page = next;
            renderer.SetImages(page.Images);
            pointer.SetPage(page);
        }
        bool resized = screen.CheckResized();
        if (resized)
            Console.WriteLine($"{App}: the screen is now {screen.Width}x{screen.Height}: laid out again");
        long frameStart = Stopwatch.GetTimestamp();
        if (!page.Render(renderer, screen.Width, screen.Height, resized ? App : null))
        {
            pointer.OldestInput = 0;                            // input that changed nothing is shown by no frame
            continue;
        }
        screen.Present();
        long presented = Stopwatch.GetTimestamp();
        frames++;
        timings.Frame(frameStart, presented, pointer.OldestInput);
        pointer.OldestInput = 0;
        pointer.Settle();
        if (loopAllocated < 0 && clock.ElapsedMilliseconds >= 1000)
            (loopAllocated, warmFrames) = (GC.GetAllocatedBytesForCurrentThread(), frames);
    }
    string allocation = loopAllocated >= 0 && frames > warmFrames
        ? $", {(GC.GetAllocatedBytesForCurrentThread() - loopAllocated) / (frames - warmFrames)} B allocated per frame after the first second" : "";
    Console.WriteLine($"{App}: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s{allocation}");
    timings.Report(App);
    return 0;
}

/// <summary>A document with its stylesheets, styled, laid out and painted at a viewport's size on demand.</summary>
internal sealed class Page
{
    private readonly Document _document;
    private readonly LayoutEngine _layout;
    private readonly DocumentView _view;
    private readonly AtomTable _atoms;

    /// <summary>Loads the document at <paramref name="path"/>; the text port and glyph cache are shared by every page a viewer shows.</summary>
    public Page(string path, TextPort textPort, GlyphCache glyphs)
    {
        Path = path;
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
            if (element.Tag == KnownAtoms.Link && element.GetAttribute(KnownAtoms.Rel) == "stylesheet" && element.GetAttribute(KnownAtoms.Href) is { } href)
            {
                // Linked stylesheets load beside the document (Interaction-Plan.md §4.5), in order with the style elements.
                string sheet = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? "", Uri.UnescapeDataString(href));
                if (File.Exists(sheet))
                    sheets.Add(CssStyleSheet.Parse(File.ReadAllText(sheet), System.IO.Path.GetFileName(sheet), CssOrigin.Author, atoms, Diagnostics));
                else
                    Console.WriteLine($"htmlview: {name}: no stylesheet {href}");
            }
            if (element.Tag == KnownAtoms.Meta && element.GetAttribute(atoms.Intern("name")) == "osnet-viewport")
                Viewport = ParseSize(element.GetAttribute(atoms.Intern("content")));
        }
        Glyphs = glyphs;
        Text = textPort;
        var style = new StyleEngine(atoms, sheets, 1280, 800, Diagnostics);
        // U1's pages are static: every image is decoded (off this thread) before the first layout.
        Images.LoadAsync(_document, path, new FileResources(), Diagnostics).GetAwaiter().GetResult();
        _layout = new LayoutEngine(textPort, Diagnostics) { Images = Images };
        _view = new DocumentView(_document, style, _layout);
    }

    public string Path { get; }
    public TextPort Text { get; }

    /// <summary>The fragment the page was loaded with (<c>page.html#id</c>), whose element becomes <c>:target</c>; null without one.</summary>
    public string Fragment { get; init; }
    public Document Document => _document;
    public DisplayList List => _view.List;
    public Diagnostics Diagnostics { get; }
    public IGlyphCache Glyphs { get; }
    public ImageStore Images { get; } = new ImageStore();

    /// <summary>The size the page asks to be seen at (its osnet-viewport), if any.</summary>
    public (int Width, int Height)? Viewport { get; }

    /// <summary>Brings the renderer up to date with the page at this size; false when nothing changed. <paramref name="app"/>: print what each stage cost.</summary>
    public bool Render(UiRenderer renderer, int width, int height, string app = null)
    {
        ViewChange change = _view.Update(width, height);
        if (change == ViewChange.None)
            return false;
        long start = Stopwatch.GetTimestamp();
        renderer.SetDisplayList(_view.List);
        LastInstancesMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (app != null)
            Console.WriteLine($"{app}: style {_view.StyleMilliseconds:F2} ms, layout {_view.LayoutMilliseconds:F2} ms, paint {_view.PaintMilliseconds:F2} ms " +
                $"({_view.List.Commands.Count} commands), instances {LastInstancesMilliseconds:F2} ms ({renderer.QuadCount} quads, {renderer.GlyphCount} glyphs, {renderer.ImageCount} images, {renderer.BatchCount} draws)");
        return true;
    }

    public DocumentView View => _view;
    public double LastInstancesMilliseconds { get; private set; }

    /// <summary>
    /// Steady frames: the page painted again into its display list, the renderer's instances rebuilt and a frame
    /// presented, <paramref name="frames"/> times after as many to warm up; the app thread's time and allocations per frame.
    /// </summary>
    public void MeasureFrames(UiRenderer renderer, UiScreen screen, int frames, string app)
    {
        var painter = new Painter(_layout);
        DisplayList list = _view.List;
        double paint = 0, instances = 0, present = 0, acquire = 0;
        long allocated = 0;
        for (int i = 0; i < 2 * frames; i++)
        {
            bool measured = i >= frames;
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            painter.Paint(list);
            long painted = Stopwatch.GetTimestamp();
            renderer.SetDisplayList(list);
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
        Element element = _view.List.HitTest(x, y).Element;
        return element == null ? "nothing" : ElementName(element);
    }

    private static Element FindById(Element element, int id)
    {
        if (element.Id == id)
            return element;
        for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
        {
            if (FindById(child, id) is { } found)
                return found;
        }
        return null;
    }

    public string Name(Element element) => ElementName(element);

    private string ElementName(Element element)
    {
        var name = new StringBuilder(_atoms.Name(element.Tag));
        if (element.Id != AtomTable.None)
            name.Append('#').Append(_atoms.Name(element.Id));
        foreach (int atom in element.Classes)
            name.Append('.').Append(_atoms.Name(atom));
        return name.ToString();
    }

    /// <summary>
    /// The change paths (Interaction-Plan.md U3.0): the element under the viewport's middle gets a paint-only change (its
    /// background) and a layout change (its left padding), <paramref name="changes"/> times each after as many to warm up;
    /// what each stage and the frame cost per change, and what a change allocates on this thread.
    /// </summary>
    public void MeasureChanges(UiRenderer renderer, int width, int height, Func<double> frame, int changes, string targetId, string app)
    {
        Element target = targetId != null ? FindById(_document.DocumentElement, _atoms.Intern(targetId))
            : _view.List.HitTest(width / 2, height / 2).Element;
        target ??= _document.DocumentElement;
        int styleAttribute = _atoms.Intern("style");
        string original = target.GetAttribute(styleAttribute);
        string[][] variants = [["background-color: #fedcba", "background-color: #abcdef"], ["padding-left: 1px", "padding-left: 2px"]];
        string[] names = ["paint-only", "layout"];
        for (int kind = 0; kind < variants.Length; kind++)
        {
            double style = 0, layout = 0, paint = 0, instances = 0, present = 0;
            long allocated = 0;
            ViewChange seen = ViewChange.None;
            for (int i = 0; i < 2 * changes; i++)
            {
                bool measured = i >= changes;
                long before = GC.GetAllocatedBytesForCurrentThread();
                target.SetAttribute(styleAttribute, (original != null ? original + "; " : "") + variants[kind][i % 2]);
                Render(renderer, width, height);
                double shown = frame();
                if (!measured)
                    continue;
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                style += _view.StyleMilliseconds;
                layout += _view.LayoutMilliseconds;
                paint += _view.PaintMilliseconds;
                instances += LastInstancesMilliseconds;
                present += shown;
                seen = _view.LayoutMilliseconds > 0 ? ViewChange.LaidOut : ViewChange.Repainted;
            }
            Console.WriteLine($"{app}: {names[kind]} change on {ElementName(target)} over {changes} ({seen}): style {style / changes:F3} ms, layout {layout / changes:F3} ms, " +
                $"paint {paint / changes:F3} ms, instances {instances / changes:F3} ms, frame {present / changes:F3} ms, {allocated / changes} B allocated per change");
        }
        if (original != null)
            target.SetAttribute(styleAttribute, original);
        else
            target.RemoveAttribute(styleAttribute);
        Render(renderer, width, height);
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
    public int Seconds, Frames, Changes;
    public (int Width, int Height)? Size;
    public bool Offscreen, Check, Hold, Mailbox;
    public string Dump, Device, Target;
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
                case "--mailbox":
                    options.Mailbox = true;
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
/// The input port on os.net (Input-Plan.md I5; Interaction-Plan.md U3.1): pointer events go to the page's
/// <see cref="Interaction"/>, moves coalesced to the last of a batch, so hover and active styles follow them; clicks are
/// reported with the element they went to; the cursor's image follows the CSS <c>cursor</c> under the pointer.
/// Stock .NET has no port (nor OsNet.Abstractions): only methods that are not inlined name its types.
/// </summary>
internal sealed class PagePointer : IDisposable
{
    private readonly string _app;
    private readonly IDisposable _queue;
    private Page _page;
    private Interaction _interaction;
    private int _cursor = -1;
    private (string Href, int Steps)? _navigation;

    private PagePointer(Page page, string app, IDisposable queue)
    {
        (_app, _queue) = (app, queue);
        if (queue != null)
            SetPage(page);
    }

    /// <summary>Input goes to <paramref name="page"/> from now on, with its fragment's element as <c>:target</c>.</summary>
    public void SetPage(Page page)
    {
        _page = page;
        if (_queue == null)
            return;
        _interaction = new Interaction(page.View, page.View.Style);
        _interaction.Dispatched += Report;
        _interaction.NavigationRequested += href => _navigation = (href, 0);
        _pendingFragment = page.Fragment;
        _cursor = -1;
    }

    private string _pendingFragment;

    /// <summary>After a frame: a newly loaded page's fragment becomes its target, scrolled into view, now that it is laid out.</summary>
    public void Settle()
    {
        if (_pendingFragment == null || _interaction == null)
            return;
        _interaction.SetTarget(_pendingFragment);
        _pendingFragment = null;
    }

    /// <summary>A link followed (an href) or a step through the history (Alt+Left: -1, Alt+Right: +1) since the last call.</summary>
    public (string Href, int Steps)? TakeNavigation()
    {
        (string, int)? navigation = _navigation;
        _navigation = null;
        return navigation;
    }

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

    private void Report(UiEvent e)
    {
        if (e.Type == UiEventType.Click)
            Console.WriteLine($"{_app}: click {(e.Button == Interaction.PrimaryButton ? "Left" : e.Button.ToString())} at {e.X},{e.Y} on {_page.Name(e.Target)}");
        else if (e.Type == UiEventType.Change && e.Target.Control is { } control)
            Console.WriteLine($"{_app}: change on {_page.Name(e.Target)}: {(control.IsText ? $"value '{control.Value}'" : control.Checked ? "checked" : "unchecked")}");
    }

    /// <summary>Waits up to <paramref name="milliseconds"/> for input and handles what came; false without a port (nothing waited).</summary>
    public bool Process(int milliseconds) => _queue != null && ProcessQueue(milliseconds);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool ProcessQueue(int milliseconds)
    {
        var queue = (OsNet.Devices.IInputQueue)_queue;
        if (!queue.Wait(milliseconds))
            return true;
        (int X, int Y)? move = null;
        while (queue.TryRead(out OsNet.Devices.InputEvent e))
        {
            if (OldestInput == 0)
                OldestInput = e.Timestamp;                      // the input the next frame shows, for its latency
            if (e.Kind == OsNet.Devices.InputEventKind.PointerMove)
            {
                move = (e.X, e.Y);
                continue;
            }
            if (move is { } pending)
                _interaction.PointerMove(pending.X, pending.Y);
            move = null;
            if (e.IsKey)
                Key(e);
            else if (e.Kind == OsNet.Devices.InputEventKind.Wheel)
                _interaction.Wheel(e.DeltaX, e.DeltaY, e.X, e.Y);
            else if (e.Kind is OsNet.Devices.InputEventKind.ButtonDown or OsNet.Devices.InputEventKind.ButtonUp)
            {
                int button = e.Button switch
                {
                    OsNet.Devices.PointerButton.Left => 0, OsNet.Devices.PointerButton.Middle => 1, OsNet.Devices.PointerButton.Right => 2,
                    OsNet.Devices.PointerButton.Back => 3, _ => 4,
                };
                if (e.Kind == OsNet.Devices.InputEventKind.ButtonDown)
                    _interaction.PointerDown(button, e.X, e.Y);
                else
                    _interaction.PointerUp(button, e.X, e.Y);
            }
        }
        if (move is { } last)
            _interaction.PointerMove(last.X, last.Y);
        if (_interaction.Cursor != _cursor)
        {
            _cursor = _interaction.Cursor;
            queue.SetCursor(Cursors.For(_cursor));
        }
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void Key(in OsNet.Devices.InputEvent e)
    {
        UiKey key = e.Key switch
        {
            OsNet.Devices.NamedKey.Tab => UiKey.Tab, OsNet.Devices.NamedKey.Enter => UiKey.Enter, OsNet.Devices.NamedKey.Escape => UiKey.Escape,
            OsNet.Devices.NamedKey.Backspace => UiKey.Backspace, OsNet.Devices.NamedKey.Delete => UiKey.Delete,
            OsNet.Devices.NamedKey.ArrowLeft => UiKey.ArrowLeft, OsNet.Devices.NamedKey.ArrowRight => UiKey.ArrowRight,
            OsNet.Devices.NamedKey.ArrowUp => UiKey.ArrowUp, OsNet.Devices.NamedKey.ArrowDown => UiKey.ArrowDown,
            OsNet.Devices.NamedKey.Home => UiKey.Home, OsNet.Devices.NamedKey.End => UiKey.End,
            OsNet.Devices.NamedKey.PageUp => UiKey.PageUp, OsNet.Devices.NamedKey.PageDown => UiKey.PageDown,
            OsNet.Devices.NamedKey.Character when e.Text == ' ' => UiKey.Space,
            _ => UiKey.Other,
        };
        UiModifiers modifiers = (e.Modifiers.HasFlag(OsNet.Devices.KeyModifiers.Shift) ? UiModifiers.Shift : 0)
                                | (e.Modifiers.HasFlag(OsNet.Devices.KeyModifiers.Control) ? UiModifiers.Control : 0)
                                | (e.Modifiers.HasFlag(OsNet.Devices.KeyModifiers.Alt) ? UiModifiers.Alt : 0)
                                | (e.Modifiers.HasFlag(OsNet.Devices.KeyModifiers.Meta) ? UiModifiers.Meta : 0);
        if (e.Kind == OsNet.Devices.InputEventKind.KeyUp)
        {
            _interaction.KeyUp(key, modifiers);
            return;
        }
        // The viewer's own keys (§4.5): back and forward through the history, not the page's.
        if (modifiers == UiModifiers.Alt && key is UiKey.ArrowLeft or UiKey.ArrowRight)
        {
            _navigation = (null, key == UiKey.ArrowLeft ? -1 : 1);
            return;
        }
        _interaction.KeyDown(key, modifiers, e.Text);
    }

    /// <summary>The timestamp (Stopwatch ticks, the input service's) of the oldest input not yet shown in a frame; 0 when none.</summary>
    public long OldestInput { get; set; }

    /// <summary>The caret's blink: milliseconds until the page next changes by itself, or -1 when it does not.</summary>
    public int Tick() => _interaction?.Tick() ?? -1;

    public void Dispose() => _queue?.Dispose();
}

/// <summary>
/// What frames cost (Interaction-Plan.md U3.7): the app thread's time from bringing the page up to date to the present
/// call's return, and for frames that showed input, the time from the oldest such input's timestamp (when the input service
/// took it) to that present. Kept in arrays made up front, so measuring allocates nothing; reported at the end.
/// </summary>
internal sealed class FrameTimings
{
    private readonly double[] _frames = new double[8192], _inputs = new double[1024];
    private int _frameCount, _inputCount;

    public void Frame(long start, long presented, long input)
    {
        if (_frameCount < _frames.Length)
            _frames[_frameCount++] = Stopwatch.GetElapsedTime(start, presented).TotalMilliseconds;
        if (input != 0 && _inputCount < _inputs.Length)
            _inputs[_inputCount++] = Stopwatch.GetElapsedTime(input, presented).TotalMilliseconds;
    }

    public void Report(string app)
    {
        if (_frameCount > 0)
            Console.WriteLine($"{app}: frame on the app thread (update to presented): median {Percentile(_frames, _frameCount, 0.5):F3} ms, p90 {Percentile(_frames, _frameCount, 0.9):F3} ms over {_frameCount}");
        if (_inputCount > 0)
            Console.WriteLine($"{app}: input to presented: median {Percentile(_inputs, _inputCount, 0.5):F2} ms, max {Percentile(_inputs, _inputCount, 1):F2} ms over {_inputCount} (the display adds its present to shown)");
    }

    private static double Percentile(double[] values, int count, double p)
    {
        Array.Sort(values, 0, count);
        return values[Math.Min(count - 1, (int)(p * count))];
    }
}

/// <summary>
/// The viewer's documents (Interaction-Plan.md §4.5): the one shown, and the history behind and ahead of it. Links load
/// relative to the current document; a document that cannot be loaded is reported and nothing changes.
/// </summary>
internal sealed class Session(Page first, string app)
{
    private readonly List<string> _back = new List<string>(), _forward = new List<string>();
    private Page _current = first;
    private string _currentUrl = first.Path;

    public Page Follow(string href)
    {
        string url = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_current.Path) ?? "/", Uri.UnescapeDataString(href)));
        Page next = Load(url);
        if (next == null)
            return null;
        _back.Add(_currentUrl);
        _forward.Clear();
        return Show(next, url);
    }

    /// <summary>Back (-1) or forward (+1) through the history; null at its end.</summary>
    public Page Go(int steps)
    {
        List<string> from = steps < 0 ? _back : _forward, to = steps < 0 ? _forward : _back;
        if (from.Count == 0)
            return null;
        string url = from[^1];
        Page next = Load(url);
        if (next == null)
            return null;
        from.RemoveAt(from.Count - 1);
        to.Add(_currentUrl);
        return Show(next, url);
    }

    private Page Show(Page page, string url)
    {
        (_current, _currentUrl) = (page, url);
        return page;
    }

    private Page Load(string url)
    {
        int hash = url.IndexOf('#');
        string path = hash >= 0 ? url[..hash] : url, fragment = hash >= 0 ? url[(hash + 1)..] : null;
        if (!File.Exists(path))
        {
            Console.WriteLine($"{app}: no document {path}");
            return null;
        }
        long start = Stopwatch.GetTimestamp();
        var page = new Page(path, _current.Text, (GlyphCache)_current.Glyphs) { Fragment = fragment };
        foreach (Diagnostic diagnostic in page.Diagnostics)
            Console.WriteLine($"{app}: {diagnostic}");
        Console.WriteLine($"{app}: loaded {url} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
        return page;
    }
}

/// <summary>Pointer images for the CSS cursors htmlview shows (the system's arrow for the rest): black outline, white inside.</summary>
internal static class Cursors
{
    private static OsNet.Devices.PointerCursor s_hand, s_beam;

    public static OsNet.Devices.PointerCursor For(int keyword)
    {
        if (keyword == OsNet.Ui.Css.CssKeywords.None)
            return OsNet.Devices.PointerCursor.Hidden;
        if (keyword == OsNet.Ui.Css.CssKeywords.Pointer)
            return s_hand ??= Draw(5, 0,
            [
                "    XX",
                "   X..X",
                "   X..X",
                "   X..X",
                "   X..XXX",
                "   X..X..XXX",
                "XX X..X..X..XX",
                "X..X..X..X..X.X",
                "X...X........X",
                " X...........X",
                "  X..........X",
                "  X.........X",
                "   X........X",
                "    X......X",
                "    XXXXXXXX",
            ]);
        if (keyword == OsNet.Ui.Css.CssKeywords.Text)
            return s_beam ??= Draw(3, 8,
            [
                "XXX.XXX",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "   X",
                "XXX.XXX",
            ]);
        return null;
    }

    private static OsNet.Devices.PointerCursor Draw(int hotX, int hotY, string[] rows)
    {
        int width = rows.Max(r => r.Length);
        var pixels = new uint[width * rows.Length];
        for (int y = 0; y < rows.Length; y++)
            for (int x = 0; x < rows[y].Length; x++)
                pixels[y * width + x] = rows[y][x] switch { 'X' => 0xFF000000, '.' => 0xFFFFFFFF, _ => 0 };
        return new OsNet.Devices.PointerCursor(width, rows.Length, hotX, hotY, pixels);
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

using System.Diagnostics;
using System.Text;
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

namespace OsNet.Ui.App;

/// <summary>A document with its stylesheets, styled, laid out and painted at a viewport's size on demand.</summary>
public sealed class UiPage
{
    private readonly Document _document;
    private readonly LayoutEngine _layout;
    private readonly DocumentView _view;
    private readonly AtomTable _atoms;

    /// <summary>Loads the document at <paramref name="path"/>; the text port and glyph cache are shared by every page a viewer shows.</summary>
    public UiPage(string path, TextPort textPort, GlyphCache glyphs) : this(path, File.ReadAllText(path), textPort, glyphs)
    {
    }

    /// <summary>
    /// A document from <paramref name="markup"/> (an app's UI written in code), as if it were the file <paramref name="path"/>:
    /// linked stylesheets and images resolve beside it.
    /// </summary>
    public UiPage(string path, string markup, TextPort textPort, GlyphCache glyphs)
    {
        Path = path;
        var atoms = _atoms = new AtomTable();
        Diagnostics = new Diagnostics();
        string name = System.IO.Path.GetFileName(path);
        _document = MarkupParser.Parse(markup, name, atoms, Diagnostics);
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
                    Console.WriteLine($"{name}: no stylesheet {href}");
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

    /// <summary>Called on the UI thread before each frame is brought up to date: work queued for the page (Razor's dispatcher).</summary>
    public Action BeforeFrame { get; set; }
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

    /// <summary>
    /// A frame after the first was presented (System-UI-Plan.md U5.6): its stages' times, and its whole time on the app
    /// thread from the update to the present, in milliseconds. Raised on the UI thread.
    /// </summary>
    public event Action<FrameCosts> Presented;

    internal void OnPresented(double frameMilliseconds)
        => Presented?.Invoke(new FrameCosts(_view.StyleMilliseconds, _view.LayoutMilliseconds, _view.PaintMilliseconds, LastInstancesMilliseconds, frameMilliseconds));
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
    /// what each stage and the frame cost per change, and what a change allocates on this thread. Then the paint-only change
    /// made by a click handler (Components-Plan.md §4.6): a press and release over the element, dispatched to a listener on
    /// it, which toggles the background as a class whose rule sets a colour would.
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
        MeasureClicks(renderer, width, height, frame, changes, target, original, variants[0], app);
        if (original != null)
            target.SetAttribute(styleAttribute, original);
        else
            target.RemoveAttribute(styleAttribute);
        Render(renderer, width, height);
    }

    private void MeasureClicks(UiRenderer renderer, int width, int height, Func<double> frame, int changes, Element target, string original, string[] variant, string app)
    {
        Layout.LayoutRect box = _layout.BoxOf(target);
        (int scrollX, int scrollY) = _view.Scroll.Offset(_document.DocumentElement);
        int x = (box.X + box.Width / 2) / 64 - scrollX, y = (box.Y + box.Height / 2) / 64 - scrollY;
        Element hit = _view.List.HitTest(x, y).Element;
        if (hit == null || !(hit == target || IsInside(hit, target)))
        {
            Console.WriteLine($"{app}: click handler change: {ElementName(target)} is not what a click at {x},{y} reaches");
            return;
        }
        int styleAttribute = _atoms.Intern("style");
        bool on = false;
        void Toggle(UiEventArgs e)
        {
            on = !on;
            target.SetAttribute(styleAttribute, (original != null ? original + "; " : "") + variant[on ? 1 : 0]);
        }
        Action<UiEventArgs> handler = Toggle;
        var interaction = new Interaction(_view, _view.Style);
        target.AddEventListener(UiEventType.Click, handler);
        double dispatch = 0, update = 0, present = 0;
        long allocated = 0;
        ViewChange seen = ViewChange.None;
        for (int i = 0; i < 2 * changes; i++)
        {
            bool measured = i >= changes;
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
            interaction.PointerUp(Interaction.PrimaryButton, x, y);
            double dispatched = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Render(renderer, width, height);
            double shown = frame();
            if (!measured)
                continue;
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            dispatch += dispatched;
            update += _view.StyleMilliseconds + _view.LayoutMilliseconds + _view.PaintMilliseconds + LastInstancesMilliseconds;
            present += shown;
            seen = _view.LayoutMilliseconds > 0 ? ViewChange.LaidOut : ViewChange.Repainted;
        }
        target.RemoveEventListener(UiEventType.Click, handler);
        Console.WriteLine($"{app}: click handler change on {ElementName(target)} over {changes} ({seen}): dispatch {dispatch / changes:F3} ms, update {update / changes:F3} ms, " +
            $"frame {present / changes:F3} ms, {allocated / changes} B allocated per click");

        static bool IsInside(Element e, Element ancestor)
        {
            for (ParentNode p = e.Parent; p != null; p = p.Parent)
            {
                if (p == ancestor)
                    return true;
            }
            return false;
        }
    }

    public static (int Width, int Height)? ParseSize(string text)
    {
        int x = text?.IndexOf('x') ?? -1;
        return x > 0 && int.TryParse(text.AsSpan(0, x), out int width) && int.TryParse(text.AsSpan(x + 1), out int height)
               && width is > 0 and <= 8192 && height is > 0 and <= 8192 ? (width, height) : null;
    }
}


/// <summary>
/// The page's input (Input-Plan.md I5; Interaction-Plan.md U3.1), as the platform delivers it: pointer events go to the
/// page's <see cref="Interaction"/>, moves coalesced to the last of a batch, so hover and active styles follow them; clicks
/// are reported with the element they went to; the cursor's image follows the CSS <c>cursor</c> under the pointer.
/// </summary>
public sealed class UiInput : IUiInputSink
{
    private readonly string _app;
    private readonly UiPlatform _platform;
    private UiPage _page;
    private Interaction _interaction;
    private UiCursor? _cursor;
    private (string Href, int Steps)? _navigation;
    private (int X, int Y)? _move;
    private string _pendingFragment;
    private bool _textInput, _textTapped, _revealFocus;

    public UiInput(UiPage page, string app, UiPlatform platform)
    {
        (_app, _platform) = (app, platform);
        SetPage(page);
    }

    /// <summary>Input goes to <paramref name="page"/> from now on, with its fragment's element as <c>:target</c>.</summary>
    public void SetPage(UiPage page)
    {
        _page = page;
        _interaction = new Interaction(page.View, page.View.Style);
        _interaction.Dispatched += Report;
        _interaction.Dispatched += e => _textTapped |= e.Type == UiEventType.Click && FocusedText;
        _interaction.NavigationRequested += href => _navigation = (href, 0);
        _pendingFragment = page.Fragment;
        _cursor = null;
    }

    /// <summary>The window's frame the app draws, which input reaches the page through; null when the system draws it.</summary>
    public UiWindowFrame Frame { get; set; }

    /// <summary>After a frame: a newly loaded page's fragment becomes its target, scrolled into view, now that it is laid out.</summary>
    public void Settle()
    {
        if (_pendingFragment == null)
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

    private void Report(UiEvent e)
    {
        if (e.Type == UiEventType.Click)
            Console.WriteLine($"{_app}: click {(e.Button == Interaction.PrimaryButton ? "Left" : e.Button.ToString())} at {e.X},{e.Y} on {_page.Name(e.Target)}");
        else if (e.Type == UiEventType.Change && e.Target.Control is { } control)
            Console.WriteLine($"{_app}: change on {_page.Name(e.Target)}: {(control.IsText ? $"value '{control.Value}'" : control.Checked ? "checked" : "unchecked")}");
    }

    /// <summary>Waits up to <paramref name="milliseconds"/> for input and handles what came; false when the platform has nothing to wait on.</summary>
    public bool Process(int milliseconds)
    {
        bool waited = _platform.Wait(milliseconds, (IUiInputSink)Frame ?? this);
        FlushMove();
        UiCursor cursor = Frame?.Cursor ?? UiCursors.FromCss(_interaction.Cursor);
        if (cursor != _cursor)
        {
            _cursor = cursor;
            _platform.SetCursor(cursor);
        }
        bool text = FocusedText;
        if (text != _textInput || _textTapped)
        {
            _platform.SetTextInput(text, reshow: _textTapped);
            _revealFocus |= text;                               // an on-screen keyboard takes room: the control must stay in view
        }
        (_textInput, _textTapped) = (text, false);
        return waited;
    }

    private bool FocusedText => _interaction.Focused?.Control is { IsText: true, Disabled: false };

    /// <summary>
    /// After the page was laid out at a new size: the focused text control scrolled back into view if the size came with a
    /// keyboard (an on-screen one shrinks the window); whether anything was scrolled.
    /// </summary>
    public bool RevealFocus()
    {
        if (!_revealFocus || !FocusedText)
            return false;
        _revealFocus = false;
        _interaction.ScrollIntoView(_interaction.Focused, start: false);
        return true;
    }

    private void FlushMove()
    {
        if (_move is { } move)
            _interaction.PointerMove(move.X, move.Y);
        _move = null;
    }

    void IUiInputSink.Taken(long timestamp)
    {
        if (OldestInput == 0)
            OldestInput = timestamp;                            // the input the next frame shows, for its latency
    }

    void IUiInputSink.PointerMove(int x, int y) => _move = (x, y);

    void IUiInputSink.PointerButton(int button, bool down, int x, int y, bool click)
    {
        FlushMove();
        if (down)
            _interaction.PointerDown(button, x, y);
        else
            _interaction.PointerUp(button, x, y, click);
    }

    void IUiInputSink.PointerTouch(bool touch)
    {
        FlushMove();
        _interaction.Touch = touch;
    }

    bool IUiInputSink.TouchPans(int x, int y, bool horizontally) => _interaction.TouchPans(x, y, horizontally);

    void IUiInputSink.PointerLeave()
    {
        _move = null;
        _interaction.PointerLeave();
    }

    void IUiInputSink.Wheel(int notchesX, int notchesY, int x, int y)
    {
        FlushMove();
        _interaction.Wheel(notchesX, notchesY, x, y);
    }

    void IUiInputSink.PointerCancel()
    {
        FlushMove();
        _interaction.PointerCancel();
    }

    void IUiInputSink.Pan(int pixelsX, int pixelsY, int x, int y)
    {
        FlushMove();
        _interaction.Pan(pixelsX, pixelsY, x, y);
    }

    void IUiInputSink.Key(UiKey key, UiModifiers modifiers, int text, bool down)
    {
        FlushMove();
        if (!down)
        {
            _interaction.KeyUp(key, modifiers);
            return;
        }
        // The viewer's own keys (Interaction-Plan.md §4.5): back and forward through the history, not the page's.
        if (modifiers == UiModifiers.Alt && key is UiKey.ArrowLeft or UiKey.ArrowRight)
        {
            _navigation = (null, key == UiKey.ArrowLeft ? -1 : 1);
            return;
        }
        _interaction.KeyDown(key, modifiers, text);
    }

    /// <summary>The timestamp (Stopwatch ticks) of the oldest input not yet shown in a frame; 0 when none.</summary>
    public long OldestInput { get; set; }

    /// <summary>The caret's blink: milliseconds until the page next changes by itself, or -1 when it does not.</summary>
    public int Tick() => _interaction.Tick();
}


/// <summary>
/// What frames cost (Interaction-Plan.md U3.7): the app thread's time from bringing the page up to date to the present
/// call's return, and for frames that showed input, the time from the oldest such input's timestamp (when the input service
/// took it) to that present. Kept in arrays made up front, so measuring allocates nothing; reported at the end.
/// </summary>
public sealed class FrameTimings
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
public sealed class UiSession(UiPage first, string app)
{
    private readonly List<string> _back = new List<string>(), _forward = new List<string>();
    private UiPage _current = first;
    private string _currentUrl = first.Path;

    public UiPage Follow(string href)
    {
        string url = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_current.Path) ?? "/", Uri.UnescapeDataString(href)));
        UiPage next = Load(url);
        if (next == null)
            return null;
        _back.Add(_currentUrl);
        _forward.Clear();
        return Show(next, url);
    }

    /// <summary>Back (-1) or forward (+1) through the history; null at its end.</summary>
    public UiPage Go(int steps)
    {
        List<string> from = steps < 0 ? _back : _forward, to = steps < 0 ? _forward : _back;
        if (from.Count == 0)
            return null;
        string url = from[^1];
        UiPage next = Load(url);
        if (next == null)
            return null;
        from.RemoveAt(from.Count - 1);
        to.Add(_currentUrl);
        return Show(next, url);
    }

    private UiPage Show(UiPage page, string url)
    {
        (_current, _currentUrl) = (page, url);
        return page;
    }

    private UiPage Load(string url)
    {
        int hash = url.IndexOf('#');
        string path = hash >= 0 ? url[..hash] : url, fragment = hash >= 0 ? url[(hash + 1)..] : null;
        if (!File.Exists(path))
        {
            Console.WriteLine($"{app}: no document {path}");
            return null;
        }
        long start = Stopwatch.GetTimestamp();
        var page = new UiPage(path, _current.Text, (GlyphCache)_current.Glyphs) { Fragment = fragment };
        foreach (Diagnostic diagnostic in page.Diagnostics)
            Console.WriteLine($"{app}: {diagnostic}");
        Console.WriteLine($"{app}: loaded {url} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
        return page;
    }
}


/// <summary>What one frame cost on the app thread, in milliseconds (<see cref="UiPage.Presented"/>); layout 0 for a paint-only one.</summary>
public readonly record struct FrameCosts(double Style, double Layout, double Paint, double Instances, double Frame);

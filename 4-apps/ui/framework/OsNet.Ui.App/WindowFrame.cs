using System.Net;
using OsNet.Ui.Dom;
using OsNet.Ui.Platform;
using OsNet.Ui.Text;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.App;

/// <summary>
/// A window's frame drawn by the app where the system draws none (Cross-Platform-Plan.md X4; GNOME's Wayland): a title bar
/// with the title and minimise, maximise and close buttons, and around a floating window a shadow its edges resize from.
/// It is a document of its own, drawn under the page with the page's origin at <see cref="Content"/>. As the input sink it
/// keeps the frame's input and passes the page's on, moved to the page's coordinates.
/// </summary>
public sealed class UiWindowFrame : IUiInputSink
{
    public const int TitleHeight = 40;

    /// <summary>The shadow around a floating window, outside its geometry; only its inner <see cref="OuterGrip"/> pixels take the pointer.</summary>
    public const int Margin = 14;

    /// <summary>How far outside and inside a floating window's visible edge the edge is grabbed to resize it.</summary>
    public const int OuterGrip = 4, InnerGrip = 2;

    /// <summary>How far along an edge from a corner a grab resizes both ways.</summary>
    private const int CornerGrip = 20;

    private const int Radius = 12;
    private const long DoubleClickMilliseconds = 400;

    private static readonly (int Spread, string Colour)[] s_shadows = [(10, "rgba(0, 0, 0, 0.02)"), (6, "rgba(0, 0, 0, 0.03)"), (3, "rgba(0, 0, 0, 0.05)"), (1, "rgba(0, 0, 0, 0.12)")];

    private readonly UiPlatform _platform;
    private readonly IUiInputSink _page;
    private readonly bool _translucent;
    private readonly UiPage _chrome;
    private readonly Interaction _interaction;
    private readonly Element _window, _root;
    private readonly Element[] _shadows;
    private readonly Element _minimize, _maximize, _close, _titleBar;
    private UiWindowState _state = (UiWindowState)(-1);
    private (int X, int Y) _drawnOrigin = (-1, -1);
    private bool _inPage;
    private int _pageButtons;
    private (int X, int Y) _pointer;
    private long _lastTitlePress = long.MinValue / 2;

    /// <param name="page">Where the page's input goes.</param>
    /// <param name="translucent">The surface blends with what is behind it: a floating window has a shadow.</param>
    public UiWindowFrame(UiPlatform platform, IUiInputSink page, TextPort text, GlyphCache glyphs, bool translucent)
    {
        (_platform, _page, _translucent) = (platform, page, translucent);
        _chrome = new UiPage("frame.html", Markup(platform.Title), text, glyphs);
        _chrome.View.TransparentCanvas = translucent;
        Document document = _chrome.Document;
        _root = document.DocumentElement;
        _window = document.GetElementById("window");
        _titleBar = document.GetElementById("titlebar");
        _minimize = document.GetElementById("minimize");
        _maximize = document.GetElementById("maximize");
        _close = document.GetElementById("close");
        _shadows = new Element[s_shadows.Length];
        for (int i = 0; i < s_shadows.Length; i++)
            _shadows[i] = document.GetElementById("shadow" + i);
        _interaction = new Interaction(_chrome.View, _chrome.View.Style);
        _interaction.Dispatched += OnChromeEvent;
        platform.SetMinimumSize(3 * TitleHeight + 120, TitleHeight + 40);
    }

    /// <summary>The surface's size: the window's with its shadow.</summary>
    public (int Width, int Height) Surface { get; private set; }

    /// <summary>The window's rectangle in the surface.</summary>
    public (int X, int Y, int Width, int Height) Window { get; private set; }

    /// <summary>The page's rectangle in the surface: the window below the title bar.</summary>
    public (int X, int Y, int Width, int Height) Content { get; private set; }

    /// <summary>The cursor the frame shows where the pointer is; null where the page's shows.</summary>
    public UiCursor? Cursor => _inPage || _pageButtons > 0 ? null : CursorOf(EdgesAt(_pointer.X, _pointer.Y));

    private bool Floating => (_platform.State & (UiWindowState.Maximized | UiWindowState.Fullscreen | UiWindowState.Tiled)) == 0;

    /// <summary>Lays the frame out for the window's size and state, and tells the platform where the window is in the surface.</summary>
    public void Layout()
    {
        (int width, int height) = _platform.Size;
        bool fullscreen = (_platform.State & UiWindowState.Fullscreen) != 0;
        int margin = Floating && _translucent ? Margin : 0, title = fullscreen ? 0 : TitleHeight;
        Surface = (width + 2 * margin, height + 2 * margin);
        Window = (margin, margin, width, height);
        Content = (margin, margin + title, width, Math.Max(0, height - title));
        _platform.SetWindowGeometry(margin, margin, width, height, margin > 0 ? OuterGrip : 0);
    }

    /// <summary>Brings the renderer's frame up to date with the layout and the state; false when nothing changed.</summary>
    public bool Render(UiRenderer renderer)
    {
        if (!Update() && _drawnOrigin == (Content.X, Content.Y))
            return false;
        _drawnOrigin = (Content.X, Content.Y);
        renderer.SetWindowFrame(_chrome.List, Content.X, Content.Y);
        return true;
    }

    /// <summary>Brings the frame's document up to date with the layout and the state; false when nothing changed.</summary>
    public bool Update()
    {
        UiWindowState state = _platform.State;
        if (state != _state)
        {
            _state = state;
            var classes = new List<string>();
            if ((state & UiWindowState.Active) == 0)
                classes.Add("backdrop");
            if (!Floating)
                classes.Add("flush");
            if ((state & UiWindowState.Fullscreen) != 0)
                classes.Add("fullscreen");
            _root.SetAttribute("class", string.Join(' ', classes));
        }
        (int x, int y, int width, int height) = Window;
        string place = $"left: {x}px; top: {y}px; width: {width}px; height: {height}px";
        if (_window.GetAttribute("style") != place)
        {
            _window.SetAttribute("style", place);
            for (int i = 0; i < s_shadows.Length; i++)
            {
                (int spread, string colour) = s_shadows[i];
                _shadows[i].SetAttribute("style", $"left: {x - spread}px; top: {y - spread}px; width: {width + 2 * spread}px; height: {height + 2 * spread}px; " +
                    $"background-color: {colour}; border-radius: {Radius + spread}px {Radius + spread}px {spread}px {spread}px");
            }
        }
        return _chrome.View.Update(Surface.Width, Surface.Height) != ViewChange.None;
    }

    /// <summary>
    /// The edges a press at a surface point would resize: those whose grip, across the visible edge, it is in (on an opaque
    /// surface, with no shadow to grab, the grip is all inside); none on a window that is not floating.
    /// </summary>
    public UiEdges EdgesAt(int x, int y)
    {
        if (!Floating)
            return UiEdges.None;
        (int wx, int wy, int width, int height) = Window;
        int inner = wx > 0 ? InnerGrip : InnerGrip + OuterGrip;
        bool left = x < wx + inner, right = x >= wx + width - inner, top = y < wy + inner, bottom = y >= wy + height - inner;
        if (left || right)
            (top, bottom) = (top || y < wy + CornerGrip, bottom || y >= wy + height - CornerGrip);
        else if (top || bottom)
            (left, right) = (x < wx + CornerGrip, x >= wx + width - CornerGrip);
        return (left ? UiEdges.Left : 0) | (right ? UiEdges.Right : 0) | (top ? UiEdges.Top : 0) | (bottom ? UiEdges.Bottom : 0);
    }

    private static UiCursor CursorOf(UiEdges edges) => edges switch
    {
        UiEdges.Left or UiEdges.Right => UiCursor.EwResize,
        UiEdges.Top or UiEdges.Bottom => UiCursor.NsResize,
        UiEdges.Top | UiEdges.Left or UiEdges.Bottom | UiEdges.Right => UiCursor.NwseResize,
        UiEdges.Top | UiEdges.Right or UiEdges.Bottom | UiEdges.Left => UiCursor.NeswResize,
        _ => UiCursor.Default,
    };

    private bool InContent(int x, int y)
        => x >= Content.X && x < Content.X + Content.Width && y >= Content.Y && y < Content.Y + Content.Height && EdgesAt(x, y) == UiEdges.None;

    private Element ButtonAt(int x, int y)
    {
        for (Element element = _chrome.List.HitTest(x, y).Element; element != null; element = element.Parent as Element)
        {
            if (element == _minimize || element == _maximize || element == _close)
                return element;
        }
        return null;
    }

    private bool InTitleBar(int x, int y)
        => x >= Window.X && x < Window.X + Window.Width && y >= Window.Y && y < Window.Y + TitleHeight && (_platform.State & UiWindowState.Fullscreen) == 0;

    private void OnChromeEvent(UiEvent e)
    {
        if (e.Type != UiEventType.Click)
            return;
        for (Element element = e.Target; element != null; element = element.Parent as Element)
        {
            if (element == _close)
                _platform.Close();
            else if (element == _maximize)
                _platform.SetMaximized((_platform.State & UiWindowState.Maximized) == 0);
            else if (element == _minimize)
                _platform.Minimize();
            else
                continue;
            return;
        }
    }

    void IUiInputSink.Taken(long timestamp) => _page.Taken(timestamp);

    void IUiInputSink.PointerMove(int x, int y)
    {
        _pointer = (x, y);
        if (_pageButtons > 0 || InContent(x, y))
        {
            if (!_inPage)
            {
                _interaction.PointerLeave();
                _inPage = true;
            }
            _page.PointerMove(x - Content.X, y - Content.Y);
            return;
        }
        if (_inPage)
        {
            _page.PointerLeave();
            _inPage = false;
        }
        _interaction.PointerMove(x, y);
    }

    void IUiInputSink.PointerButton(int button, bool down, int x, int y, bool click)
    {
        _pointer = (x, y);
        if (_pageButtons > 0 || (down && InContent(x, y)))
        {
            _pageButtons = Math.Max(0, _pageButtons + (down ? 1 : -1));
            _page.PointerButton(button, down, x - Content.X, y - Content.Y, click);
            return;
        }
        if (!down)
        {
            _interaction.PointerUp(button, x, y, click);
            return;
        }
        UiEdges edges = EdgesAt(x, y);
        if (edges != UiEdges.None)
        {
            if (button == Interaction.PrimaryButton)
                _platform.BeginResize(edges);
            return;
        }
        if (ButtonAt(x, y) != null)
        {
            _interaction.PointerDown(button, x, y);
            return;
        }
        if (!InTitleBar(x, y))
            return;
        if (button == 2)
            _platform.ShowWindowMenu(x, y);
        else if (button == Interaction.PrimaryButton)
        {
            long now = Environment.TickCount64;
            if (now - _lastTitlePress <= DoubleClickMilliseconds)
            {
                _lastTitlePress = long.MinValue / 2;
                _platform.SetMaximized((_platform.State & UiWindowState.Maximized) == 0);
            }
            else
            {
                _lastTitlePress = now;
                _platform.BeginMove();
            }
        }
    }

    void IUiInputSink.PointerTouch(bool touch)
    {
        _page.PointerTouch(touch);
        _interaction.Touch = touch;
    }

    bool IUiInputSink.TouchPans(int x, int y, bool horizontally)
        => !InContent(x, y) || _page.TouchPans(x - Content.X, y - Content.Y, horizontally);

    void IUiInputSink.PointerLeave()
    {
        if (_inPage)
            _page.PointerLeave();
        _interaction.PointerLeave();
        (_inPage, _pageButtons) = (false, 0);
    }

    void IUiInputSink.Wheel(int notchesX, int notchesY, int x, int y)
    {
        if (InContent(x, y))
            _page.Wheel(notchesX, notchesY, x - Content.X, y - Content.Y);
    }

    void IUiInputSink.PointerCancel()
    {
        if (_inPage)
            _page.PointerCancel();
        _interaction.PointerCancel();
    }

    void IUiInputSink.Pan(int pixelsX, int pixelsY, int x, int y)
    {
        if (InContent(x, y))
            _page.Pan(pixelsX, pixelsY, x - Content.X, y - Content.Y);
    }

    void IUiInputSink.Key(UiKey key, UiModifiers modifiers, int text, bool down) => _page.Key(key, modifiers, text, down);

    /// <summary>The frame's document: Adwaita's colours and sizes, the shadow as layers of translucent rounded rectangles.</summary>
    private static string Markup(string title)
    {
        var shadows = string.Concat(Enumerable.Range(0, s_shadows.Length).Select(i => $"<div class=\"shadow\" id=\"shadow{i}\"></div>"));
        return $$"""
            <!DOCTYPE html>
            <html><head><style>
            html, body { margin: 0; padding: 0; overflow: hidden; }
            .shadow { position: absolute; }
            html.flush .shadow { display: none; }
            #window { position: absolute; background-color: #ffffff; border-radius: {{Radius}}px {{Radius}}px 0 0; }
            #titlebar { display: flex; align-items: center; height: {{TitleHeight}}px; box-sizing: border-box; background-color: #ebebeb;
                border-bottom: 1px solid #d6d6d6; border-radius: {{Radius}}px {{Radius}}px 0 0; }
            html.flush #window, html.flush #titlebar { border-radius: 0; }
            html.fullscreen #titlebar { display: none; }
            html.backdrop #titlebar { background-color: #fafafa; }
            #lead { flex: none; width: 104px; }
            #title { flex: 1 1 0; min-width: 0; overflow: hidden; white-space: nowrap; text-align: center;
                font-family: sans-serif; font-size: 14px; font-weight: bold; color: #2e2e2e; }
            html.backdrop #title { color: #929292; }
            #buttons { flex: none; display: flex; width: 104px; justify-content: flex-end; padding-right: 8px; box-sizing: border-box; }
            .button { display: flex; align-items: center; justify-content: center; width: 24px; height: 24px; margin-left: 8px;
                border-radius: 12px; background-color: rgba(0, 0, 0, 0.08); }
            .button:hover { background-color: rgba(0, 0, 0, 0.14); }
            .button:active { background-color: rgba(0, 0, 0, 0.24); }
            #minimize .icon { width: 8px; height: 2px; margin-top: 4px; background-color: #2e2e2e; }
            #maximize .icon { width: 8px; height: 8px; border: 1px solid #2e2e2e; }
            #close .glyph { font-family: sans-serif; font-size: 17px; line-height: 17px; color: #2e2e2e; }
            html.backdrop #minimize .icon { background-color: #929292; }
            html.backdrop #maximize .icon { background-color: transparent; border-color: #929292; }
            html.backdrop #close .glyph { color: #929292; }
            </style></head><body>{{shadows}}<div id="window"><div id="titlebar"><div id="lead"></div><div id="title">{{WebUtility.HtmlEncode(title)}}</div><div id="buttons"><div class="button" id="minimize"><div class="icon"></div></div><div class="button" id="maximize"><div class="icon"></div></div><div class="button" id="close"><div class="glyph">&#215;</div></div></div></div></div></body></html>
            """;
    }
}

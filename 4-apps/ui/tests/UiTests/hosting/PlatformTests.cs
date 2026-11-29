using OsNet.Ui.App;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Platform;
using OsNet.Ui.Platform.Wayland;
using OsNet.Ui.Platform.Win32;
using OsNet.Ui.Platform.X11;
using OsNet.Ui.Text;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Tests;

/// <summary>
/// The platform seam and the platforms' translations (Cross-Platform-Plan.md X0-X2), on stock .NET: input a platform
/// delivers reaches the page as the host loop takes it, and Wayland's and Windows' keys, text, buttons and cursors mean
/// what the engine expects.
/// </summary>
[Collection(TextPorts.Collection)]
public class PlatformTests
{
    private sealed class ScriptedPlatform(Action<IUiInputSink> script) : UiPlatform
    {
        public UiCursor Cursor { get; private set; } = (UiCursor)(-1);

        public override string Name => "scripted";

        public override UiSurface Surface => UiSurface.Screen;

        public override bool Wait(int milliseconds, IUiInputSink input)
        {
            script(input);
            return true;
        }

        public override void SetCursor(UiCursor cursor) => Cursor = cursor;

        public readonly List<string> TextInput = [];

        public override void SetTextInput(bool active, bool reshow = false) => TextInput.Add($"{(active ? "show" : "hide")}{(reshow ? " again" : "")}");

        public override string Open(string app, int width, int height) => null;
    }

    private static UiPage Page()
    {
        var text = (TextPort)TextPorts.Vendored;
        var page = new UiPage("test.html", """
            <!DOCTYPE html><html><head><style>
            body { margin: 0; }
            #button { width: 100px; height: 40px; cursor: pointer; }
            </style></head><body><div id="button"></div><input id="field" value="ab"></body></html>
            """, text, new GlyphCache(text));
        page.View.Update(400, 300);
        return page;
    }

    [Fact]
    public void MovesCoalesceAndAClickReachesItsTarget()
    {
        UiPage page = Page();
        Element button = page.Document.GetElementById("button");
        int moves = 0, clicks = 0;
        page.Document.DocumentElement.AddEventListener(UiEventType.PointerMove, _ => moves++);
        button.AddEventListener(UiEventType.Click, _ => clicks++);
        using var platform = new ScriptedPlatform(input =>
        {
            input.Taken(42);
            input.PointerMove(200, 200);
            input.PointerMove(150, 100);
            input.PointerMove(10, 10);
            input.PointerButton(0, down: true, 10, 10);
            input.PointerButton(0, down: false, 10, 10);
        });
        var input = new UiInput(page, "test", platform);
        Assert.True(input.Process(0));
        Assert.Equal(1, moves);
        Assert.Equal(1, clicks);
        Assert.Equal(42, input.OldestInput);
        Assert.Equal(UiCursor.Pointer, platform.Cursor);
    }

    [Fact]
    public void KeysAndTextReachTheFocusedField()
    {
        UiPage page = Page();
        using var platform = new ScriptedPlatform(input =>
        {
            input.Key(UiKey.Tab, UiModifiers.None, 0, down: true);
            input.Key(UiKey.End, UiModifiers.None, 0, down: true);
            input.Key(UiKey.Other, UiModifiers.Shift, 'C', down: true);
            input.Key(UiKey.Other, UiModifiers.Shift, 0, down: false);
        });
        var input = new UiInput(page, "test", platform);
        input.Process(0);
        Assert.Equal("abC", page.Document.GetElementById("field").Control.Value);
    }

    [Fact]
    public void AFocusedTextFieldAsksForTheKeyboardAndATapOnItAsksAgain()
    {
        UiPage page = Page();
        Layout.LayoutRect box = page.View.Layout.BoxOf(page.Document.GetElementById("field"));
        (int fx, int fy) = ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        var taps = new Queue<(int X, int Y)>([(fx, fy), (fx, fy), (10, 10)]);
        using var platform = new ScriptedPlatform(input =>
        {
            (int x, int y) = taps.Dequeue();
            input.PointerButton(0, down: true, x, y);
            input.PointerButton(0, down: false, x, y);
        });
        var input = new UiInput(page, "test", platform);
        input.Process(0);                                       // the field takes the focus
        input.Process(0);                                       // tapped again: the keyboard may have been put away
        input.Process(0);                                       // the button: the field loses the focus
        Assert.Equal(["show again", "show again", "hide"], platform.TextInput);
    }

    [Fact]
    public void AltWithArrowsNavigatesTheHistory()
    {
        UiPage page = Page();
        using var platform = new ScriptedPlatform(input => input.Key(UiKey.ArrowLeft, UiModifiers.Alt, 0, down: true));
        var input = new UiInput(page, "test", platform);
        input.Process(0);
        Assert.Equal((null, -1), input.TakeNavigation());
    }

    [Fact]
    public void CssCursorsMapToPlatformCursors()
    {
        Assert.Equal(UiCursor.Pointer, UiCursors.FromCss(CssKeywords.Pointer));
        Assert.Equal(UiCursor.None, UiCursors.FromCss(CssKeywords.None));
        Assert.Equal(UiCursor.NwseResize, UiCursors.FromCss(CssKeywords.NwseResize));
        Assert.Equal(UiCursor.Default, UiCursors.FromCss(CssKeywords.Default));
    }

    /// <summary>A window the system draws no frame for, 400×300, recording what the frame asks of it.</summary>
    private sealed class FramelessPlatform : UiPlatform
    {
        public Action<IUiInputSink> Script = _ => { };
        public UiWindowState WindowState = UiWindowState.Active;
        public (int X, int Y, int Width, int Height) Geometry;
        public int Grab;
        public int Moves, Minimised;
        public UiEdges Resized;
        public bool? Maximised;
        public (int X, int Y)? Menu;
        public UiCursor Cursor;

        public FramelessPlatform() => Title = "Jane's notes";

        public override string Name => "frameless";
        public override UiSurface Surface => UiSurface.Wayland(1, 1);
        public override (int Width, int Height) Size => (400, 300);
        public override bool DrawsNoFrame => true;
        public override UiWindowState State => WindowState;

        public override bool Wait(int milliseconds, IUiInputSink input)
        {
            Script(input);
            return true;
        }

        public override string Open(string app, int width, int height) => null;
        public override void SetWindowGeometry(int x, int y, int width, int height, int grab) => (Geometry, Grab) = ((x, y, width, height), grab);
        public override void BeginMove() => Moves++;
        public override void BeginResize(UiEdges edges) => Resized = edges;
        public override void Minimize() => Minimised++;
        public override void SetMaximized(bool maximized) => Maximised = maximized;
        public override void ShowWindowMenu(int x, int y) => Menu = (x, y);
        public override void SetCursor(UiCursor cursor) => Cursor = cursor;
    }

    private static (UiPage Page, UiInput Input, UiWindowFrame Frame) Framed(FramelessPlatform platform)
    {
        UiPage page = Page();
        var input = new UiInput(page, "test", platform);
        var frame = input.Frame = new UiWindowFrame(platform, input, page.Text, (GlyphCache)page.Glyphs, translucent: true);
        frame.Layout();
        frame.Update();
        return (page, input, frame);
    }

    [Fact]
    public void AFloatingWindowsFrameHasAShadowAndAMaximisedOneNone()
    {
        using var platform = new FramelessPlatform();
        (_, _, UiWindowFrame frame) = Framed(platform);
        int m = UiWindowFrame.Margin, title = UiWindowFrame.TitleHeight;
        Assert.Equal((400 + 2 * m, 300 + 2 * m), frame.Surface);
        Assert.Equal((m, m + title, 400, 300 - title), frame.Content);
        Assert.Equal((m, m, 400, 300), platform.Geometry);
        Assert.Equal(UiWindowFrame.OuterGrip, platform.Grab);
        platform.WindowState = UiWindowState.Maximized | UiWindowState.Active;
        frame.Layout();
        Assert.Equal((400, 300), frame.Surface);
        Assert.Equal((0, title, 400, 300 - title), frame.Content);
        Assert.Equal(UiEdges.None, frame.EdgesAt(0, 0));
    }

    [Fact]
    public void ThePageGetsItsInputInItsOwnCoordinates()
    {
        using var platform = new FramelessPlatform();
        (UiPage page, UiInput input, UiWindowFrame frame) = Framed(platform);
        int clicks = 0;
        page.Document.GetElementById("button").AddEventListener(UiEventType.Click, e => clicks += e.X == 10 && e.Y == 10 ? 1 : 100);
        (int x, int y) = (frame.Content.X + 10, frame.Content.Y + 10);
        platform.Script = sink =>
        {
            sink.PointerMove(x, y);
            sink.PointerButton(0, down: true, x, y);
            sink.PointerButton(0, down: false, x, y);
        };
        input.Process(0);
        Assert.Equal(1, clicks);
        Assert.Null(frame.Cursor);
        Assert.Equal(UiCursor.Pointer, platform.Cursor);
    }

    [Fact]
    public void TheTitleBarMovesAndMaximisesAndTheShadowResizes()
    {
        using var platform = new FramelessPlatform();
        (_, UiInput input, UiWindowFrame frame) = Framed(platform);
        int m = UiWindowFrame.Margin;
        void Press(int x, int y, int button = 0)
        {
            platform.Script = sink =>
            {
                sink.PointerMove(x, y);
                sink.PointerButton(button, down: true, x, y);
            };
            input.Process(0);
        }
        Press(m + 100, m + 20);
        Assert.Equal(1, platform.Moves);
        Press(m + 100, m + 20);
        Assert.True(platform.Maximised);
        Press(m + 100, m + 20, button: 2);
        Assert.Equal((m + 100, m + 20), platform.Menu);
        Press(m - UiWindowFrame.OuterGrip, 150);
        Assert.Equal(UiEdges.Left, platform.Resized);
        Assert.Equal(UiCursor.EwResize, frame.Cursor);
        Press(m + 400 + 1, m + 300 - 1);
        Assert.Equal(UiEdges.Right | UiEdges.Bottom, platform.Resized);
        Press(m + 10, m - 2);
        Assert.Equal(UiEdges.Top | UiEdges.Left, platform.Resized);
        Assert.Equal(UiEdges.None, frame.EdgesAt(m + UiWindowFrame.InnerGrip, 150));
    }

    [Fact]
    public void TheFramesButtonsCloseMinimiseAndMaximise()
    {
        using var platform = new FramelessPlatform();
        (_, UiInput input, _) = Framed(platform);
        int m = UiWindowFrame.Margin, y = m + UiWindowFrame.TitleHeight / 2;
        void Click(int x)
        {
            platform.Script = sink =>
            {
                sink.PointerMove(x, y);
                sink.PointerButton(0, down: true, x, y);
                sink.PointerButton(0, down: false, x, y);
            };
            input.Process(0);
        }
        // From the right: 8 px of padding, then 24 px buttons 8 px apart.
        Click(m + 400 - 8 - 12);
        Assert.True(platform.Stopping.IsCancellationRequested);
        Click(m + 400 - 8 - 24 - 8 - 12);
        Assert.True(platform.Maximised);
        Click(m + 400 - 8 - 2 * 32 - 12);
        Assert.Equal(1, platform.Minimised);
        Assert.Equal(0, platform.Moves);
    }

    [Fact]
    public void TheFrameIsDrawnUnderThePageWithATransparentShadow()
    {
        (UiDevice device, _) = RenderTests.Device.Value;
        if (device == null)
            return;
        using var platform = new FramelessPlatform();
        var text = (TextPort)TextPorts.Vendored;
        var glyphs = new GlyphCache(text);
        var page = new UiPage("test.html", """
            <!DOCTYPE html><html><head><style>body { margin: 0; } #box { width: 10px; height: 10px; background-color: #ff0000; }</style></head>
            <body><div id="box"></div></body></html>
            """, text, glyphs);
        var frame = new UiWindowFrame(platform, new UiInput(page, "test", platform), text, glyphs, translucent: true);
        frame.Layout();
        using var renderer = new UiRenderer(device, glyphs);
        Assert.True(frame.Render(renderer));
        page.Render(renderer, frame.Content.Width, frame.Content.Height);
        using var target = new UiOffscreen(device, frame.Surface.Width, frame.Surface.Height);
        uint[] pixels = target.Render(renderer).ToArray();
        uint At(int x, int y) => pixels[y * frame.Surface.Width + x];
        (int cx, int cy) = (frame.Content.X, frame.Content.Y);
        Assert.Equal(0u, At(0, 0));                                             // beyond the shadow: nothing
        uint shadow = At(UiWindowFrame.Margin - 2, cy + 50);
        Assert.InRange(shadow >> 24, 1u, 0x40u);                                // faint, and premultiplied: no channel above alpha
        Assert.True(((shadow >> 16) & 0xFF) <= shadow >> 24);
        Assert.Equal(0xFFu, At(cx + 100, UiWindowFrame.Margin + 10) >> 24);     // the title bar is opaque
        Assert.Equal(0xFFFF0000u, At(cx, cy));                                  // the page starts at the content's origin
        Assert.Equal(0xFFFF0000u, At(cx + 9, cy + 9));
        Assert.Equal(0xFFFFFFFFu, At(cx + 10, cy + 10));
    }

    // A German keyboard's row for Q as an XKB server shows it to core clients: q Q, the second layout's й Й, AltGr's @ Ω.
    private static readonly uint[] s_q = [0x71, 0x51, 0x6ca, 0x6ea, 0x40, 0x7d9];

    [Theory]
    [InlineData(0u, 0x71u)]
    [InlineData(X11Keys.Shift, 0x51u)]
    [InlineData(X11Keys.Lock, 0x51u)]
    [InlineData(X11Keys.Shift | X11Keys.Lock, 0x71u)]
    [InlineData(X11Keys.Mod5, 0x40u)]
    [InlineData(0x2000u, 0x6cau)]
    [InlineData(0x2000u | X11Keys.Shift, 0x6eau)]
    public void X11KeysReadTheCoreMappingsGroupsAndLevels(uint state, uint keysym) => Assert.Equal(keysym, X11Keys.KeysymFor(s_q, state));

    [Fact]
    public void X11CapsLockShiftsLettersOnlyAndNumLockTheKeypad()
    {
        Assert.Equal(0x31u, X11Keys.KeysymFor([0x31, 0x21], X11Keys.Lock));
        Assert.Equal(0x1000414u, X11Keys.KeysymFor([0x1000434], X11Keys.Shift));     // a lone д: Д with Shift
        Assert.Equal(0xc9u, X11Keys.KeysymFor([0xe9], X11Keys.Lock));                 // é
        uint[] keypad = [0xff95, 0xffb7];                                             // KP_Home, KP_7
        Assert.Equal(0xff95u, X11Keys.KeysymFor(keypad, 0));
        Assert.Equal(0xffb7u, X11Keys.KeysymFor(keypad, X11Keys.Mod2));
        Assert.Equal(0xff95u, X11Keys.KeysymFor(keypad, X11Keys.Mod2 | X11Keys.Shift));
    }

    [Fact]
    public void X11ButtonsModifiersAndCursors()
    {
        Assert.Equal(0, X11Keys.ButtonOf(1));
        Assert.Equal(2, X11Keys.ButtonOf(3));
        Assert.Equal(3, X11Keys.ButtonOf(8));
        Assert.Equal(-1, X11Keys.ButtonOf(X11Keys.WheelDown));
        Assert.Equal(UiModifiers.Control | UiModifiers.Alt, X11Keys.ModifiersOf(X11Keys.Control | X11Keys.Mod1 | X11Keys.Mod2));
        Assert.Equal(-1, X11Keys.GlyphOf(UiCursor.None));
        Assert.Equal(68, X11Keys.GlyphOf(UiCursor.Default));
        Assert.Equal(152, X11Keys.GlyphOf(UiCursor.Text));
    }

    [Fact]
    public void NoPlatformWithoutADisplay()
    {
        if (OperatingSystem.IsWindows() || new[] { "WAYLAND_DISPLAY", "DISPLAY", "OSNET_UI_PLATFORM" }.Any(v => Environment.GetEnvironmentVariable(v) is { Length: > 0 }))
            return;
        Assert.Null(UiHost.OpenPlatform("test", 100, 100, out string reason));
        Assert.StartsWith("no display", reason);
    }

    [Theory]
    [InlineData(0xff09u, UiKey.Tab)]
    [InlineData(0xfe20u, UiKey.Tab)]
    [InlineData(0xff0du, UiKey.Enter)]
    [InlineData(0xff8du, UiKey.Enter)]
    [InlineData(0x20u, UiKey.Space)]
    [InlineData(0xff08u, UiKey.Backspace)]
    [InlineData(0xffffu, UiKey.Delete)]
    [InlineData(0xff51u, UiKey.ArrowLeft)]
    [InlineData(0xff54u, UiKey.ArrowDown)]
    [InlineData(0xff55u, UiKey.PageUp)]
    [InlineData(0xff9bu, UiKey.PageDown)]
    [InlineData(0x61u, UiKey.Other)]
    public void WaylandKeysymsMapToKeys(uint keysym, UiKey key) => Assert.Equal(key, Keysyms.KeyOf(keysym));

    [Fact]
    public void WaylandTextLeavesOutControlCharacters()
    {
        Assert.Equal('a', Keysyms.TextOf('a'));
        Assert.Equal('@', Keysyms.TextOf('@'));
        Assert.Equal(0x1F600, Keysyms.TextOf(0x1F600));
        Assert.Equal(0, Keysyms.TextOf(0x0D));
        Assert.Equal(0, Keysyms.TextOf(0x7F));
        Assert.Equal(0, Keysyms.TextOf(0));
    }

    [Fact]
    public void WaylandButtonsAndShapes()
    {
        Assert.Equal(0, WaylandKeys.ButtonOf(0x110));
        Assert.Equal(2, WaylandKeys.ButtonOf(0x111));
        Assert.Equal(1, WaylandKeys.ButtonOf(0x112));
        Assert.Equal(3, WaylandKeys.ButtonOf(0x113));
        Assert.Equal(-1, WaylandKeys.ButtonOf(0x120));
        Assert.Equal(4u, WaylandKeys.ShapeOf(UiCursor.Pointer));
        Assert.Equal(9u, WaylandKeys.ShapeOf(UiCursor.Text));
        Assert.Equal(1u, WaylandKeys.ShapeOf(UiCursor.Default));
        Assert.Equal(0u, WaylandKeys.ShapeOf(UiCursor.None));
    }

    [Fact]
    public void Win32JoinsSurrogatePairs()
    {
        char high = '\0';
        Assert.Equal(0, Win32Keys.Character('\uD83D', ref high));
        Assert.Equal(0x1F600, Win32Keys.Character('\uDE00', ref high));
        Assert.Equal('\0', high);
        Assert.Equal(0, Win32Keys.Character('\uDE00', ref high));       // a lone low surrogate
        Assert.Equal('x', Win32Keys.Character('x', ref high));
    }

    [Fact]
    public void Win32ControlShortcutsTypeTheirLetter()
    {
        Assert.Equal('c', Win32Keys.ControlText('C', shift: false));
        Assert.Equal('C', Win32Keys.ControlText('C', shift: true));
        Assert.Equal('1', Win32Keys.ControlText('1', shift: false));
        Assert.Equal(0, Win32Keys.ControlText(0x70, shift: false));     // F1
    }

    [Fact]
    public void Win32AltGrTypesWithoutShortcutModifiers()
    {
        Assert.Equal(UiModifiers.None, Win32Keys.TextModifiers(UiModifiers.Control | UiModifiers.Alt));
        Assert.Equal(UiModifiers.Shift, Win32Keys.TextModifiers(UiModifiers.Control | UiModifiers.Alt | UiModifiers.Shift));
        Assert.Equal(UiModifiers.Control, Win32Keys.TextModifiers(UiModifiers.Control));
    }

    [Theory]
    [InlineData(0x09u, UiKey.Tab, true)]
    [InlineData(0x0Du, UiKey.Enter, true)]
    [InlineData(0x20u, UiKey.Space, false)]
    [InlineData(0x2Eu, UiKey.Delete, true)]
    [InlineData(0x41u, UiKey.Other, false)]
    public void Win32VirtualKeysMapToKeys(uint vk, UiKey key, bool named)
    {
        Assert.Equal(key, Win32Keys.KeyOf(vk));
        Assert.Equal(named, Win32Keys.IsNamed(key));
    }

    [Fact]
    public void Win32Buttons()
    {
        Assert.Equal(0, Win32Keys.ButtonOf(0x0201, 0));
        Assert.Equal(2, Win32Keys.ButtonOf(0x0205, 0));
        Assert.Equal(3, Win32Keys.ButtonOf(0x020B, (nuint)(1 << 16)));
        Assert.Equal(4, Win32Keys.ButtonOf(0x020C, (nuint)(2 << 16)));
    }
}

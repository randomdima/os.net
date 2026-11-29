using OsNet.Ui.App;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Platform;
using OsNet.Ui.Platform.Wayland;
using OsNet.Ui.Platform.Win32;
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

    [Fact]
    public void NoPlatformWithoutADisplay()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 })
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
    public void WaylandKeysymsMapToKeys(uint keysym, UiKey key) => Assert.Equal(key, WaylandKeys.KeyOf(keysym));

    [Fact]
    public void WaylandTextLeavesOutControlCharacters()
    {
        Assert.Equal('a', WaylandKeys.TextOf('a'));
        Assert.Equal('@', WaylandKeys.TextOf('@'));
        Assert.Equal(0x1F600, WaylandKeys.TextOf(0x1F600));
        Assert.Equal(0, WaylandKeys.TextOf(0x0D));
        Assert.Equal(0, WaylandKeys.TextOf(0x7F));
        Assert.Equal(0, WaylandKeys.TextOf(0));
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

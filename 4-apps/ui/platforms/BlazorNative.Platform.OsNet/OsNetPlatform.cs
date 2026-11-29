using OsNet.Devices;
using BlazorNative.Vulkan;

namespace BlazorNative.Platform.OsNet;

/// <summary>
/// os.net: the GPU's display, full screen; input from the input service's queue (Input-Plan.md I5), whose events carry
/// the service's timestamps; the cursor's image drawn here; the app manager's stop request. Without an input service
/// (a system without one) the app shows and takes no input.
/// </summary>
public sealed class OsNetPlatform : UiPlatform
{
    private IInputQueue _queue;
    private CancellationToken _stopping;

    public override string Name => "os.net";

    public override UiSurface Surface => UiSurface.Screen;

    public override CancellationToken Stopping => _stopping;

    public override string Open(string app, int width, int height)
    {
        _stopping = global::OsNet.Runtime.App.Current?.Stopping ?? CancellationToken.None;
        _queue = (global::OsNet.Runtime.App.Current?.Services?.GetService(typeof(IInput)) as IInput)?.Open();
        return null;
    }

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        if (_queue == null)
            return false;
        if (!_queue.Wait(milliseconds))
            return true;
        while (_queue.TryRead(out InputEvent e))
        {
            input.Taken(e.Timestamp);
            if (e.Kind == InputEventKind.PointerMove)
                input.PointerMove(e.X, e.Y);
            else if (e.IsKey)
                input.Key(KeyOf(e), ModifiersOf(e.Modifiers), e.Text, e.Kind != InputEventKind.KeyUp);
            else if (e.Kind == InputEventKind.Wheel)
                input.Wheel(e.DeltaX, e.DeltaY, e.X, e.Y);
            else if (e.Kind is InputEventKind.ButtonDown or InputEventKind.ButtonUp)
            {
                int button = e.Button switch
                {
                    PointerButton.Left => 0, PointerButton.Middle => 1, PointerButton.Right => 2, PointerButton.Back => 3, _ => 4,
                };
                input.PointerButton(button, e.Kind == InputEventKind.ButtonDown, e.X, e.Y);
            }
        }
        return true;
    }

    public override void SetCursor(UiCursor cursor) => _queue?.SetCursor(Cursors.For(cursor));

    private static UiKey KeyOf(in InputEvent e) => e.Key switch
    {
        NamedKey.Tab => UiKey.Tab, NamedKey.Enter => UiKey.Enter, NamedKey.Escape => UiKey.Escape,
        NamedKey.Backspace => UiKey.Backspace, NamedKey.Delete => UiKey.Delete,
        NamedKey.ArrowLeft => UiKey.ArrowLeft, NamedKey.ArrowRight => UiKey.ArrowRight,
        NamedKey.ArrowUp => UiKey.ArrowUp, NamedKey.ArrowDown => UiKey.ArrowDown,
        NamedKey.Home => UiKey.Home, NamedKey.End => UiKey.End,
        NamedKey.PageUp => UiKey.PageUp, NamedKey.PageDown => UiKey.PageDown,
        _ when e.Code == 0x2C => UiKey.Space,                  // by its usage: a release carries no text
        _ => UiKey.Other,
    };

    private static UiModifiers ModifiersOf(KeyModifiers modifiers)
        => (modifiers.HasFlag(KeyModifiers.Shift) ? UiModifiers.Shift : 0)
           | (modifiers.HasFlag(KeyModifiers.Control) ? UiModifiers.Control : 0)
           | (modifiers.HasFlag(KeyModifiers.Alt) ? UiModifiers.Alt : 0)
           | (modifiers.HasFlag(KeyModifiers.Meta) ? UiModifiers.Meta : 0);

    public override void Dispose()
    {
        _queue?.Dispose();
        base.Dispose();
    }
}

/// <summary>Pointer images for the CSS cursors the engine's pages use (the system's arrow for the rest): black outline, white inside.</summary>
internal static class Cursors
{
    private static PointerCursor s_hand, s_beam;

    public static PointerCursor For(UiCursor cursor)
    {
        if (cursor == UiCursor.None)
            return PointerCursor.Hidden;
        if (cursor == UiCursor.Pointer)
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
        if (cursor == UiCursor.Text)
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

    private static PointerCursor Draw(int hotX, int hotY, string[] rows)
    {
        int width = rows.Max(r => r.Length);
        var pixels = new uint[width * rows.Length];
        for (int y = 0; y < rows.Length; y++)
            for (int x = 0; x < rows[y].Length; x++)
                pixels[y * width + x] = rows[y][x] switch { 'X' => 0xFF000000, '.' => 0xFFFFFFFF, _ => 0 };
        return new PointerCursor(width, rows.Length, hotX, hotY, pixels);
    }
}

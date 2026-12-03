using OsNet.Devices;
using BlazorNative.Vulkan;

namespace BlazorNative.Platform.OsNet;

/// <summary>
/// os.net: the GPU's display, full screen; input from the input service's queue (Input-Plan.md I5), whose events carry
/// the service's timestamps; the cursor's image drawn here; the system's display scale; the app manager's stop request.
/// Without an input service (a system without one) the app shows and takes no input.
/// </summary>
public sealed class OsNetPlatform : UiPlatform
{
    private IInputQueue _queue;
    private IDisplaySettings _display;
    private bool _forced;
    private CancellationToken _stopping;

    public override string Name => "os.net";

    public override UiSurface Surface => UiSurface.Screen;

    public override CancellationToken Stopping => _stopping;

    /// <summary>
    /// The system's display scale (<see cref="IDisplaySettings"/>, the shell's <c>display scale</c> and the desktop's
    /// settings) when it names one, read at every frame so a change restyles the page live; for auto, the engine's own:
    /// the display's density (<c>UiDisplay.Ratio</c> over what the Vulkan front end reports from the EDID).
    /// <see cref="UiPlatform.RatioVariable"/> still wins, as the tests' override; off screen (no display) the ratio stays the
    /// engine's, 1, which the GPU harness's references are drawn at.
    /// </summary>
    public override float DeviceScale
        => !_forced && Display != null && _display is { ScalePercent: var percent and > IDisplaySettings.Auto } ? percent / 100f : base.DeviceScale;

    private UiCursor _cursor;
    private float _cursorScale;

    public override string Open(string app, int width, int height)
    {
        _stopping = global::OsNet.Runtime.App.Current?.Stopping ?? CancellationToken.None;
        IServiceProvider services = global::OsNet.Runtime.App.Current?.Services;
        _queue = (services?.GetService(typeof(IInput)) as IInput)?.Open();
        _display = services?.GetService(typeof(IDisplaySettings)) as IDisplaySettings;
        _forced = ForcedRatio != null;                          // read once: the variable's read allocates
        return null;
    }

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        if (_queue == null)
            return false;
        if (_cursorScale != 0 && DeviceScale != _cursorScale)
            SetCursor(_cursor);                                 // the scale changed: the shape again, drawn for the new ratio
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

    /// <summary>The shape drawn for the page's device pixel ratio (<see cref="PointerCursor.Scale"/>); the system's arrow for the rest, which the system scales.</summary>
    public override void SetCursor(UiCursor cursor)
    {
        (_cursor, _cursorScale) = (cursor, DeviceScale);
        _queue?.SetCursor(Cursors.For(cursor, _cursorScale));
    }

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
    private static readonly Dictionary<(UiCursor, float), PointerCursor> s_scaled = [];

    /// <summary>The shape for <paramref name="cursor"/> at device pixel ratio <paramref name="scale"/>, made once per pair; null for the system's arrow.</summary>
    public static PointerCursor For(UiCursor cursor, float scale)
    {
        if (For(cursor) is not { } shape)
            return null;
        lock (s_scaled)
        {
            if (!s_scaled.TryGetValue((cursor, scale), out PointerCursor scaled))
                s_scaled[(cursor, scale)] = scaled = shape.ScaledTo(scale);
            return scaled;
        }
    }

    /// <summary>The 1× shape: one pixel per CSS px.</summary>
    private static PointerCursor For(UiCursor cursor)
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

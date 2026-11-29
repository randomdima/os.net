namespace OsNet.Ui.Platform.Wayland;

/// <summary>What evdev buttons (linux/input-event-codes.h) and cursors mean to Wayland; keysyms are <see cref="Keysyms"/>.</summary>
internal static class WaylandKeys
{
    /// <summary>The DOM's number for an evdev button (BTN_LEFT…); -1 for one the engine has none for.</summary>
    public static int ButtonOf(uint button) => button switch
    {
        0x110 => 0,                                         // BTN_LEFT
        0x112 => 1,                                         // BTN_MIDDLE
        0x111 => 2,                                         // BTN_RIGHT
        0x113 => 3,                                         // BTN_SIDE: back
        0x114 => 4,                                         // BTN_EXTRA: forward
        _ => -1,
    };

    /// <summary>cursor-shape-v1's <c>wp_cursor_shape_device_v1.shape</c> for a cursor; 0 for none (hidden).</summary>
    public static uint ShapeOf(UiCursor cursor) => cursor switch
    {
        UiCursor.None => 0,
        UiCursor.Help => 3,
        UiCursor.Pointer => 4,
        UiCursor.Progress => 5,
        UiCursor.Wait => 6,
        UiCursor.Crosshair => 8,
        UiCursor.Text => 9,
        UiCursor.Move => 13,
        UiCursor.NotAllowed => 15,
        UiCursor.Grab => 16,
        UiCursor.Grabbing => 17,
        UiCursor.EwResize => 26,
        UiCursor.NsResize => 27,
        UiCursor.NeswResize => 28,
        UiCursor.NwseResize => 29,
        _ => 1,
    };

    /// <summary>Wayland's axis values per wheel notch (the compositor's for a wheel; smooth scrolling accumulates them).</summary>
    public const double AxisPerNotch = 10;
}

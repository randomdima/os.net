namespace OsNet.Ui.Platform.Wayland;

/// <summary>What XKB keysyms (xkbcommon-keysyms.h) and evdev buttons (linux/input-event-codes.h) mean to the engine.</summary>
internal static class WaylandKeys
{
    /// <summary>The engine's key for a keysym; <see cref="UiKey.Other"/> for a key it has no name for (it may still type text).</summary>
    public static UiKey KeyOf(uint keysym) => keysym switch
    {
        0xff09 or 0xfe20 => UiKey.Tab,                      // Tab, ISO_Left_Tab (Shift+Tab)
        0xff0d or 0xff8d => UiKey.Enter,                    // Return, KP_Enter
        0xff1b => UiKey.Escape,
        0x0020 or 0xff80 => UiKey.Space,                    // space, KP_Space
        0xff08 => UiKey.Backspace,
        0xffff or 0xff9f => UiKey.Delete,                   // Delete, KP_Delete
        0xff51 or 0xff96 => UiKey.ArrowLeft,
        0xff53 or 0xff98 => UiKey.ArrowRight,
        0xff52 or 0xff97 => UiKey.ArrowUp,
        0xff54 or 0xff99 => UiKey.ArrowDown,
        0xff50 or 0xff95 => UiKey.Home,
        0xff57 or 0xff9c => UiKey.End,
        0xff55 or 0xff9a => UiKey.PageUp,                   // Prior, KP_Prior
        0xff56 or 0xff9b => UiKey.PageDown,                 // Next, KP_Next
        _ => UiKey.Other,
    };

    /// <summary>The text a key types, from its keysym's character: none for control characters (Enter, Tab, Backspace, Delete).</summary>
    public static int TextOf(uint utf32) => utf32 is >= 0x20 and not 0x7f and <= 0x10ffff ? (int)utf32 : 0;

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

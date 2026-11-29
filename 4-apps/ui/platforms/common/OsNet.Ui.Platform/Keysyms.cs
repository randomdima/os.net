namespace OsNet.Ui.Platform;

/// <summary>What X keysyms (X11's and XKB's, xkbcommon-keysyms.h) mean to the engine: the Wayland and X11 platforms both deliver them.</summary>
public static class Keysyms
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
}

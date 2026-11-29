namespace OsNet.Ui.Platform.Win32;

/// <summary>What Windows' virtual keys and character messages mean to the engine (WinUser.h).</summary>
internal static class Win32Keys
{
    /// <summary>The engine's key for a virtual key; <see cref="UiKey.Other"/> for one it has no name for.</summary>
    public static UiKey KeyOf(uint vk) => vk switch
    {
        0x09 => UiKey.Tab,
        0x0D => UiKey.Enter,
        0x1B => UiKey.Escape,
        0x20 => UiKey.Space,
        0x08 => UiKey.Backspace,
        0x2E => UiKey.Delete,
        0x25 => UiKey.ArrowLeft,
        0x26 => UiKey.ArrowUp,
        0x27 => UiKey.ArrowRight,
        0x28 => UiKey.ArrowDown,
        0x24 => UiKey.Home,
        0x23 => UiKey.End,
        0x21 => UiKey.PageUp,
        0x22 => UiKey.PageDown,
        _ => UiKey.Other,
    };

    /// <summary>A key that types no text, so its <c>WM_KEYDOWN</c> is delivered at once rather than with its <c>WM_CHAR</c>.</summary>
    public static bool IsNamed(UiKey key) => key is not (UiKey.Other or UiKey.Space);

    /// <summary>
    /// The text of a key Control is held with (Ctrl+C…): its <c>WM_CHAR</c> is a control character, so the text is the
    /// letter or digit of its virtual key; 0 for other keys.
    /// </summary>
    public static int ControlText(uint vk, bool shift) => vk switch
    {
        >= 'A' and <= 'Z' => shift ? (int)vk : (int)vk + ('a' - 'A'),
        >= '0' and <= '9' => (int)vk,
        _ => 0,
    };

    /// <summary>
    /// The modifiers a typed character is delivered with: AltGr arrives as Ctrl+Alt, and a character typed with both is the
    /// layout's third level (@ on a German layout), not a shortcut.
    /// </summary>
    public static UiModifiers TextModifiers(UiModifiers held)
        => (held & (UiModifiers.Control | UiModifiers.Alt)) == (UiModifiers.Control | UiModifiers.Alt) ? held & ~(UiModifiers.Control | UiModifiers.Alt) : held;

    /// <summary>
    /// Joins <c>WM_CHAR</c>'s UTF-16 units: a high surrogate is kept in <paramref name="high"/> until its low one; returns
    /// the UTF-32 character, or 0 while one is pending or for a lone surrogate.
    /// </summary>
    public static int Character(char unit, ref char high)
    {
        if (char.IsHighSurrogate(unit))
        {
            high = unit;
            return 0;
        }
        if (char.IsLowSurrogate(unit))
        {
            int joined = high != 0 ? char.ConvertToUtf32(high, unit) : 0;
            high = '\0';
            return joined;
        }
        high = '\0';
        return unit;
    }

    /// <summary>The DOM's button for a mouse message (WM_LBUTTONDOWN…), with XBUTTON1 as back and XBUTTON2 as forward; -1 for none.</summary>
    public static int ButtonOf(uint message, nuint wParam) => message switch
    {
        0x0201 or 0x0202 => 0,
        0x0207 or 0x0208 => 1,
        0x0204 or 0x0205 => 2,
        0x020B or 0x020C => ((uint)wParam >> 16) == 1 ? 3 : 4,
        _ => -1,
    };

    /// <summary>A standard cursor (IDC_*) for a cursor; 0 for none (hidden).</summary>
    public static int CursorOf(UiCursor cursor) => cursor switch
    {
        UiCursor.None => 0,
        UiCursor.Pointer => 32649,                          // IDC_HAND
        UiCursor.Text => 32513,                             // IDC_IBEAM
        UiCursor.Wait => 32514,
        UiCursor.Progress => 32650,                         // IDC_APPSTARTING
        UiCursor.Crosshair => 32515,
        UiCursor.Help => 32651,
        UiCursor.Move or UiCursor.Grab or UiCursor.Grabbing => 32646,   // IDC_SIZEALL: Windows has no hand that grabs
        UiCursor.NotAllowed => 32648,                       // IDC_NO
        UiCursor.EwResize => 32644,
        UiCursor.NsResize => 32645,
        UiCursor.NeswResize => 32643,
        UiCursor.NwseResize => 32642,
        _ => 32512,                                         // IDC_ARROW
    };

    /// <summary>Wheel notches from <c>WM_MOUSEWHEEL</c>'s delta (WHEEL_DELTA 120 per notch, positive away from the user: up).</summary>
    public const int WheelDelta = 120;
}

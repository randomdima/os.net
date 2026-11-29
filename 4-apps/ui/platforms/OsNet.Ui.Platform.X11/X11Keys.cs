namespace OsNet.Ui.Platform.X11;

/// <summary>What the core protocol's keyboard mapping, modifier state, buttons and cursor font glyphs mean to the engine.</summary>
internal static class X11Keys
{
    // The key and button events' state bits (xproto.h's KeyButMask).
    public const uint Shift = 1, Lock = 2, Control = 4, Mod1 = 8, Mod2 = 0x10, Mod4 = 0x40, Mod5 = 0x80;

    /// <summary>Wheel notches come as presses of buttons 4 to 7.</summary>
    public const int WheelUp = 4, WheelDown = 5, WheelLeft = 6, WheelRight = 7;

    public static UiModifiers ModifiersOf(uint state)
        => ((state & Shift) != 0 ? UiModifiers.Shift : 0) | ((state & Control) != 0 ? UiModifiers.Control : 0)
           | ((state & Mod1) != 0 ? UiModifiers.Alt : 0) | ((state & Mod4) != 0 ? UiModifiers.Meta : 0);

    /// <summary>
    /// The keysym a key types in <paramref name="state"/>, from its row of the core keyboard mapping (X11 protocol §5, "Keyboards"):
    /// pairs of (unshifted, shifted) per group. An XKB server lists the second group (a second layout) at 2 and AltGr's
    /// level 3 at 4, as its core-protocol view; the group comes in the state's bits 13-14. A pair whose second keysym is
    /// NoSymbol is a letter's lower and upper case. Caps Lock shifts letters; Num Lock swaps the keypad's pair.
    /// </summary>
    public static uint KeysymFor(ReadOnlySpan<uint> row, uint state)
    {
        int group = (int)((state >> 13) & 3);
        int pair = (state & Mod5) != 0 && row.Length > 4 && row[4] != 0 ? 4 : group > 0 && row.Length > 2 && row[2] != 0 ? 2 : 0;
        uint lower = pair < row.Length ? row[pair] : 0, upper = pair + 1 < row.Length ? row[pair + 1] : 0;
        if (upper == 0)
            (lower, upper) = CaseOf(lower);
        bool shift = (state & Shift) != 0;
        if ((state & Mod2) != 0 && IsKeypad(upper))
            return shift ? lower : upper;
        (uint caseLower, uint caseUpper) = CaseOf(lower);
        bool letter = caseLower != caseUpper;
        return shift ^ ((state & Lock) != 0 && letter) ? upper : lower;
    }

    private static bool IsKeypad(uint keysym) => keysym is >= 0xff80 and <= 0xffbd;

    /// <summary>A letter keysym's lower and upper case (Latin-1 keysyms are their characters, 0x1000000 + a code point Unicode's); others as they are.</summary>
    public static (uint Lower, uint Upper) CaseOf(uint keysym)
    {
        uint offset = keysym >= 0x1000100 && keysym <= 0x110ffff ? 0x1000000u : keysym is >= 0x20 and <= 0xff ? 0u : uint.MaxValue;
        if (offset == uint.MaxValue)
            return (keysym, keysym);
        string text = char.ConvertFromUtf32((int)(keysym - offset));
        int lower = char.ConvertToUtf32(text.ToLowerInvariant(), 0), upper = char.ConvertToUtf32(text.ToUpperInvariant(), 0);
        return (Keysym(lower), Keysym(upper));
    }

    private static uint Keysym(int codePoint) => codePoint <= 0xff ? (uint)codePoint : 0x1000000u + (uint)codePoint;

    /// <summary>The DOM's number for a core button (1 left, 2 middle, 3 right, 8 back, 9 forward); -1 for the wheel's and others.</summary>
    public static int ButtonOf(int button) => button switch
    {
        1 => 0,
        2 => 1,
        3 => 2,
        8 => 3,
        9 => 4,
        _ => -1,
    };

    /// <summary>The cursor font's glyph (X11/cursorfont.h) for a cursor; -1 for none (hidden).</summary>
    public static int GlyphOf(UiCursor cursor) => cursor switch
    {
        UiCursor.None => -1,
        UiCursor.Pointer => 60,                             // XC_hand2
        UiCursor.Text => 152,                               // XC_xterm
        UiCursor.Move or UiCursor.Grabbing => 52,           // XC_fleur
        UiCursor.NotAllowed => 24,                          // XC_circle
        UiCursor.Grab => 58,                                // XC_hand1
        UiCursor.Wait or UiCursor.Progress => 150,          // XC_watch
        UiCursor.Crosshair => 34,                           // XC_crosshair
        UiCursor.Help => 92,                                // XC_question_arrow
        UiCursor.EwResize => 108,                           // XC_sb_h_double_arrow
        UiCursor.NsResize => 116,                           // XC_sb_v_double_arrow
        UiCursor.NwseResize => 14,                          // XC_bottom_right_corner
        UiCursor.NeswResize => 12,                          // XC_bottom_left_corner
        _ => 68,                                            // XC_left_ptr
    };
}

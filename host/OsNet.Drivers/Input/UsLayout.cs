namespace OsNet.Drivers.Input
{
    /// <summary>
    /// The US keyboard layout's text (Input-Plan.md I3; I4 makes layouts data): what a HID usage types, with Shift and
    /// Caps Lock. 0 for keys that type nothing.
    /// </summary>
    public static class UsLayout
    {
        // Usages 0x04-0x38 and the keypad (0x54-0x63), plain and shifted; '\0' = no text.
        private const string Plain = "abcdefghijklmnopqrstuvwxyz1234567890\n\x1b\b\t -=[]\\\0;'`,./";
        private const string Shifted = "ABCDEFGHIJKLMNOPQRSTUVWXYZ!@#$%^&*()\n\x1b\b\t _+{}|\0:\"~<>?";
        private const string Keypad = "/*-+\n1234567890.";

        public static int Text(ushort usage, bool shift, bool capsLock)
        {
            if (usage >= 0x04 && usage <= 0x38)
            {
                char c = (shift ? Shifted : Plain)[usage - 0x04];
                if (capsLock && c is >= 'a' and <= 'z')
                    c = (char)(c - 'a' + 'A');
                else if (capsLock && c is >= 'A' and <= 'Z')
                    c = (char)(c - 'A' + 'a');
                return c;
            }
            if (usage >= 0x54 && usage <= 0x63)
                return Keypad[usage - 0x54];
            return usage == 0x64 ? (shift ? '|' : '\\') : 0;
        }
    }
}

namespace System
{
    /// <summary>A key read from the console. os.net reports characters; keys without one map to <see cref="ConsoleKey.NoName"/>.</summary>
    public readonly struct ConsoleKeyInfo : IEquatable<ConsoleKeyInfo>
    {
        private readonly char _keyChar;
        private readonly ConsoleKey _key;
        private readonly ConsoleModifiers _modifiers;

        public ConsoleKeyInfo(char keyChar, ConsoleKey key, bool shift, bool alt, bool control)
        {
            _keyChar = keyChar;
            _key = key;
            _modifiers = (shift ? ConsoleModifiers.Shift : 0) | (alt ? ConsoleModifiers.Alt : 0) | (control ? ConsoleModifiers.Control : 0);
        }

        public char KeyChar => _keyChar;
        public ConsoleKey Key => _key;
        public ConsoleModifiers Modifiers => _modifiers;

        public bool Equals(ConsoleKeyInfo obj) => obj._keyChar == _keyChar && obj._key == _key && obj._modifiers == _modifiers;
        public override bool Equals(object value) => value is ConsoleKeyInfo info && Equals(info);
        public override int GetHashCode() => _keyChar | ((int)_key << 16) | ((int)_modifiers << 24);
        public static bool operator ==(ConsoleKeyInfo a, ConsoleKeyInfo b) => a.Equals(b);
        public static bool operator !=(ConsoleKeyInfo a, ConsoleKeyInfo b) => !a.Equals(b);

        internal static ConsoleKey KeyFromChar(char c)
        {
            if (c >= 'a' && c <= 'z')
                return (ConsoleKey)(c - 'a' + 'A');
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                return (ConsoleKey)c;
            return c switch
            {
                '\r' or '\n' => ConsoleKey.Enter,
                '\b' => ConsoleKey.Backspace,
                '\t' => ConsoleKey.Tab,
                ' ' => ConsoleKey.Spacebar,
                (char)27 => ConsoleKey.Escape,
                _ => ConsoleKey.NoName,
            };
        }
    }

    /// <summary>The subset of the framework's ConsoleKey values os.net reports (same numbering).</summary>
    public enum ConsoleKey
    {
        Backspace = 8,
        Tab = 9,
        Enter = 13,
        Escape = 27,
        Spacebar = 32,
        D0 = 48, D1, D2, D3, D4, D5, D6, D7, D8, D9,
        A = 65, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
        NoName = 252,
    }

    [Flags]
    public enum ConsoleModifiers
    {
        Alt = 1,
        Shift = 2,
        Control = 4,
    }
}

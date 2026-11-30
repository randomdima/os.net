namespace OsNet.Kernel.Boot
{
    /// <summary>Kernel command line from the bootloader entry (<c>cmdline:</c> in limine.conf): space-separated flags.</summary>
    internal static unsafe class CommandLine
    {
        private static byte* s_text;

        /// <summary><c>test</c>: run the in-kernel test suites and report the result to the host instead of booting normally.</summary>
        public static bool TestMode { get; private set; }

        public static byte* Text => s_text;

        public static void Initialize(BootRequests* boot)
        {
            var response = (ExecutableCommandLineResponse*)boot->ExecutableCommandLine.Response;
            s_text = response != null ? response->CommandLine : null;
            TestMode = HasFlag("test");
        }

        public static bool HasFlag(string flag)
        {
            byte* cursor = s_text;
            while (NextToken(ref cursor, out byte* token, out byte* end))
            {
                if (Matches(token, end, flag))
                    return true;
            }
            return false;
        }

        /// <summary>Whether a <c>name=value</c> option is there; allocation-free, for boot before the GC.</summary>
        public static bool HasOption(string name)
        {
            byte* cursor = s_text;
            while (NextToken(ref cursor, out byte* token, out byte* end))
            {
                byte* equals = token + name.Length;
                if (equals < end && *equals == '=' && Matches(token, equals, name))
                    return true;
            }
            return false;
        }

        /// <summary>The value of a <c>name=value</c> option, or null if absent.</summary>
        public static string Option(string name)
        {
            byte* cursor = s_text;
            while (NextToken(ref cursor, out byte* token, out byte* end))
            {
                byte* equals = token + name.Length;
                if (equals < end && *equals == '=' && Matches(token, equals, name))
                    return new string((sbyte*)equals + 1, 0, (int)(end - equals - 1));
            }
            return null;
        }

        /// <summary>The number of a <c>name=value</c> option (decimal, or hexadecimal after <c>0x</c>), or <paramref name="fallback"/>; allocation-free.</summary>
        public static ulong Number(string name, ulong fallback) => TryNumber(name, out ulong value) ? value : fallback;

        public static bool TryNumber(string name, out ulong value)
        {
            fixed (char* chars = name)
                return TryNumber(chars, name.Length, out value);
        }

        /// <summary>As <see cref="Number(string, ulong)"/>, for a name in ASCII bytes (from native code).</summary>
        public static bool TryNumber(byte* name, out ulong value)
        {
            int length = 0;
            while (name[length] != 0)
                length++;
            char* chars = stackalloc char[length];
            for (int i = 0; i < length; i++)
                chars[i] = (char)name[i];
            return TryNumber(chars, length, out value);
        }

        private static bool TryNumber(char* name, int nameLength, out ulong value)
        {
            value = 0;
            byte* cursor = s_text;
            while (NextToken(ref cursor, out byte* token, out byte* end))
            {
                byte* equals = token + nameLength;
                if (equals >= end || *equals != '=')
                    continue;
                bool same = true;
                for (int i = 0; i < nameLength && same; i++)
                    same = token[i] == name[i];
                if (!same)
                    continue;
                byte* digit = equals + 1;
                ulong radix = 10;
                if (end - digit > 2 && digit[0] == '0' && (digit[1] == 'x' || digit[1] == 'X'))
                {
                    radix = 16;
                    digit += 2;
                }
                for (; digit < end; digit++)
                {
                    int d = *digit >= '0' && *digit <= '9' ? *digit - '0'
                        : *digit >= 'a' && *digit <= 'f' ? *digit - 'a' + 10
                        : *digit >= 'A' && *digit <= 'F' ? *digit - 'A' + 10 : 99;
                    if ((ulong)d >= radix)
                        return false;
                    value = value * radix + (ulong)d;
                }
                return true;
            }
            return false;
        }

        /// <summary>Visits every <c>prefix.name=value</c> option with the name after the prefix and its dot.</summary>
        public static void ForEachOption(string prefix, delegate*<string, string, void> visit)
        {
            byte* cursor = s_text;
            while (NextToken(ref cursor, out byte* token, out byte* end))
            {
                byte* dot = token + prefix.Length;
                if (dot >= end || *dot != '.' || !Matches(token, dot, prefix))
                    continue;
                byte* equals = dot + 1;
                while (equals < end && *equals != '=')
                    equals++;
                if (equals == end || equals == dot + 1)
                    continue;
                visit(new string((sbyte*)dot + 1, 0, (int)(equals - dot - 1)), new string((sbyte*)equals + 1, 0, (int)(end - equals - 1)));
            }
        }

        /// <summary>Advances <paramref name="cursor"/> past the next space-separated token; false at the end.</summary>
        private static bool NextToken(ref byte* cursor, out byte* start, out byte* end)
        {
            start = end = null;
            if (cursor == null)
                return false;
            while (*cursor == ' ')
                cursor++;
            if (*cursor == 0)
                return false;
            start = cursor;
            while (*cursor != 0 && *cursor != ' ')
                cursor++;
            end = cursor;
            return true;
        }

        private static bool Matches(byte* start, byte* end, string flag)
        {
            if (end - start != flag.Length)
                return false;
            char* chars = Runtime.StringData.Chars(flag);
            for (int i = 0; i < flag.Length; i++)
            {
                if (start[i] != chars[i])
                    return false;
            }
            return true;
        }
    }
}

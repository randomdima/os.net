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
            if (s_text == null)
                return false;
            byte* token = s_text;
            while (*token != 0)
            {
                while (*token == ' ')
                    token++;
                byte* end = token;
                while (*end != 0 && *end != ' ')
                    end++;
                if (Matches(token, end, flag))
                    return true;
                token = end;
            }
            return false;
        }

        /// <summary>The value of a <c>name=value</c> option, or null if absent.</summary>
        public static string Option(string name)
        {
            if (s_text == null)
                return null;
            byte* token = s_text;
            while (*token != 0)
            {
                while (*token == ' ')
                    token++;
                byte* end = token;
                while (*end != 0 && *end != ' ')
                    end++;
                byte* equals = token + name.Length;
                if (equals < end && *equals == '=' && Matches(token, equals, name))
                    return new string((sbyte*)equals + 1, 0, (int)(end - equals - 1));
                token = end;
            }
            return null;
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

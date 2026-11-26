using System.Runtime.InteropServices;

namespace System
{
    /// <summary>Standard output for os.net apps: lines written here appear on the kernel console (framebuffer and serial).</summary>
    public static unsafe class Console
    {
        [DllImport("osnet", EntryPoint = "OsNetConsole_Write")]
        private static extern void WriteChars(char* text, int length);

        public static void Write(string value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            fixed (char* text = value)
                WriteChars(text, value.Length);
        }

        public static void Write(char value) => WriteChars(&value, 1);

        public static void Write(int value) => Write(value.ToString());

        public static void Write(long value) => Write(value.ToString());

        public static void Write(bool value) => Write(value ? "True" : "False");

        public static void Write(object value) => Write(value?.ToString());

        public static void WriteLine() => Write('\n');

        public static void WriteLine(string value)
        {
            Write(value);
            Write('\n');
        }

        public static void WriteLine(char value)
        {
            Write(value);
            Write('\n');
        }

        public static void WriteLine(int value) => WriteLine(value.ToString());

        public static void WriteLine(long value) => WriteLine(value.ToString());

        public static void WriteLine(bool value) => WriteLine(value ? "True" : "False");

        public static void WriteLine(object value) => WriteLine(value?.ToString());
    }
}

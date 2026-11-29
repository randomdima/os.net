using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Runtime;

namespace OsNet.Kernel.Console
{
    /// <summary>Reads a line from <see cref="ConsoleInput"/> with echo and backspace editing.</summary>
    internal static unsafe class LineEditor
    {
        public const int MaxLength = 200;

        /// <returns>The line without its terminator; null when Ctrl+C abandons it or the console is another thread's.</returns>
        public static string ReadLine()
        {
            char* buffer = stackalloc char[MaxLength];
            int length = 0;
            while (true)
            {
                if (!ConsoleInput.TryRead(out char c))
                    return null;
                if (c == '\n')
                {
                    Log.WriteChar('\n');
                    return StringData.Create(buffer, length);
                }
                if (c == '\b')
                {
                    if (length > 0)
                    {
                        length--;
                        Log.Write("\b \b");
                    }
                    continue;
                }
                if (c == '\x03')
                {
                    Log.WriteLine("^C");
                    return null;
                }
                if (c < ' ' || length == MaxLength)
                    continue;
                buffer[length++] = c;
                Log.WriteChar(c);
            }
        }
    }
}

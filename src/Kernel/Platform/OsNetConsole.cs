using System.Runtime;
using OsNet.Kernel.Console;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Platform
{
    /// <summary>The os.net ABI's console, behind os.net's System.Console (framework/System.Console).</summary>
    internal static unsafe class OsNetConsole
    {
        [RuntimeExport("OsNetConsole_Write")]
        private static void Write(char* text, int length)
        {
            for (int i = 0; i < length; i++)
                Log.WriteChar(text[i]);
        }

        /// <summary>
        /// Reads one edited line (the kernel's line editor: echo, backspace) into <paramref name="buffer"/>.
        /// </summary>
        /// <returns>The line's length, at most <paramref name="capacity"/>; the rest of a longer line is dropped.</returns>
        [RuntimeExport("OsNetConsole_ReadLine")]
        private static int ReadLine(char* buffer, int capacity)
        {
            string line = LineEditor.ReadLine();
            int length = line.Length < capacity ? line.Length : capacity;
            for (int i = 0; i < length; i++)
                buffer[i] = line[i];
            return length;
        }

        /// <summary>Waits for one key from the keyboard or serial port, without echo.</summary>
        [RuntimeExport("OsNetConsole_ReadKey")]
        private static int ReadKey() => ConsoleInput.Read();
    }
}

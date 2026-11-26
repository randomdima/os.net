using System.Runtime.InteropServices;

namespace OsNet.Host
{
    /// <summary>The os.net ABI the host alone uses (<c>OsNetHost_*</c>, bound to the nucleus by entry point).</summary>
    internal static unsafe class Nucleus
    {
        [DllImport("osnet", EntryPoint = "OsNetHost_CommandLine")]
        private static extern int CommandLineNative(char* buffer, int capacity);

        [DllImport("osnet", EntryPoint = "OsNetHost_Log")]
        private static extern void LogNative(char* text, int length);

        [DllImport("osnet", EntryPoint = "OsNetHost_PowerOff")]
        public static extern void PowerOff();

        [DllImport("osnet", EntryPoint = "OsNetHost_Reboot")]
        public static extern void Reboot();

        /// <summary>Gives the console back to the nucleus: a thread blocked reading it sees end of input.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ReturnConsole")]
        public static extern void ReturnConsole();

        /// <summary>The kernel command line, as the bootloader passed it.</summary>
        public static string CommandLine()
        {
            int length = CommandLineNative(null, 0);
            var text = new string('\0', length);
            fixed (char* chars = text)
                CommandLineNative(chars, length);
            return text;
        }

        /// <summary>Writes <paramref name="text"/> to the nucleus log (serial and screen) in one piece.</summary>
        public static void Log(string text)
        {
            fixed (char* chars = text)
                LogNative(chars, text.Length);
        }
    }
}

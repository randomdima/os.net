using System.Runtime;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Platform
{
    /// <summary>The os.net ABI's console output, behind os.net's System.Console (framework/System.Console).</summary>
    internal static unsafe class OsNetConsole
    {
        [RuntimeExport("OsNetConsole_Write")]
        private static void Write(char* text, int length)
        {
            for (int i = 0; i < length; i++)
                Log.WriteChar(text[i]);
        }
    }
}

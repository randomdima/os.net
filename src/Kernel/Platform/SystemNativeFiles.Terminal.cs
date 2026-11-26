using System.Runtime;
using OsNet.Kernel.FileSystems;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The terminal side of System.Console's Unix layer. The console reports itself as no terminal (IsATty is
    /// false), so System.Console reads and writes it as plain streams: input arrives a line at a time from the
    /// kernel's line editor, which already echoes; there is no raw mode, terminfo or signal setup to do.
    /// </summary>
    internal static unsafe partial class SystemNativeFiles
    {
        [RuntimeExport("SystemNative_IsATty")]
        private static int IsATty(nint fd) => 0;

        [RuntimeExport("SystemNative_InitializeTerminalAndSignalHandling")]
        private static int InitializeTerminalAndSignalHandling() => 1;

        [RuntimeExport("SystemNative_UninitializeTerminal")]
        private static void UninitializeTerminal() { }

        [RuntimeExport("SystemNative_SetKeypadXmit")]
        private static void SetKeypadXmit(nint fd, byte* terminfoString) { }

        [RuntimeExport("SystemNative_SetTerminalInvalidationHandler")]
        private static void SetTerminalInvalidationHandler(void* handler) { }

        /// <summary>Ctrl+C is input, not a signal: there are no signals.</summary>
        [RuntimeExport("SystemNative_GetSignalForBreak")]
        private static int GetSignalForBreak() => 0;

        [RuntimeExport("SystemNative_SetSignalForBreak")]
        private static int SetSignalForBreak(int signalForBreak) => 1;

        private struct WindowSize
        {
            public ushort Rows;
            public ushort Columns;
            public ushort PixelWidth;
            public ushort PixelHeight;
        }

        /// <summary>The framebuffer console's size in characters (80x25 when there is no framebuffer).</summary>
        [RuntimeExport("SystemNative_GetWindowSize")]
        private static int GetWindowSize(nint fd, WindowSize* size)
        {
            int columns = Console.FramebufferConsole.Columns, rows = Console.FramebufferConsole.Rows;
            size->Columns = (ushort)(columns > 0 ? columns : 80);
            size->Rows = (ushort)(rows > 0 ? rows : 25);
            size->PixelWidth = 0;
            size->PixelHeight = 0;
            return 0;
        }
    }
}

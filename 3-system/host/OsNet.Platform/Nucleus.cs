using System.Runtime.InteropServices;

namespace OsNet.Platform
{
    /// <summary>The nucleus entry points the platform layer uses: errno, the log, console input, and the ramdisk.</summary>
    internal static unsafe class Nucleus
    {
        [DllImport("osnet", EntryPoint = "SystemNative_SetErrNo")]
        public static extern void SetErrNo(int error);

        [DllImport("osnet", EntryPoint = "SystemNative_GetErrNo")]
        public static extern int GetErrNo();

        [DllImport("osnet", EntryPoint = "OsNetHost_Log")]
        public static extern void Log(char* text, int length);

        /// <summary>The log's history from <paramref name="position"/> on (its oldest byte if that is gone), advancing it; bytes copied, 0 if nothing is newer.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_LogRead")]
        public static extern int LogRead(byte* buffer, int count, ulong* position);

        /// <summary>1 when the screen is the log's only output (no serial port).</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_LogScreenOnly")]
        public static extern int LogScreenOnly();

        /// <summary>The next typed character, waiting for it; -1 while the console belongs to another thread.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ConsoleRead")]
        public static extern int ConsoleRead();

        [DllImport("osnet", EntryPoint = "OsNetHost_RamdiskCount")]
        public static extern int RamdiskCount();

        [DllImport("osnet", EntryPoint = "OsNetHost_RamdiskFile")]
        public static extern int RamdiskFile(int index, byte** path, byte** data, ulong* size);

        /// <summary>The kernel's I/O wait kind (as <c>OsNet.Runtime.ThreadRoles.Wait.Io</c>).</summary>
        public const int IoWait = 4;

        /// <summary>The calling thread's next wait is of <paramref name="kind"/> (thread dumps; the kernel counts blocked pool workers itself).</summary>
        [DllImport("osnet", EntryPoint = "OsNetApps_ExpectWait")]
        public static extern void ExpectWait(int kind);
    }
}

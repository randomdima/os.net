using System.Runtime.InteropServices;

namespace OsNet.Platform
{
    /// <summary>The nucleus entry points the platform layer uses: errno, the log, console input, the ramdisk and sockets.</summary>
    internal static unsafe class Nucleus
    {
        [DllImport("osnet", EntryPoint = "SystemNative_SetErrNo")]
        public static extern void SetErrNo(int error);

        [DllImport("osnet", EntryPoint = "SystemNative_GetErrNo")]
        public static extern int GetErrNo();

        [DllImport("osnet", EntryPoint = "OsNetHost_Log")]
        public static extern void Log(char* text, int length);

        /// <summary>The next typed character, waiting for it; -1 while the console belongs to another thread.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ConsoleRead")]
        public static extern int ConsoleRead();

        [DllImport("osnet", EntryPoint = "OsNetHost_RamdiskCount")]
        public static extern int RamdiskCount();

        [DllImport("osnet", EntryPoint = "OsNetHost_RamdiskFile")]
        public static extern int RamdiskFile(int index, byte** path, byte** data, ulong* size);

        [DllImport("osnet", EntryPoint = "OsNetNet_Socket")]
        public static extern int SocketOpen(nint fd, int addressFamily, int socketType, int protocolType);

        [DllImport("osnet", EntryPoint = "OsNetNet_Accept")]
        public static extern int SocketAccept(nint fd, byte* address, int* addressLength, nint acceptedFd);

        [DllImport("osnet", EntryPoint = "OsNetNet_Read")]
        public static extern int SocketRead(nint fd, byte* buffer, int count);

        [DllImport("osnet", EntryPoint = "OsNetNet_Write")]
        public static extern int SocketWrite(nint fd, byte* buffer, int count);

        [DllImport("osnet", EntryPoint = "OsNetNet_Close")]
        public static extern int SocketClose(nint fd);
    }
}

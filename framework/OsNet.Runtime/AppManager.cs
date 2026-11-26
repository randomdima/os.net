using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OsNet.Apps;

namespace OsNet.Runtime
{
    /// <summary><see cref="IAppManager"/> over the execution engine: apps run in the caller's domain, on its thread.</summary>
    public sealed unsafe class AppManager : IAppManager
    {
        [DllImport("osnet", EntryPoint = "OsNetApps_Run")]
        private static extern int RunNative(char* commandLine, int length);

        [DllImport("osnet", EntryPoint = "OsNetApps_RunImage")]
        private static extern int RunImageNative(byte* image, int length, char* arguments, int argumentsLength);

        [DllImport("osnet", EntryPoint = "OsNetApps_List")]
        private static extern int ListNative(char* buffer, int capacity);

        public int Run(string commandLine)
        {
            fixed (char* chars = commandLine)
                return RunNative(chars, commandLine.Length);
        }

        public int RunImage(ReadOnlySpan<byte> image, string arguments = "")
        {
            fixed (byte* bytes = image)
            fixed (char* chars = arguments)
                return RunImageNative(bytes, image.Length, chars, arguments.Length);
        }

        public IReadOnlyList<string> List()
        {
            var buffer = new char[1024];
            int length;
            while (true)
            {
                fixed (char* chars = buffer)
                    length = ListNative(chars, buffer.Length);
                if (length <= buffer.Length)
                    break;
                buffer = new char[length];
            }
            return length == 0 ? Array.Empty<string>() : new string(buffer, 0, length).Split('\n');
        }
    }
}

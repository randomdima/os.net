using System.Runtime.InteropServices;

namespace OsNet.Runtime
{
    /// <summary>The apps in the ramdisk, and running one from another (same app domain, same thread).</summary>
    public static unsafe class AppLauncher
    {
        [DllImport("osnet", EntryPoint = "OsNetApps_Run")]
        private static extern int RunNative(char* name, int length);

        [DllImport("osnet", EntryPoint = "OsNetApps_List")]
        private static extern int ListNative(char* buffer, int capacity);

        /// <summary>Runs <paramref name="name"/>.dll's entry point to completion.</summary>
        /// <returns>Its exit code; -1 if there is no such app.</returns>
        public static int Run(string name)
        {
            fixed (char* chars = name)
                return RunNative(chars, name.Length);
        }

        /// <summary>The names of the apps in the ramdisk, without ".dll".</summary>
        public static string[] List()
        {
            char* buffer = stackalloc char[1024];
            int length = ListNative(buffer, 1024);
            return length == 0 ? new string[0] : new string(buffer, 0, length).Split('\n');
        }
    }
}

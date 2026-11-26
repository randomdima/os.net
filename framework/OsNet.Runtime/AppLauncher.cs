using System.Runtime.InteropServices;

namespace OsNet.Runtime
{
    /// <summary>The apps in the ramdisk, and running one from another (same app domain, same thread).</summary>
    public static unsafe class AppLauncher
    {
        [DllImport("osnet", EntryPoint = "OsNetApps_Run")]
        private static extern int RunNative(char* name, int length);

        [DllImport("osnet", EntryPoint = "OsNetApps_RunImage")]
        private static extern int RunImageNative(byte* image, int length, char* commandLine, int commandLineLength);

        [DllImport("osnet", EntryPoint = "OsNetApps_List")]
        private static extern int ListNative(char* buffer, int capacity);

        /// <summary>Runs <paramref name="name"/>.dll's entry point to completion.</summary>
        /// <returns>Its exit code; -1 if there is no such app.</returns>
        public static int Run(string name)
        {
            fixed (char* chars = name)
                return RunNative(chars, name.Length);
        }

        /// <summary>
        /// Loads the assembly in <paramref name="image"/> and runs its entry point with <paramref name="arguments"/>
        /// (separated by spaces). Its simple name must not be loaded yet: assemblies are never unloaded.
        /// </summary>
        /// <returns>Its exit code; -2 if the image is invalid or its name is taken.</returns>
        public static int RunImage(byte[] image, string arguments = "")
        {
            fixed (byte* bytes = image)
            fixed (char* chars = arguments)
                return RunImageNative(bytes, image.Length, chars, arguments.Length);
        }

        /// <summary>The names of the apps in the ramdisk, without ".dll".</summary>
        public static string[] List()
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
            return length == 0 ? new string[0] : new string(buffer, 0, length).Split('\n');
        }
    }
}

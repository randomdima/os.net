using System;
using System.Runtime.InteropServices;

namespace OsNet.Runtime
{
    /// <summary>
    /// Runs an app's entry point for the execution engine. An exception the app does not handle ends the app,
    /// not the machine: it is reported and the app exits with <see cref="UnhandledExceptionExitCode"/>.
    /// </summary>
    public static unsafe class AppHost
    {
        public const int UnhandledExceptionExitCode = 255;

        [DllImport("osnet", EntryPoint = "OsNetApps_TypeName")]
        private static extern int TypeName(object value, char* buffer, int capacity);

        public static int Run(delegate*<int> main)
        {
            try
            {
                return main();
            }
            catch (Exception e)
            {
                return Report(e);
            }
        }

        public static int RunVoid(delegate*<void> main)
        {
            try
            {
                main();
                return 0;
            }
            catch (Exception e)
            {
                return Report(e);
            }
        }

        public static int RunWithArguments(delegate*<string[], int> main, string[] arguments)
        {
            try
            {
                return main(arguments);
            }
            catch (Exception e)
            {
                return Report(e);
            }
        }

        public static int RunVoidWithArguments(delegate*<string[], void> main, string[] arguments)
        {
            try
            {
                main(arguments);
                return 0;
            }
            catch (Exception e)
            {
                return Report(e);
            }
        }

        /// <remarks>The type name comes from the engine: the app world has no reflection metadata.</remarks>
        private static int Report(Exception e)
        {
            char* name = stackalloc char[256];
            int length = TypeName(e, name, 256);
            Console.WriteLine("Unhandled exception: " + new string(name, 0, length) + ": " + e.Message);
            return UnhandledExceptionExitCode;
        }
    }
}

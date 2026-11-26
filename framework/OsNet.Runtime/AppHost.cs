using System;
using System.Threading;

namespace OsNet.Runtime
{
    /// <summary>
    /// Runs an app's entry point for the execution engine. An exception the app does not handle ends the app,
    /// not the machine: it is reported and the app exits with <see cref="UnhandledExceptionExitCode"/>.
    /// </summary>
    public static unsafe class AppHost
    {
        public const int UnhandledExceptionExitCode = 255;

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

        /// <summary>As .NET reports one: the exception's type, message and stack trace.</summary>
        private static int Report(Exception e)
        {
            Console.WriteLine("Unhandled exception: " + e.ToString());
            return UnhandledExceptionExitCode;
        }

        /// <summary>
        /// The engine reports an exception nothing caught on a thread other than an app's main thread here, before
        /// it ends that thread alone.
        /// </summary>
        public static void ReportUnhandledOnThread(Exception e)
        {
            try
            {
                Thread thread = Thread.CurrentThread;
                Console.WriteLine($"Unhandled exception on thread {thread.ManagedThreadId}{(thread.Name is { } name ? " (" + name + ")" : "")}: {e}");
            }
            catch
            {
            }
        }
    }
}

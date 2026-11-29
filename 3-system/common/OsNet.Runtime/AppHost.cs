using System;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Apps;

namespace OsNet.Runtime
{
    /// <summary>
    /// Runs an app's entry point for the execution engine, and contains its failures (Tech-Debt C28): an exception the app
    /// does not handle, on any of its threads, ends the app, not the machine. It is reported, the app exits with
    /// <see cref="UnhandledExceptionExitCode"/>, and the app manager stops its scope.
    /// </summary>
    public static unsafe class AppHost
    {
        public const int UnhandledExceptionExitCode = IAppManager.Crashed;

        [DllImport("osnet", EntryPoint = "OsNetApps_ExceptionContext")]
        private static extern int ExceptionContext(object exception);

        [DllImport("osnet", EntryPoint = "OsNetApps_MarkCrashed")]
        private static extern void MarkCrashed(int context);

        private static Action<int> s_crashed;

        /// <summary>
        /// The app manager's: called with an app's id when an exception nothing handled ended one of its threads, so it can
        /// stop the app. Without one (apps the nucleus runs itself), the app only exits with 255.
        /// </summary>
        public static void OnCrash(Action<int> stop) => s_crashed = stop;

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
        /// Called by the engine once the framework is initialized. The pool's work items, threads' start routines and the
        /// finalizer loop catch what this handler handles, so the failed thread unwinds (running its <c>finally</c> blocks)
        /// and ends, a pool worker goes on to its next item, and the owning app is stopped.
        /// </summary>
        public static void InstallUnhandledExceptionHandler() => ExceptionHandling.SetUnhandledExceptionHandler(OnUnhandled);

        /// <summary>The app is the one whose code threw; else the scope the thread runs for; 0 for the host itself.</summary>
        private static bool OnUnhandled(Exception e)
        {
            int app = 0;
            try
            {
                app = ExceptionContext(e);
                if (app == 0)
                    app = App.Current?.Id ?? 0;
                Thread thread = Thread.CurrentThread;
                Crash(app, $"Unhandled exception on thread {thread.ManagedThreadId}{(thread.Name is { } name ? " (" + name + ")" : "")}"
                    + $"{(app != 0 ? $" of app {App.Current?.Name ?? app.ToString()}" : " of the host")}: {e}");
            }
            catch
            {
            }
            return true;
        }

        /// <summary>Reports <paramref name="message"/>, then marks app <paramref name="app"/> as crashed and asks for it to be stopped.</summary>
        internal static void Crash(int app, string message)
        {
            try
            {
                Console.WriteLine(message);
            }
            catch
            {
            }
            if (app == 0)
                return;
            MarkCrashed(app);
            s_crashed?.Invoke(app);
        }

        /// <summary>
        /// The engine reports an exception nothing caught on a thread that has no handler of its own (a thread the engine
        /// started, not through <c>Thread</c>) here, before it ends that thread alone.
        /// </summary>
        public static void ReportUnhandledOnThread(Exception e) => OnUnhandled(e);
    }
}

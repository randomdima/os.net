using System;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Apps;

namespace OsNet.Runtime
{
    /// <summary>
    /// The calling app's scope (OS-Plan.md §3.7), as the app manager sets it on an app's first thread; it flows with the
    /// <see cref="ExecutionContext"/> to the threads, work items and continuations the app starts. It tags work for
    /// attribution (descriptors, faults), and is not an isolation boundary by itself (§3.11).
    /// </summary>
    public static unsafe class App
    {
        private static readonly AsyncLocal<IAppEnvironment> s_current = new AsyncLocal<IAppEnvironment>();

        /// <summary>In an isolated universe, its one app: every thread of the universe runs for it (<see cref="Isolated"/>).</summary>
        private static IAppEnvironment s_universeApp;

        [DllImport("osnet", EntryPoint = "OsNetApps_CallerContext")]
        private static extern int CallerContext();

        [DllImport("osnet", EntryPoint = "OsNetApps_ExitThread")]
        private static extern void ExitThread();

        [DllImport("osnet", EntryPoint = "OsNetApps_FailFast")]
        private static extern void FailFastNative(char* message, int length);

        /// <summary>The calling app's scope; null in system code outside any app.</summary>
        public static IAppEnvironment Current => s_current.Value ?? s_universeApp;

        /// <summary>
        /// Whether the calling app runs isolated (OS-Plan.md §3.11): in a type universe of its own, where services from other
        /// apps are copying proxies and objects cross by value, not by reference.
        /// </summary>
        public static bool Isolated => s_universeApp != null;

        /// <summary>Once, by <see cref="OsNet.Runtime.Isolated.Enter"/>: the isolated universe's app.</summary>
        internal static void SetUniverseApp(IAppEnvironment app) => s_universeApp = app;

        /// <summary>The calling app's services (<see cref="IAppEnvironment.Services"/>).</summary>
        public static IServiceProvider Services => Current?.Services ?? throw new InvalidOperationException("not called from an app");

        /// <summary>The calling app's id: its scope's, else that of the app code on the calling thread's stack; 0 for none.</summary>
        public static int CurrentId => Current?.Id ?? CallerContext();

        /// <summary>Makes <paramref name="app"/> the calling flow's scope until the returned scope is disposed.</summary>
        public static Scope Enter(IAppEnvironment app)
        {
            IAppEnvironment previous = s_current.Value;
            s_current.Value = app;
            return new Scope(previous);
        }

        public readonly struct Scope(IAppEnvironment previous) : IDisposable
        {
            public void Dispose() => s_current.Value = previous;
        }

        /// <summary>What the engine makes <c>AppContext.BaseDirectory</c>: the calling app's directory.</summary>
        public static string GetBaseDirectory() => Current?.BaseDirectory ?? "/system/";

        /// <summary>What the engine makes <c>Environment.FailFast(string)</c>.</summary>
        public static void FailFast(string message) => FailFastWithException(message, null);

        /// <summary>
        /// What the engine makes <c>Environment.FailFast(string, Exception)</c>: ends the calling app, as upstream ends the
        /// process. The calling thread ends at once, without running its <c>finally</c> blocks; the app's scope is then
        /// stopped. Outside any app (the host's own code), it stops the machine.
        /// </summary>
        public static void FailFastWithException(string message, Exception exception)
        {
            int app = CurrentId;
            if (app == 0)
            {
                string text = message + (exception != null ? ": " + exception : "");
                fixed (char* chars = text)
                    FailFastNative(chars, text.Length);
            }
            AppHost.Crash(app, $"Process terminated. {message}{(exception != null ? Environment.NewLine + exception : "")}");
            ExitThread();
            Thread.Sleep(Timeout.Infinite);      // the boot thread is never ended
        }
    }
}

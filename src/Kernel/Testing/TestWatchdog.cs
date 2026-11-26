using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Platform;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Testing
{
    /// <summary>Fails the run with a thread dump when one test runs longer than <see cref="LimitSeconds"/>.</summary>
    internal static unsafe class TestWatchdog
    {
        public const ulong LimitSeconds = 60;

        private static string s_current;
        private static ulong s_startedAt;

        public static void Start() => Scheduler.Create(&Watch, null, joinable: false);

        public static void Enter(string test)
        {
            s_current = test;
            s_startedAt = Tsc.NanosecondsSinceBoot;
        }

        public static void Leave() => s_current = null;

        private static void Watch(void* argument)
        {
            while (true)
            {
                Scheduler.Sleep(1000);
                string test = s_current;
                if (test == null || Tsc.NanosecondsSinceBoot - s_startedAt < LimitSeconds * 1_000_000_000)
                    continue;
                Log.Write("[test] watchdog: ");
                Log.Write(test);
                Log.WriteLine(" did not finish");
                ThreadDump.All();
                QemuDebugExit.Exit(QemuDebugExit.Failure);
                Cpu.HaltForever();
            }
        }
    }
}

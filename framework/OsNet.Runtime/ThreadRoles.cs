using System.Runtime.InteropServices;

namespace OsNet.Runtime
{
    /// <summary>
    /// What a thread is for, told to the kernel scheduler (Scheduling-Plan.md S2), and the pool's idle parking in the
    /// kernel. The engine calls these first thing in the thread procedures of the pool, the timer queue and the socket
    /// engine, and in place of the pool semaphore's own blocking; system code calls <see cref="Set"/> for its threads.
    /// </summary>
    public static class ThreadRoles
    {
        /// <summary>Values of the kernel's <c>ThreadRole</c>.</summary>
        public enum Role
        {
            App = 1,
            PoolWorker = 2,
            PoolGate = 3,
            PoolCompensation = 4,
            Timer = 5,
            SocketEngine = 6,
            Driver = 7,
            Service = 8,
        }

        /// <summary>Values of the kernel's <c>WaitKind</c> that a thread may announce for its next wait.</summary>
        public enum Wait
        {
            Sleep = 3,
            Io = 4,
        }

        [DllImport("osnet", EntryPoint = "OsNetApps_SetThreadRole")]
        private static extern void SetThreadRole(int role);

        [DllImport("osnet", EntryPoint = "OsNetApps_ExpectWait")]
        private static extern void ExpectWait(int kind);

        /// <summary>Tells the kernel what the calling thread is for.</summary>
        public static void Set(Role role) => SetThreadRole((int)role);

        /// <summary>The calling thread's next wait is of <paramref name="kind"/> (diagnostics; the kernel classifies its own waits).</summary>
        public static void Expect(Wait kind) => ExpectWait((int)kind);

        public static void MarkPoolWorker() => SetThreadRole((int)Role.PoolWorker);

        public static void MarkPoolGate() => SetThreadRole((int)Role.PoolGate);

        public static void MarkTimer() => SetThreadRole((int)Role.Timer);

        public static void MarkSocketEngine() => SetThreadRole((int)Role.SocketEngine);

        public static void ExpectSleep() => ExpectWait((int)Wait.Sleep);

        [DllImport("osnet", EntryPoint = "OsNetApps_PoolPark")]
        private static extern int Park(int timeoutMilliseconds);

        [DllImport("osnet", EntryPoint = "OsNetApps_PoolUnpark")]
        private static extern void Unpark();

        /// <summary>The engine's body for the pool semaphore's <c>Block(timeout)</c>: parks the idle worker in the kernel.</summary>
        public static bool PoolPark(int timeoutMilliseconds) => Park(timeoutMilliseconds) != 0;

        /// <summary>The engine's body for the pool semaphore's <c>WakeOne()</c>.</summary>
        public static void PoolUnpark() => Unpark();
    }
}

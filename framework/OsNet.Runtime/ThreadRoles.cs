using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace OsNet.Runtime
{
    /// <summary>
    /// What a thread is for, told to the kernel scheduler (Scheduling-Plan.md S2), the pool's idle parking in the kernel,
    /// and the pool's side of kernel-aware blocking compensation (S3). The engine calls these first thing in the thread procedures of the pool, the timer queue and the socket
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

        [DllImport("osnet", EntryPoint = "OsNetApps_PoolBlockedWait")]
        private static extern int PoolBlockedWait(int reported);

        private static int s_compensating;

        /// <summary>Tells the kernel what the calling thread is for.</summary>
        public static void Set(Role role) => SetThreadRole((int)role);

        /// <summary>The calling thread's next wait is of <paramref name="kind"/> (diagnostics; the kernel classifies its own waits).</summary>
        public static void Expect(Wait kind) => ExpectWait((int)kind);

        public static void MarkPoolWorker()
        {
            SetThreadRole((int)Role.PoolWorker);
            if (Interlocked.Exchange(ref s_compensating, 1) == 0)
            {
                var thread = new Thread(Compensate) { IsBackground = true, Name = ".NET TP Compensation" };
                MarkPoolThread(thread);
                thread.UnsafeStart();
            }
        }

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

        /// <summary>
        /// Reports pool workers blocked in the kernel to the pool, as <c>Task.Wait</c> reports its own blocking upstream:
        /// the kernel counts every worker blocked other than parked idle, and this thread passes each change on, so the
        /// pool releases or creates a worker at once instead of after its starvation check.
        /// </summary>
        /// <remarks>
        /// The notification takes the pool's locks, which a blocking worker may hold or wait behind; this thread, marked a
        /// pool thread so the pool accepts the reports, holds nothing when it reports.
        /// </remarks>
        private static void Compensate()
        {
            SetThreadRole((int)Role.PoolCompensation);
            int reported = 0;
            while (true)
            {
                int blocked = PoolBlockedWait(reported);
                for (; reported < blocked; reported++)
                    NotifyBlocked();
                for (; reported > blocked; reported--)
                    NotifyUnblocked();
            }
        }

        /// <summary>The engine gives it the body <c>PortableThreadPool.ThreadPoolInstance.NotifyThreadBlocked()</c>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool NotifyBlocked() => false;

        /// <summary>The engine gives it the body <c>PortableThreadPool.ThreadPoolInstance.NotifyThreadUnblocked()</c>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void NotifyUnblocked()
        {
        }

        /// <summary>The engine gives it the body <c>thread.IsThreadPoolThread = true</c> (an internal setter).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MarkPoolThread(Thread thread)
        {
        }
    }
}

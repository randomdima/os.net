using System.Threading;

namespace OsNet.Drivers.Hardware
{
    /// <summary>
    /// Makes a lock's wait event before it is needed. A lock makes it on its first contended wait (an
    /// <c>AutoResetEvent</c> with its <c>WaitableObject</c> and <c>SafeWaitHandle</c>, 120 B) on whichever thread waits,
    /// so a lock that an app's thread and a driver's thread both take at a high rate would count it once inside an
    /// allocation-free measurement on the app's thread (Tech-Debt T21's pattern).
    /// </summary>
    /// <remarks>Another thread tries the lock for a millisecond while the caller holds it; a few milliseconds, once per lock.</remarks>
    public static class LockWaitEvents
    {
        public static void Prepare(Lock gate)
        {
            lock (gate)
                Contend(() =>
                {
                    if (gate.TryEnter(1))
                        gate.Exit();
                });
        }

        /// <summary>The same for a monitor (<c>lock</c> on an object).</summary>
        public static void Prepare(object gate)
        {
            lock (gate)
                Contend(() =>
                {
                    if (Monitor.TryEnter(gate, 1))
                        Monitor.Exit(gate);
                });
        }

        private static void Contend(ThreadStart attempt)
        {
            var contender = new Thread(attempt) { IsBackground = true, Name = "lock wait event" };
            contender.Start();
            contender.Join();
        }
    }
}

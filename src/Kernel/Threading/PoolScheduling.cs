namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// The kernel's side of the app world's thread pool (Scheduling-Plan.md S2–S4): thread roles, idle workers parked
    /// here instead of on futexes, and the count of workers blocked in anything else, which the pool learns through
    /// <c>OsNet.Runtime.ThreadRoles</c>' compensation thread (the engine wires both in: <c>Execution.SchedulingRedirects</c>).
    /// </summary>
    internal static unsafe class PoolScheduling
    {
#pragma warning disable CS0649 // accessed through `fixed`
        private static SpinLock s_parkLock;
        private static SpinLock s_compensatorsLock;
#pragma warning restore CS0649
        private static WaitQueue s_parked;
        /// <summary>Releases that found no parked worker; the next to park takes one instead of waiting.</summary>
        private static int s_wakeTokens;

        private static WaitQueue s_compensators;
        private static int s_blockedWorkers;
        private static int s_reportedBlocked;

        /// <summary>Pool workers now blocked other than idle.</summary>
        public static int BlockedWorkers => System.Threading.Volatile.Read(ref s_blockedWorkers);

        /// <summary>OsNetApps_SetThreadRole: what the calling thread is for.</summary>
        public static void SetRole(int role)
        {
            if ((uint)role > (uint)ThreadRole.Service)
                return;
            Scheduler.Current->Role = (ThreadRole)role;
        }

        /// <summary>OsNetApps_ExpectWait: the calling thread's next user-level wait is a sleep or an I/O wait.</summary>
        public static void ExpectWait(int kind)
        {
            if (kind == (int)WaitKind.Sleep || kind == (int)WaitKind.Io)
                Scheduler.Current->ExpectedWait = (WaitKind)kind;
        }

        /// <summary>
        /// OsNetApps_PoolPark: <c>LowLevelLifoSemaphore.Block</c> for the pool's worker semaphore. Waits, last in first out,
        /// for <see cref="Unpark"/>.
        /// </summary>
        /// <returns>1 when released; 0 when <paramref name="timeoutMilliseconds"/> (-1: none) passed first.</returns>
        /// <remarks>
        /// A release that found nobody parked is kept, and a worker that timed out takes one if any is left, as upstream's
        /// timed-out waiter waits on when a release already chose it: each release reaches exactly one worker.
        /// </remarks>
        public static int Park(int timeoutMilliseconds)
        {
            ulong flags = ParkLock->Acquire();
            bool released = true;
            if (s_wakeTokens > 0)
                s_wakeTokens--;
            else if (timeoutMilliseconds < 0)
                Scheduler.Block(Parked, ParkLock, WaitKind.IdlePark, lastInFirstOut: true);
            else if (!Scheduler.BlockWithTimeout(Parked, ParkLock, (ulong)timeoutMilliseconds, WaitKind.IdlePark, lastInFirstOut: true))
            {
                released = s_wakeTokens > 0;
                if (released)
                    s_wakeTokens--;
            }
            ParkLock->Release(flags);
            return released ? 1 : 0;
        }

        /// <summary>
        /// OsNetApps_PoolUnpark: <c>LowLevelLifoSemaphore.WakeOne</c>. Releases the most recently parked worker whose last
        /// CPU idles, so it starts there at once with a warm cache; else the most recently parked one (S4).
        /// </summary>
        public static void Unpark()
        {
            ulong flags = ParkLock->Acquire();
            bool released = false;
            for (ThreadControlBlock* worker = s_parked.Head; worker != null && !released; )
            {
                ThreadControlBlock* next = worker->Next;
                if (Scheduler.IsIdle(worker->Cpu))
                {
                    s_parked.Remove(worker);
                    released = Scheduler.TryWake(worker);
                }
                worker = next;
            }
            if (!released && !Scheduler.WakeOne(Parked))
                s_wakeTokens++;
            ParkLock->Release(flags);
        }

        private static SpinLock* ParkLock
        {
            get { fixed (SpinLock* l = &s_parkLock) return l; }
        }

        private static SpinLock* CompensatorsLock
        {
            get { fixed (SpinLock* l = &s_compensatorsLock) return l; }
        }

        private static WaitQueue* Parked
        {
            get { fixed (WaitQueue* queue = &s_parked) return queue; }
        }

        private static WaitQueue* Compensators
        {
            get { fixed (WaitQueue* queue = &s_compensators) return queue; }
        }

        /// <summary>From the scheduler, interrupts off: a pool worker starts a wait other than an idle park.</summary>
        internal static void OnWorkerBlocked(ThreadControlBlock* worker)
        {
            worker->CountedBlocked = true;
            Changed(+1);
        }

        /// <summary>From the scheduler, interrupts off: that wait ended.</summary>
        internal static void OnWorkerUnblocked(ThreadControlBlock* worker)
        {
            worker->CountedBlocked = false;
            Changed(-1);
        }

        private static void Changed(int delta)
        {
            CompensatorsLock->AcquireWithInterruptsOff();
            s_blockedWorkers += delta;
            if (s_blockedWorkers != s_reportedBlocked)
                Scheduler.WakeAll(Compensators);
            CompensatorsLock->ReleaseKeepingInterruptsOff();
        }

        /// <summary>
        /// OsNetApps_PoolBlockedWait: the pool has been told of <paramref name="reported"/> blocked workers; waits until the
        /// number differs and returns it.
        /// </summary>
        public static int BlockedWait(int reported)
        {
            ulong flags = CompensatorsLock->Acquire();
            s_reportedBlocked = reported;
            while (s_blockedWorkers == reported)
                Scheduler.Block(Compensators, CompensatorsLock, WaitKind.IdlePark);
            int blocked = s_blockedWorkers;
            CompensatorsLock->Release(flags);
            return blocked;
        }
    }
}

using System.Runtime.InteropServices;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// One type universe's thread pool as the kernel sees it: its parked idle workers and the count of its workers blocked
    /// in anything else. Each universe runs a pool of its own CoreLib (OS-Plan.md §3.11), so neither may release, or be
    /// compensated for, the other's workers. Zeroed native memory is an empty domain.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PoolDomain
    {
        public SpinLock ParkLock;
        public SpinLock CompensatorsLock;
        public WaitQueue Parked;
        /// <summary>Releases that found no parked worker; the next to park takes one instead of waiting.</summary>
        public int WakeTokens;
        public WaitQueue Compensators;
        public int BlockedWorkers;
        public int ReportedBlocked;
    }

    /// <summary>
    /// The kernel's side of the app world's thread pools (Scheduling-Plan.md S2–S4): thread roles, idle workers parked
    /// here instead of on futexes, and the count of workers blocked in anything else, which a pool learns through
    /// <c>OsNet.Runtime.ThreadRoles</c>' compensation thread (the engine wires both in: <c>Execution.SchedulingRedirects</c>).
    /// Every call works on the calling thread's <see cref="PoolDomain"/>: the trusted universe's, or its isolated universe's.
    /// </summary>
    internal static unsafe class PoolScheduling
    {
#pragma warning disable CS0649 // accessed through `fixed`
        private static PoolDomain s_trusted;
#pragma warning restore CS0649

        /// <summary>The trusted universe's pool workers now blocked other than idle.</summary>
        public static int BlockedWorkers => System.Threading.Volatile.Read(ref s_trusted.BlockedWorkers);

        private static PoolDomain* Trusted
        {
            get { fixed (PoolDomain* domain = &s_trusted) return domain; }
        }

        private static PoolDomain* DomainOf(ThreadControlBlock* thread) => thread->Pool != null ? thread->Pool : Trusted;

        /// <summary>
        /// OsNetApps_SetThreadRole: what the calling thread is for. Any role but an app's makes it a shared thread, charged
        /// to its universe (the system's for the trusted one, whichever app created it: Scheduler.SetOwner).
        /// </summary>
        public static void SetRole(int role)
        {
            if ((uint)role > (uint)ThreadRole.Service)
                return;
            ThreadControlBlock* self = Scheduler.Current;
            self->Role = (ThreadRole)role;
            if (role != (int)ThreadRole.App)
                Scheduler.SetOwner(self->UniverseId);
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
            PoolDomain* pool = DomainOf(Scheduler.Current);
            ulong flags = pool->ParkLock.Acquire();
            bool released = true;
            if (pool->WakeTokens > 0)
                pool->WakeTokens--;
            else if (timeoutMilliseconds < 0)
                Scheduler.Block(&pool->Parked, &pool->ParkLock, WaitKind.IdlePark, lastInFirstOut: true);
            else if (!Scheduler.BlockWithTimeout(&pool->Parked, &pool->ParkLock, (ulong)timeoutMilliseconds, WaitKind.IdlePark, lastInFirstOut: true))
            {
                released = pool->WakeTokens > 0;
                if (released)
                    pool->WakeTokens--;
            }
            pool->ParkLock.Release(flags);
            return released ? 1 : 0;
        }

        /// <summary>
        /// OsNetApps_PoolUnpark: <c>LowLevelLifoSemaphore.WakeOne</c>. Releases the most recently parked worker whose last
        /// CPU idles, so it starts there at once with a warm cache; else the most recently parked one (S4).
        /// </summary>
        public static void Unpark()
        {
            PoolDomain* pool = DomainOf(Scheduler.Current);
            ulong flags = pool->ParkLock.Acquire();
            bool released = false;
            for (ThreadControlBlock* worker = pool->Parked.Head; worker != null && !released; )
            {
                ThreadControlBlock* next = worker->Next;
                if (Scheduler.IsIdle(worker->Cpu))
                {
                    pool->Parked.Remove(worker);
                    released = Scheduler.TryWake(worker);
                }
                worker = next;
            }
            if (!released && !Scheduler.WakeOne(&pool->Parked))
                pool->WakeTokens++;
            pool->ParkLock.Release(flags);
        }

        /// <summary>From the scheduler, interrupts off: a pool worker starts a wait other than an idle park.</summary>
        internal static void OnWorkerBlocked(ThreadControlBlock* worker)
        {
            worker->CountedBlocked = true;
            Changed(DomainOf(worker), +1);
        }

        /// <summary>From the scheduler, interrupts off: that wait ended.</summary>
        internal static void OnWorkerUnblocked(ThreadControlBlock* worker)
        {
            worker->CountedBlocked = false;
            Changed(DomainOf(worker), -1);
        }

        private static void Changed(PoolDomain* pool, int delta)
        {
            pool->CompensatorsLock.AcquireWithInterruptsOff();
            pool->BlockedWorkers += delta;
            if (pool->BlockedWorkers != pool->ReportedBlocked)
                Scheduler.WakeAll(&pool->Compensators);
            pool->CompensatorsLock.ReleaseKeepingInterruptsOff();
        }

        /// <summary>The trusted pool's parked workers and counts, read without locks for the NMI hang dump.</summary>
        internal static void DumpUnlocked()
        {
            Diagnostics.Log.Write("  pool: parked");
            int parked = 0;
            for (ThreadControlBlock* worker = s_trusted.Parked.Head; worker != null && parked < 256; worker = worker->Next, parked++)
            {
                Diagnostics.Log.Write(" ");
                Diagnostics.Log.WriteDecimal(worker->Id);
            }
            if (parked == 0)
                Diagnostics.Log.Write(" none");
            Diagnostics.Log.Write(", wake tokens ");
            Diagnostics.Log.WriteDecimal((ulong)s_trusted.WakeTokens);
            Diagnostics.Log.Write(", blocked workers ");
            Diagnostics.Log.WriteDecimal((ulong)s_trusted.BlockedWorkers);
            Diagnostics.Log.Write(" (reported ");
            Diagnostics.Log.WriteDecimal((ulong)s_trusted.ReportedBlocked);
            Diagnostics.Log.WriteLine(")");
        }

        /// <summary>
        /// OsNetApps_PoolBlockedWait: the pool has been told of <paramref name="reported"/> blocked workers; waits until the
        /// number differs and returns it.
        /// </summary>
        public static int BlockedWait(int reported)
        {
            PoolDomain* pool = DomainOf(Scheduler.Current);
            ulong flags = pool->CompensatorsLock.Acquire();
            pool->ReportedBlocked = reported;
            while (pool->BlockedWorkers == reported && Scheduler.Current->Doomed == 0)
                Scheduler.Block(&pool->Compensators, &pool->CompensatorsLock, WaitKind.IdlePark);
            int blocked = pool->BlockedWorkers;
            pool->CompensatorsLock.Release(flags);
            return blocked;
        }
    }
}

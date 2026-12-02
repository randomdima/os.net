using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Threads on every CPU QEMU gives (<c>dotnet build -t:Kernel -p:Smp=n</c>): spreading work, collecting while others allocate, and
    /// keeping vector state across preemption.
    /// </summary>
    internal static unsafe class SmpTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("smp.application_processors_online", &ApplicationProcessorsOnline);
            run.Run("smp.threads_spread_over_cpus", &ThreadsSpreadOverCpus);
            run.Run("smp.collect_while_others_allocate", &CollectWhileOthersAllocate);
            run.Run("smp.allocations_restart_cleanly", &AllocationsRestartCleanly);
            run.Run("smp.barriers_complete_cleanly", &BarriersCompleteCleanly);
            run.Run("smp.vector_state_survives_preemption", &VectorStateSurvivesPreemption);
            run.Run("smp.timed_waits_race_wakes", &TimedWaitsRaceWakes);
            run.Run("smp.stray_interrupts_at_start", &StrayInterruptsAtStart);
        }

        /// <summary>Every CPU QEMU was given started and reported in.</summary>
        private static void ApplicationProcessorsOnline()
        {
            Assert.Equal((ulong)Smp.CpuCount, (ulong)Smp.OnlineCount, "CPUs online");
        }

        /// <summary>
        /// With <c>irq.stray-test</c> (the test image's), every CPU took an interrupt on an unowned device vector as it first
        /// enabled interrupts, before any driver owned a line, and dropped it: no class constructor ran in interrupt context,
        /// which panicked an AP of the device (Remote-Diagnostics-Plan.md §9, A9).
        /// </summary>
        private static void StrayInterruptsAtStart()
        {
            if (!Smp.StrayTest)
                return;
            Assert.True(DeviceInterrupts.Stray >= Smp.OnlineCount, "a stray interrupt counted on every CPU (" + DeviceInterrupts.Stray.ToString() + " of " + Smp.OnlineCount.ToString() + ")");
        }

        private static int s_cpusSeen;

        /// <summary>Spins for about 100 ms, noting every CPU it runs on.</summary>
        private static void Spin(void* argument)
        {
            ulong end = Tsc.NanosecondsSinceBoot + 100_000_000;
            while (Tsc.NanosecondsSinceBoot < end)
            {
                InterruptGuard guard = InterruptGuard.Enter();
                int cpu = PerCpu.This->Index;
                guard.Exit();
                int bit = 1 << cpu;
                int seen;
                do
                    seen = Volatile.Read(ref s_cpusSeen);
                while ((seen & bit) == 0 && Interlocked.CompareExchange(ref s_cpusSeen, seen | bit, seen) != seen);
            }
        }

        private static void ThreadsSpreadOverCpus()
        {
            s_cpusSeen = 0;
            var threads = stackalloc ThreadControlBlock*[8];
            for (int i = 0; i < 8; i++)
                threads[i] = Scheduler.Create(&Spin, null, joinable: true);
            for (int i = 0; i < 8; i++)
                Scheduler.Join(threads[i]);
            Assert.True(System.Numerics.BitOperations.PopCount((uint)s_cpusSeen) >= (Smp.OnlineCount > 1 ? 2 : 1), "busy threads ran on more than one CPU");
        }

        private sealed class Node
        {
            public Node Next;
            public int Value;
            public byte[] Payload;
        }

        private static int s_corrupt;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BuildAndCheck(void* argument)
        {
            int seed = (int)(nint)argument;
            for (int round = 0; round < 30; round++)
            {
                Node head = null;
                for (int i = 0; i < 200; i++)
                    head = new Node { Next = head, Value = seed * 1000 + i, Payload = new byte[256] };
                int expected = 199;
                for (Node n = head; n != null; n = n.Next, expected--)
                {
                    if (n.Value != seed * 1000 + expected || n.Payload.Length != 256)
                        Interlocked.Increment(ref s_corrupt);
                }
            }
        }

        /// <summary>Four threads build and check linked lists while collections run (on whichever CPU triggers them).</summary>
        private static void CollectWhileOthersAllocate()
        {
            s_corrupt = 0;
            ulong before = (ulong)Runtime.GcEnvironment.CollectionCount(0);
            var threads = stackalloc ThreadControlBlock*[4];
            for (int i = 0; i < 4; i++)
                threads[i] = Scheduler.Create(&BuildAndCheck, (void*)(nint)(i + 1), joinable: true);
            for (int i = 0; i < 5; i++)
            {
                Runtime.GcEnvironment.Collect();
                Scheduler.Sleep(20);
            }
            for (int i = 0; i < 4; i++)
                Scheduler.Join(threads[i]);
            Assert.Equal(0, (ulong)s_corrupt, "list nodes intact across collections");
            Assert.True((ulong)Runtime.GcEnvironment.CollectionCount(0) >= before + 5, "collections ran");
        }

        private static int s_stopAllocating;

        /// <summary>Allocates objects, arrays and strings without pause, checking each batch after it is made.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AllocateAndCheck(void* argument)
        {
            int seed = (int)(nint)argument;
            var batch = new object[64];
            for (int round = 0; Volatile.Read(ref s_stopAllocating) == 0; round++)
            {
                for (int i = 0; i < batch.Length; i++)
                {
                    int key = seed * 1_000_000 + round * 64 + i;
                    if ((i & 3) == 0)
                        batch[i] = new Node { Value = key };
                    else if ((i & 3) == 1)
                    {
                        var numbers = new int[(i & 15) + 1];
                        numbers[0] = key;
                        batch[i] = numbers;
                    }
                    else if ((i & 3) == 2)
                        batch[i] = new string((char)('a' + (i & 15)), (i & 31) + 1);
                    else
                        batch[i] = new byte[(i & 63) + 1];
                }
                for (int i = 0; i < batch.Length; i++)
                {
                    int key = seed * 1_000_000 + round * 64 + i;
                    bool intact = (i & 3) switch
                    {
                        0 => batch[i] is Node node && node.Value == key && node.Next == null,
                        1 => batch[i] is int[] numbers && numbers.Length == (i & 15) + 1 && numbers[0] == key,
                        2 => batch[i] is string text && text.Length == (i & 31) + 1 && text[0] == (char)('a' + (i & 15)),
                        _ => batch[i] is byte[] bytes && bytes.Length == (i & 63) + 1 && bytes[0] == 0,
                    };
                    if (!intact)
                        Interlocked.Increment(ref s_corrupt);
                }
            }
        }

        /// <summary>
        /// More threads than CPUs allocate while collections stop them and the scheduler preempts them: fast paths cut off
        /// before their commit start again (1-boot/machine/boot/entry.S), and every object comes out whole.
        /// </summary>
        private static void AllocationsRestartCleanly()
        {
            s_corrupt = 0;
            s_stopAllocating = 0;
            ulong restartsBefore = Runtime.GcHeap.FastPathRestarts;
            int count = Smp.OnlineCount + 1;
            var threads = stackalloc ThreadControlBlock*[count];
            for (int i = 0; i < count; i++)
                threads[i] = Scheduler.Create(&AllocateAndCheck, (void*)(nint)(i + 1), joinable: true);
            ulong end = Tsc.NanosecondsSinceBoot + 2_000_000_000;
            for (int i = 0; Tsc.NanosecondsSinceBoot < end && Runtime.GcHeap.FastPathRestarts - restartsBefore < 200; i++)
            {
                Runtime.GcEnvironment.Collect(i % 16 == 0 ? 2 : 0);
                Scheduler.Sleep(1);
            }
            Volatile.Write(ref s_stopAllocating, 1);
            for (int i = 0; i < count; i++)
                Scheduler.Join(threads[i]);
            ulong restarts = Runtime.GcHeap.FastPathRestarts - restartsBefore;
            Diagnostics.Log.WriteLine("smp.allocations_restart_cleanly: " + restarts.ToString() + " fast-path restarts");
            Assert.Equal(0, (ulong)s_corrupt, "objects, arrays and strings intact");
            Assert.True(restarts > 0, "an interrupted fast path started again");
        }
    
        private static int s_stopStoring, s_lostStores;
        private static Node[][] s_oldSlots;

        /// <summary>Stores new nodes into an array that is already old, through the write barrier, and checks each one.</summary>
        private static void StoreAndCheck(void* argument)
        {
            int seed = (int)(nint)argument;
            Node[] slots = s_oldSlots[seed];
            for (int round = 0; Volatile.Read(ref s_stopStoring) == 0; round++)
            {
                for (int i = 0; i < slots.Length; i++)
                    slots[i] = new Node { Value = seed * 1_000_000 + round * 512 + i };
                for (int i = 0; i < slots.Length; i++)
                {
                    if (slots[i] is not { Next: null } node || node.Value != seed * 1_000_000 + round * 512 + i)
                        Interlocked.Increment(ref s_lostStores);
                }
            }
        }

        /// <summary>
        /// More threads than CPUs store young objects into old arrays while young and full collections stop them and the
        /// scheduler preempts them: a barrier interrupted after its store has its card marked by the interrupt entry
        /// (1-boot/machine/boot/entry.S, Tech-Debt C36), so no young collection misses a stored object.
        /// </summary>
        private static void BarriersCompleteCleanly()
        {
            s_lostStores = 0;
            s_stopStoring = 0;
            int count = Smp.OnlineCount + 1;
            s_oldSlots = new Node[count + 1][];
            for (int i = 1; i <= count; i++)
                s_oldSlots[i] = new Node[512];
            Runtime.GcEnvironment.Collect();
            Runtime.GcEnvironment.Collect();
            ulong completionsBefore = Runtime.GcHeap.BarrierCompletions;
            var threads = stackalloc ThreadControlBlock*[count];
            for (int i = 0; i < count; i++)
                threads[i] = Scheduler.Create(&StoreAndCheck, (void*)(nint)(i + 1), joinable: true);
            ulong end = Tsc.NanosecondsSinceBoot + 2_000_000_000;
            for (int i = 0; Tsc.NanosecondsSinceBoot < end && Runtime.GcHeap.BarrierCompletions - completionsBefore < 200; i++)
            {
                Runtime.GcEnvironment.Collect(i % 16 == 0 ? 2 : 0);
                Scheduler.Sleep(1);
            }
            Volatile.Write(ref s_stopStoring, 1);
            for (int i = 0; i < count; i++)
                Scheduler.Join(threads[i]);
            ulong completions = Runtime.GcHeap.BarrierCompletions - completionsBefore;
            s_oldSlots = null;
            Diagnostics.Log.WriteLine("smp.barriers_complete_cleanly: " + completions.ToString() + " interrupted barriers completed");
            Assert.Equal(0, (ulong)s_lostStores, "every stored node intact");
            // Under GC stress the threads spend their time in collections, and a run can end without an interrupt in a barrier.
            Assert.True(completions > 0 || Runtime.GcEnvironment.Stressed, "an interrupted barrier had its card marked");
        }

        private static int s_vectorHolds, s_vectorMoves, s_vectorCorrupt, s_stopHolding;

        private static int CurrentCpu()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            int cpu = PerCpu.This->Index;
            guard.Exit();
            return cpu;
        }

        /// <summary>
        /// Holds values of its own in every vector and opmask register for ~40 µs at a time, checking each hold; sleeps
        /// briefly every 16 holds, so CPUs go idle and take preempted holders queued on others.
        /// </summary>
        private static void HoldVectors(void* argument)
        {
            ulong seed = (ulong)(nint)argument << 32;
            uint width = ExtendedState.VectorBytes;
            int bytes = VectorRegisters.Bytes(width);
            byte* values = stackalloc byte[bytes];
            byte* observed = stackalloc byte[bytes];
            for (ulong round = 0; Volatile.Read(ref s_stopHolding) == 0; round++)
            {
                VectorRegisters.Fill(values, bytes, seed | round);
                int cpu = CurrentCpu();
                VectorRegisters.Hold(values, observed, width, 200_000);
                if (CurrentCpu() != cpu)
                    Interlocked.Increment(ref s_vectorMoves);
                int differences = VectorRegisters.CountDifferences(values, observed, bytes);
                if (differences != 0)
                    Interlocked.Add(ref s_vectorCorrupt, differences);
                Interlocked.Increment(ref s_vectorHolds);
                if ((round & 15) == 15)
                    Scheduler.Sleep(1);
            }
        }

        /// <summary>
        /// Runtime-Perf-Plan.md S3 (§5, §6): twice as many threads as CPUs, plus one, each keep distinct values in every
        /// register of the enabled vector state while the timer preempts them, collections stop every CPU with an IPI, and
        /// the scheduler moves them between CPUs; no word may change. A hold that ends on another CPU than it started on
        /// was interrupted, switched out and resumed there. Runs 1 s, longer (up to 3 s) until 20 holds have moved.
        /// </summary>
        private static void VectorStateSurvivesPreemption()
        {
            s_vectorHolds = s_vectorMoves = s_vectorCorrupt = s_stopHolding = 0;
            int count = 2 * Smp.OnlineCount + 1;
            var threads = stackalloc ThreadControlBlock*[count];
            ulong switchesBefore = Scheduler.ContextSwitches;
            int collectionsBefore = Runtime.GcEnvironment.CollectionCount(0);
            for (int i = 0; i < count; i++)
                threads[i] = Scheduler.Create(&HoldVectors, (void*)(nint)(i + 1), joinable: true);
            ulong start = Tsc.NanosecondsSinceBoot;
            for (int i = 0; Tsc.NanosecondsSinceBoot - start < 1_000_000_000
                || (Volatile.Read(ref s_vectorMoves) < 20 && Smp.OnlineCount > 1 && Tsc.NanosecondsSinceBoot - start < 3_000_000_000); i++)
            {
                Runtime.GcEnvironment.Collect(i % 16 == 0 ? 2 : 0);
                Scheduler.Sleep(5);
            }
            Volatile.Write(ref s_stopHolding, 1);
            for (int i = 0; i < count; i++)
                Scheduler.Join(threads[i]);
            Diagnostics.Log.WriteLine("smp.vector_state_survives_preemption: " + ExtendedState.VectorBytes.ToString() + "-byte registers, "
                + s_vectorHolds.ToString() + " holds on " + count.ToString() + " threads, " + s_vectorMoves.ToString() + " ended on another CPU, "
                + (Scheduler.ContextSwitches - switchesBefore).ToString() + " switches, "
                + (Runtime.GcEnvironment.CollectionCount(0) - collectionsBefore).ToString() + " collections");
            Assert.Equal(0, (ulong)s_vectorCorrupt, "vector and opmask words intact across every hold");
            Assert.True(s_vectorHolds > count, "every thread held its registers repeatedly");
            if (Smp.OnlineCount > 1)
                Assert.True(s_vectorMoves > 0, "a hold was interrupted on one CPU and resumed on another");
        }
        private const int MaxRacers = 64;
        private static KernelEvent[] s_raceEvents;
        private static int s_raceStop, s_raceExited, s_raceEarly;
        private static long s_raceWaits, s_raceTimeouts, s_raceSets;

        /// <summary>Waits 1 ms at a time on its own event until told to stop; a timeout must not come early.</summary>
        private static void WaitTimedRepeatedly(void* argument)
        {
            KernelEvent own = s_raceEvents[(int)(nint)argument];
            long waits = 0, timeouts = 0;
            while (Volatile.Read(ref s_raceStop) == 0)
            {
                ulong start = Tsc.NanosecondsSinceBoot;
                if (!own.Wait(1))
                {
                    timeouts++;
                    if (Tsc.NanosecondsSinceBoot - start < 1_000_000)
                        Interlocked.Increment(ref s_raceEarly);
                }
                waits++;
            }
            Interlocked.Add(ref s_raceWaits, waits);
            Interlocked.Add(ref s_raceTimeouts, timeouts);
            Interlocked.Increment(ref s_raceExited);
        }

        /// <summary>Sets random waiters' events 0–255 µs apart, so about as many waits end by a wake as by a timeout.</summary>
        private static void SetRandomEvents(void* argument)
        {
            uint state = (uint)(nint)argument * 2654435761u;
            int count = s_raceEvents.Length;
            long sets = 0;
            while (Volatile.Read(ref s_raceStop) == 0)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                s_raceEvents[(int)(state % (uint)count)].Set();
                sets++;
                Tsc.SpinMicroseconds(state >> 24);
            }
            Interlocked.Add(ref s_raceSets, sets);
        }

        /// <summary>Keeps a CPU busy for 300 µs at a time between 1 ms sleeps, so woken waiters go to whichever CPU idles.</summary>
        private static void SpinThenSleep(void* argument)
        {
            while (Volatile.Read(ref s_raceStop) == 0)
            {
                Tsc.SpinMicroseconds(300);
                Scheduler.Sleep(1);
            }
        }

        /// <summary>
        /// Tech-Debt T13/T20: four waiters per CPU wait 1 ms at a time on events that setters on other CPUs set at random,
        /// so wakes race timeouts on every CPU while spinners keep some CPUs busy and others idle. Every timed wait must end
        /// by its wake or its timeout, never early, and after the setters stop every waiter must time out and leave: a
        /// waiter still waiting has lost its timeout.
        /// </summary>
        private static void TimedWaitsRaceWakes()
        {
            int waiters = System.Math.Min(MaxRacers, 4 * Smp.OnlineCount);
            int setters = System.Math.Max(1, Smp.OnlineCount / 2);
            int spinners = System.Math.Max(1, Smp.OnlineCount / 2);
            s_raceEvents = new KernelEvent[waiters];
            for (int i = 0; i < waiters; i++)
                s_raceEvents[i] = new KernelEvent(autoReset: true);
            s_raceStop = s_raceExited = s_raceEarly = 0;
            s_raceWaits = s_raceTimeouts = s_raceSets = 0;
            int count = waiters + setters + spinners;
            var threads = stackalloc ThreadControlBlock*[count];
            for (int i = 0; i < waiters; i++)
                threads[i] = Scheduler.Create(&WaitTimedRepeatedly, (void*)(nint)i, joinable: true);
            for (int i = 0; i < setters; i++)
                threads[waiters + i] = Scheduler.Create(&SetRandomEvents, (void*)(nint)(i + 1), joinable: true);
            for (int i = 0; i < spinners; i++)
                threads[waiters + setters + i] = Scheduler.Create(&SpinThenSleep, null, joinable: true);
            Scheduler.Sleep(2000);
            Volatile.Write(ref s_raceStop, 1);
            for (int i = waiters; i < count; i++)
                Scheduler.Join(threads[i]);
            ulong giveUp = Tsc.NanosecondsSinceBoot + 2_000_000_000;
            while (Volatile.Read(ref s_raceExited) < waiters && Tsc.NanosecondsSinceBoot < giveUp)
                Scheduler.Sleep(10);
            int stuck = waiters - Volatile.Read(ref s_raceExited);
            if (stuck != 0)
                Diagnostics.ThreadDump.All();
            for (int round = 0; Volatile.Read(ref s_raceExited) < waiters && round < 1000; round++)
            {
                for (int i = 0; i < waiters; i++)
                    s_raceEvents[i].Set();
                Scheduler.Sleep(1);
            }
            for (int i = 0; i < waiters; i++)
                Scheduler.Join(threads[i]);
            Diagnostics.Log.WriteLine("smp.timed_waits_race_wakes: " + waiters.ToString() + " waiters, " + s_raceWaits.ToString() + " waits, "
                + s_raceTimeouts.ToString() + " timed out, " + s_raceSets.ToString() + " sets");
            Assert.Equal(0, (ulong)stuck, "waiters whose timeout never fired");
            Assert.Equal(0, (ulong)s_raceEarly, "timed waits that ended early");
            Assert.True(s_raceTimeouts > 0 && s_raceWaits > s_raceTimeouts, "waits both timed out and were woken");
        }
    }
}

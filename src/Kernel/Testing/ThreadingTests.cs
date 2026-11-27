using System;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Testing
{
    /// <summary>Kernel threads and the preemptive scheduler.</summary>
    internal static unsafe class ThreadingTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("threads.create_join", &CreateAndJoin);
            run.Run("threads.cooperative_yield", &YieldInterleavesThreads);
            run.Run("threads.preemption", &TimerPreemptsBusyThread);
            run.Run("threads.sleep", &SleepWaitsRequestedTime);
            run.Run("threads.event", &EventWakesWaiter);
            run.Run("threads.exceptions_per_thread", &ExceptionsStayOnTheirThread);
            run.Run("threads.churn_releases_memory", &ManyShortThreadsReleaseMemory);
            run.Run("threads.stack_grows_on_demand", &StackGrowsOnDemand);
            run.Run("threads.blocked_thread_cost", &BlockedThreadCost);
        }

        private static int s_counter;
        private static volatile int s_flag;

        private static void Increment(void* argument)
        {
            int times = (int)(nint)argument;
            for (int i = 0; i < times; i++)
                System.Threading.Interlocked.Increment(ref s_counter);
        }

        private static void CreateAndJoin()
        {
            s_counter = 0;
            ThreadControlBlock* a = Scheduler.Create(&Increment, (void*)1000, joinable: true);
            ThreadControlBlock* b = Scheduler.Create(&Increment, (void*)2000, joinable: true);
            Scheduler.Join(a);
            Scheduler.Join(b);
            Assert.Equal(3000, (ulong)s_counter, "both threads ran to completion");
        }

        private static int s_turns;
        private static int s_lastWriter;
        private static int s_alternations;

        private static void TakeTurns(void* argument)
        {
            int me = (int)(nint)argument;
            for (int i = 0; i < 50; i++)
            {
                if (System.Threading.Interlocked.Exchange(ref s_lastWriter, me) != me)
                    System.Threading.Interlocked.Increment(ref s_alternations);
                System.Threading.Interlocked.Increment(ref s_turns);
                Scheduler.Yield();
            }
        }

        private static void YieldInterleavesThreads()
        {
            s_turns = 0;
            s_alternations = 0;
            s_lastWriter = 0;
            ThreadControlBlock* a = Scheduler.Create(&TakeTurns, (void*)1, joinable: true);
            ThreadControlBlock* b = Scheduler.Create(&TakeTurns, (void*)2, joinable: true);
            Scheduler.Join(a);
            Scheduler.Join(b);
            Assert.Equal(100, (ulong)s_turns, "all turns taken");
            // With several CPUs both threads run at once, and Yield returns at once when nothing else is ready.
            if (Arch.X64.Smp.OnlineCount == 1)
                Assert.True(s_alternations > 50, "yield hands the CPU to the other thread");
        }

        private static void SpinUntilFlag(void* argument)
        {
            while (s_flag == 0)
                s_counter++;   // never yields, never blocks: only the timer can take the CPU away
        }

        private static void TimerPreemptsBusyThread()
        {
            s_flag = 0;
            s_counter = 0;
            ulong switchesBefore = Scheduler.ContextSwitches;
            ThreadControlBlock* spinner = Scheduler.Create(&SpinUntilFlag, null, joinable: true);

            // This thread spins too; it can only observe progress if the timer preempts both ways.
            ulong deadline = Tsc.Now + Tsc.Frequency;     // 1 s
            while (s_counter == 0 && Tsc.Now < deadline)
                Cpu.Pause();
            bool spinnerRan = s_counter != 0;
            s_flag = 1;
            Scheduler.Join(spinner);

            Assert.True(spinnerRan, "busy thread got the CPU without yielding");
            Assert.True(Scheduler.ContextSwitches > switchesBefore + 1, "context switches happened");
        }

        private static void SleepWaitsRequestedTime()
        {
            ulong start = Tsc.Now;
            Scheduler.Sleep(50);
            ulong elapsedMs = Tsc.TicksToNanoseconds(Tsc.Now - start) / 1_000_000;
            Assert.InRange(45, 250, elapsedMs, "Sleep(50) duration in ms");
        }

        private static KernelEvent s_event;
        private static int s_woken;

        private static void WaitForEvent(void* argument)
        {
            s_event.Wait();
            System.Threading.Interlocked.Increment(ref s_woken);          // the waiters may run on two CPUs at once
        }

        private static void EventWakesWaiter()
        {
            s_event = new KernelEvent(autoReset: false);
            s_woken = 0;
            ThreadControlBlock* a = Scheduler.Create(&WaitForEvent, null, joinable: true);
            ThreadControlBlock* b = Scheduler.Create(&WaitForEvent, null, joinable: true);
            Scheduler.Sleep(30);
            Assert.Equal(0, (ulong)s_woken, "waiters block until the event is set");
            s_event.Set();
            Scheduler.Join(a);
            Scheduler.Join(b);
            Assert.Equal(2, (ulong)s_woken, "manual-reset event released every waiter");
        }

        private sealed class ThreadTestException : Exception
        {
            public readonly int Owner;
            public ThreadTestException(int owner) { Owner = owner; }
        }

        private static int s_exceptionMismatches;
        private static int s_exceptionsCaught;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowAfterYield(int owner)
        {
            Scheduler.Yield();
            throw new ThreadTestException(owner);
        }

        private static void ThrowAndCatchRepeatedly(void* argument)
        {
            int me = (int)(nint)argument;
            for (int i = 0; i < 100; i++)
            {
                try
                {
                    ThrowAfterYield(me);
                }
                catch (ThreadTestException e)
                {
                    Scheduler.Yield();   // switch while this thread's exception is being handled
                    if (e.Owner != me)
                        System.Threading.Interlocked.Increment(ref s_exceptionMismatches);
                    System.Threading.Interlocked.Increment(ref s_exceptionsCaught);
                }
            }
        }

        private static void ExceptionsStayOnTheirThread()
        {
            s_exceptionMismatches = 0;
            s_exceptionsCaught = 0;
            ThreadControlBlock* a = Scheduler.Create(&ThrowAndCatchRepeatedly, (void*)1, joinable: true);
            ThreadControlBlock* b = Scheduler.Create(&ThrowAndCatchRepeatedly, (void*)2, joinable: true);
            Scheduler.Join(a);
            Scheduler.Join(b);
            Assert.Equal(200, (ulong)s_exceptionsCaught, "every exception caught");
            Assert.Equal(0, (ulong)s_exceptionMismatches, "each thread caught only its own exceptions");
        }

        private static void Nothing(void* argument) { }

        private static ulong s_deepSum;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static ulong Deep(int depth)
        {
            byte* frame = stackalloc byte[4000];
            frame[depth % 4000] = (byte)depth;
            return depth == 0 ? frame[0] : Deep(depth - 1) + frame[depth % 4000];
        }

        private static void UseDeepStack(void* argument) => s_deepSum = Deep(40);

        /// <summary>A thread's stack is committed as it grows, through the page-fault handler on its own IST stack (Scheduling-Plan.md S6).</summary>
        private static void StackGrowsOnDemand()
        {
            ulong committedBefore = KernelAddressSpace.StackBytesCommitted;
            s_deepSum = 0;
            ThreadControlBlock* thread = Scheduler.Create(&UseDeepStack, null, joinable: true);
            Scheduler.Join(thread);
            Assert.Equal(820, s_deepSum, "40 nested 4 KB frames ran");
            Assert.True(KernelAddressSpace.StackBytesCommitted < committedBefore + 64 * 1024, "the thread's grown stack was given back");
        }

        private const int BlockedThreads = 100;
        private static KernelEvent s_blockedRelease;

        private static void WaitForRelease(void* argument) => s_blockedRelease.Wait();

        /// <summary>A thread blocked on an event costs about 10 KiB of memory (Scheduling-Plan.md S6), not its whole stack.</summary>
        private static void BlockedThreadCost()
        {
            s_blockedRelease = new KernelEvent(autoReset: false);
            var threads = stackalloc ThreadControlBlock*[BlockedThreads];
            KernelAddressSpace.TrimStackPool();
            ulong before = PhysicalMemory.FreeBytes;
            for (int i = 0; i < BlockedThreads; i++)
                threads[i] = Scheduler.Create(&WaitForRelease, null, joinable: true);
            Scheduler.Sleep(50);
            ulong perThread = (before - PhysicalMemory.FreeBytes) / BlockedThreads;
            s_blockedRelease.Set();
            for (int i = 0; i < BlockedThreads; i++)
                Scheduler.Join(threads[i]);
            Assert.InRange(0, 16 * 1024, perThread, "bytes per blocked thread");
        }

        private static void ManyShortThreadsReleaseMemory()
        {
            ulong freeBefore = PhysicalMemory.FreeBytes;
            for (int i = 0; i < 100; i++)
            {
                ThreadControlBlock* thread = Scheduler.Create(&Nothing, null, joinable: true);
                Scheduler.Join(thread);
            }
            ulong freeAfter = PhysicalMemory.FreeBytes;
            // Page tables for the never-reused stack ranges may grow slightly; stacks themselves must come back.
            Assert.True(freeBefore - freeAfter < 64 * 1024, "100 created/joined threads leaked less than 64 KiB");
        }
    }
}

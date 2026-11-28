using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Testing
{
    /// <summary>Threads on every CPU QEMU gives (<c>make test SMP=n</c>): spreading work, and collecting while others allocate.</summary>
    internal static unsafe class SmpTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("smp.application_processors_online", &ApplicationProcessorsOnline);
            run.Run("smp.threads_spread_over_cpus", &ThreadsSpreadOverCpus);
            run.Run("smp.collect_while_others_allocate", &CollectWhileOthersAllocate);
            run.Run("smp.allocations_restart_cleanly", &AllocationsRestartCleanly);
        }

        /// <summary>Every CPU QEMU was given started and reported in.</summary>
        private static void ApplicationProcessorsOnline()
        {
            Assert.Equal((ulong)Smp.CpuCount, (ulong)Smp.OnlineCount, "CPUs online");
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
        /// before their commit start again (boot/entry.S), and every object comes out whole.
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
    }
}

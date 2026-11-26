using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Testing
{
    /// <summary>Threads on several CPUs (tools/qemu.sh runs -smp 4): spreading work, and collecting while others allocate.</summary>
    internal static unsafe class SmpTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("smp.application_processors_online", &ApplicationProcessorsOnline);
            run.Run("smp.threads_spread_over_cpus", &ThreadsSpreadOverCpus);
            run.Run("smp.collect_while_others_allocate", &CollectWhileOthersAllocate);
        }

        /// <summary>Every CPU QEMU was given started and reported in.</summary>
        private static void ApplicationProcessorsOnline()
        {
            Assert.Equal(4, (ulong)Smp.CpuCount, "CPUs reported by the firmware");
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
            Assert.True(System.Numerics.BitOperations.PopCount((uint)s_cpusSeen) >= 2, "busy threads ran on more than one CPU");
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
            ulong before = Runtime.GarbageCollector.Collections;
            var threads = stackalloc ThreadControlBlock*[4];
            for (int i = 0; i < 4; i++)
                threads[i] = Scheduler.Create(&BuildAndCheck, (void*)(nint)(i + 1), joinable: true);
            for (int i = 0; i < 5; i++)
            {
                Runtime.GarbageCollector.Collect();
                Scheduler.Sleep(20);
            }
            for (int i = 0; i < 4; i++)
                Scheduler.Join(threads[i]);
            Assert.Equal(0, (ulong)s_corrupt, "list nodes intact across collections");
            Assert.True(Runtime.GarbageCollector.Collections >= before + 5, "collections ran");
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps.SchedBench
{
    /// <summary>
    /// <c>schedbench alloc</c>: small objects allocated sequentially, then by every CPU at once.
    /// <c>schedbench blocking</c>: how long queued pool work waits while every pool worker is blocked.
    /// <c>schedbench pingpong</c>: two threads waking each other in turn, the cost of a wake-up and a switch.
    /// <see cref="StartParked"/> and <see cref="ReleaseParked"/> let the kernel count what a blocked thread costs.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0] : "";
            switch (mode)
            {
                case "alloc":
                    return Alloc(args.Length > 1 ? int.Parse(args[1]) : 48);
                case "blocking":
                    return Blocking() < (args.Length > 1 ? int.Parse(args[1]) : 3000) ? 0 : 1;
                case "primes":
                    return PrimesOnThreads(args.Length > 1 ? int.Parse(args[1]) : 6_000_000);
                case "pfor":
                    return PrimesParallelFor(args.Length > 1 ? int.Parse(args[1]) : 6_000_000);
                case "pingpong":
                    return PingPong(args.Length > 1 ? int.Parse(args[1]) : 20_000);
                default:
                    Console.WriteLine("usage: schedbench alloc [MiB] | blocking [BOUND-MS] | primes [LIMIT] | pfor [LIMIT] | pingpong [ROUNDS]");
                    return 2;
            }
        }

        private static bool IsPrime(int n)
        {
            if (n < 2)
                return false;
            for (int d = 2; d * d <= n; d++)
            {
                if (n % d == 0)
                    return false;
            }
            return true;
        }

        private static int CountRange(int start, int end)
        {
            int count = 0;
            for (int n = start; n < end; n++)
            {
                if (IsPrime(n))
                    count++;
            }
            return count;
        }

        /// <summary>
        /// 2-runtime/common/tests/apps/Primes' work on one plain thread per CPU taking 256 chunks in turn, without the pool or Parallel.For:
        /// what the kernel scheduler alone makes of it.
        /// </summary>
        public static int PrimesOnThreads(int limit)
        {
            const int Chunks = 256;
            CountRange(0, 1000);
            var watch = Stopwatch.StartNew();
            int sequential = CountRange(0, limit);
            long sequentialMs = watch.ElapsedMilliseconds;

            int next = 0;
            int parallel = 0;
            var threads = new Thread[Environment.ProcessorCount];
            watch.Restart();
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(() =>
                {
                    int chunk;
                    while ((chunk = Interlocked.Increment(ref next) - 1) < Chunks)
                        Interlocked.Add(ref parallel, CountRange((int)((long)limit * chunk / Chunks), (int)((long)limit * (chunk + 1) / Chunks)));
                });
                threads[i].Start();
            }
            foreach (Thread thread in threads)
                thread.Join();
            long parallelMs = watch.ElapsedMilliseconds;
            Console.WriteLine($"  sequential primes: {sequential:N0} in {sequentialMs} ms");
            Console.WriteLine($"  threads primes:    {parallel:N0} in {parallelMs} ms on {threads.Length} threads ({(double)sequentialMs / Math.Max(parallelMs, 1):F1}x)");
            return sequential == parallel ? 0 : 1;
        }

        /// <summary>
        /// Two threads hand a turn back and forth through a pair of events, five timed repetitions after a warm-up: each
        /// round trip is two wake-ups, each a switch on its CPU and, when the other thread's CPU idles, an IPI.
        /// </summary>
        public static int PingPong(int rounds)
        {
            var ping = new AutoResetEvent(false);
            var pong = new AutoResetEvent(false);
            int returned = 0;
            var partner = new Thread(() =>
            {
                for (int i = 0; i < 6 * rounds; i++)
                {
                    pong.WaitOne();
                    returned++;
                    ping.Set();
                }
            });
            partner.Start();
            var nanoseconds = new double[6];
            for (int repetition = 0; repetition < nanoseconds.Length; repetition++)
            {
                var watch = Stopwatch.StartNew();
                for (int i = 0; i < rounds; i++)
                {
                    pong.Set();
                    ping.WaitOne();
                }
                nanoseconds[repetition] = watch.Elapsed.TotalNanoseconds / rounds;
            }
            partner.Join();
            double[] timed = nanoseconds[1..];
            Array.Sort(timed);
            Console.WriteLine($"  pingpong: {rounds:N0} round trips, median {timed[2]:F0} ns [{timed[0]:F0} - {timed[4]:F0}] x5");
            return returned == 6 * rounds ? 0 : 1;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct CpuSample
        {
            public ulong Time;
            public ulong Kernel;
            public ulong User;
        }

        [System.Runtime.InteropServices.DllImport("libSystem.Native", EntryPoint = "SystemNative_GetCpuUtilization")]
        private static extern unsafe double GetCpuUtilization(CpuSample* previous);

        /// <summary>2-runtime/common/tests/apps/Primes' Parallel.For, with how busy the CPUs were meanwhile (the pool's own measure).</summary>
        public static unsafe int PrimesParallelFor(int limit)
        {
            const int Chunks = 64;
            Parallel.For(0, Chunks, chunk => CountRange(chunk * 10, chunk * 10 + 10));
            CpuSample sample = default;
            GetCpuUtilization(&sample);
            var watch = Stopwatch.StartNew();
            int parallel = 0;
            Parallel.For(0, Chunks, chunk =>
                Interlocked.Add(ref parallel, CountRange((int)((long)limit * chunk / Chunks), (int)((long)limit * (chunk + 1) / Chunks))));
            long parallelMs = watch.ElapsedMilliseconds;
            double busy = GetCpuUtilization(&sample);
            Console.WriteLine($"  Parallel.For primes: {parallel:N0} in {parallelMs} ms, CPUs {busy:F0}% busy, {ThreadPool.ThreadCount} pool threads");
            return 0;
        }

        private sealed class Node
        {
            public Node? Next;
            public int Value;
        }

        /// <summary>About <paramref name="megabytes"/> MiB in 32-byte nodes, kept in short lists that die young.</summary>
        private static long AllocateRange(int megabytes, int parts, int part)
        {
            long nodes = (long)megabytes * 1024 * 1024 / 32 / parts;
            long sum = 0;
            Node? head = null;
            for (long i = 0; i < nodes; i++)
            {
                head = new Node { Next = (i & 255) == 0 ? null : head, Value = (int)i + part };
                sum += head.Value;
            }
            return sum;
        }

        public static int Alloc(int megabytes)
        {
            const int Chunks = 64;
            Console.WriteLine($"schedbench: allocating {megabytes} MiB on {Environment.ProcessorCount} CPUs");
            AllocateRange(1, Chunks, 0);
            Parallel.For(0, Chunks, chunk => AllocateRange(1, Chunks * 16, chunk));

            int collections = GC.CollectionCount(0);
            TimeSpan paused = GC.GetTotalPauseDuration();
            var watch = Stopwatch.StartNew();
            long sequential = 0;
            for (int chunk = 0; chunk < Chunks; chunk++)
                sequential += AllocateRange(megabytes, Chunks, chunk);
            long sequentialMs = watch.ElapsedMilliseconds;
            int sequentialCollections = GC.CollectionCount(0) - collections;
            long sequentialPauseMs = (long)(GC.GetTotalPauseDuration() - paused).TotalMilliseconds;

            collections = GC.CollectionCount(0);
            paused = GC.GetTotalPauseDuration();
            watch.Restart();
            long parallel = 0;
            var threadsUsed = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
            Parallel.For(0, Chunks, chunk =>
            {
                threadsUsed[Environment.CurrentManagedThreadId] = true;
                Interlocked.Add(ref parallel, AllocateRange(megabytes, Chunks, chunk));
            });
            long parallelMs = watch.ElapsedMilliseconds;
            int parallelCollections = GC.CollectionCount(0) - collections;
            long parallelPauseMs = (long)(GC.GetTotalPauseDuration() - paused).TotalMilliseconds;

            Console.WriteLine($"  sequential alloc: {megabytes} MiB in {sequentialMs} ms ({sequentialCollections} collections, {sequentialPauseMs} ms)");
            Console.WriteLine($"  parallel alloc:   {megabytes} MiB in {parallelMs} ms ({parallelCollections} collections, {parallelPauseMs} ms) on {threadsUsed.Count} threads ({(double)sequentialMs / Math.Max(parallelMs, 1):F1}x; {(double)(sequentialMs - sequentialPauseMs) / Math.Max(parallelMs - parallelPauseMs, 1):F1}x outside collections)");
            return sequential == parallel ? 0 : 1;
        }

        private static readonly object s_gate = new object();
        private static int s_started;
        private static int s_blockers;
        private static volatile bool s_released;

        /// <summary>Blocks every pool worker (at least as many as CPUs) in each way, then times a queued probe item.</summary>
        /// <returns>The longest probe delay, in milliseconds.</returns>
        public static long Blocking()
        {
            long worst = 0;
            foreach (string kind in new[] { "lock", "monitor", "sleep", "io" })
            {
                for (int round = 0; round < 2; round++)
                {
                    long delay = BlockedProbeDelay(kind);
                    if (round == 1)
                    {
                        Console.WriteLine($"schedbench: {s_blockers} workers blocked in {kind}: queued work started after {delay} ms");
                        worst = Math.Max(worst, delay);
                    }
                }
            }
            return worst;
        }

        private static long BlockedProbeDelay(string kind)
        {
            int workers = Math.Max(Environment.ProcessorCount, ThreadPool.ThreadCount);
            s_started = 0;
            s_released = false;
            s_blockers = workers;
            var finished = new CountdownEvent(workers);
            var sockets = new List<Socket>();
            bool holdsGate = false;
            if (kind == "lock")
            {
                Monitor.Enter(s_gate);
                holdsGate = true;
            }
            if (kind == "io")
            {
                for (int i = 0; i < workers; i++)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 5000 };
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    sockets.Add(socket);
                }
            }

            for (int i = 0; i < workers; i++)
            {
                int index = i;
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    Interlocked.Increment(ref s_started);
                    Block(kind, kind == "io" ? sockets[index] : null);
                    finished.Signal();
                }, null);
            }

            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref s_started) < workers && watch.ElapsedMilliseconds < 3000)
                Thread.Sleep(1);
            Thread.Sleep(20);                               // let the last ones reach their wait

            var probeRan = new ManualResetEventSlim();
            watch.Restart();
            long delay = -1;
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                delay = watch.ElapsedMilliseconds;
                probeRan.Set();
            }, null);
            if (!probeRan.Wait(3000))
                delay = 3000;

            s_released = true;
            if (holdsGate)
                Monitor.Exit(s_gate);
            if (kind == "monitor")
            {
                lock (s_gate)
                    Monitor.PulseAll(s_gate);
            }
            if (kind == "io")
            {
                using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                foreach (Socket socket in sockets)
                    sender.SendTo(new byte[] { 1 }, socket.LocalEndPoint!);
            }
            finished.Wait(10000);
            foreach (Socket socket in sockets)
                socket.Dispose();
            return delay;
        }

        private static void Block(string kind, Socket? socket)
        {
            switch (kind)
            {
                case "lock":
                    lock (s_gate)
                    {
                    }
                    break;
                case "monitor":
                    lock (s_gate)
                    {
                        while (!s_released)
                            Monitor.Wait(s_gate, 5000);
                    }
                    break;
                case "sleep":
                    while (!s_released)
                        Thread.Sleep(200);
                    break;
                case "io":
                    try
                    {
                        socket!.Receive(new byte[16]);
                    }
                    catch (SocketException)
                    {
                    }
                    break;
            }
        }

        private static readonly ManualResetEventSlim s_park = new ManualResetEventSlim();
        private static Thread[]? s_parked;
        private static int s_parkedCount;

        /// <summary>Starts <paramref name="count"/> threads that block until <see cref="ReleaseParked"/>; returns once all wait.</summary>
        public static int StartParked(int count)
        {
            s_park.Reset();
            s_parkedCount = 0;
            s_parked = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                s_parked[i] = new Thread(() =>
                {
                    Interlocked.Increment(ref s_parkedCount);
                    s_park.Wait();
                });
                s_parked[i].Start();
            }
            while (Volatile.Read(ref s_parkedCount) < count)
                Thread.Sleep(5);
            Thread.Sleep(50);
            return count;
        }

        public static int ReleaseParked()
        {
            s_park.Set();
            foreach (Thread thread in s_parked!)
                thread.Join();
            int count = s_parked.Length;
            s_parked = null;
            return count;
        }
    }
}

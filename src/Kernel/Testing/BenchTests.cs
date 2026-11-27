using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Execution;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Scheduling measurements (OS-Plan.md P4), run only when selected (<c>make test TESTS=bench SMP=8</c>): their
    /// numbers go to the log; they fail only when the work itself does.
    /// </summary>
    internal static unsafe class BenchTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("bench.primes", &Primes);
            run.Run("bench.alloc", &Alloc);
            run.Run("bench.blocking", &Blocking);
            run.Run("bench.blocked_thread_bytes", &BlockedThreadBytes);
            run.Run("bench.memory", &MemoryPrimitives);
        }

        private const int Repeats = 3;

        private static void Primes()
        {
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("primes", new[] { "6000000" }), "primes.dll exit code");
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "primes", "6000000" }), "schedbench primes exit code");
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "pfor", "6000000" }), "schedbench pfor exit code");
        }

        private static void Alloc()
        {
            Runtime.GcStatistics.Reset();
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "alloc", "48" }), "schedbench alloc exit code");
            Runtime.GcStatistics.LogReport("bench.alloc: ");
        }

        private static void Blocking() =>
            Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "blocking" }), "schedbench blocking: queued work ran");

        private const int ParkedThreads = 200;

        private static KernelEvent s_release;

        private static void WaitForRelease(void* argument) => s_release.Wait();

        /// <summary>Physical memory per blocked thread: kernel threads on an event, then app threads in a managed wait.</summary>
        private static void BlockedThreadBytes()
        {
            s_release = new KernelEvent(autoReset: false);
            var threads = new ThreadControlBlock*[ParkedThreads];
            KernelAddressSpace.TrimStackPool();
            ulong before = PhysicalMemory.FreeBytes;
            for (int i = 0; i < ParkedThreads; i++)
                threads[i] = Scheduler.Create(&WaitForRelease, null, joinable: true);
            Scheduler.Sleep(100);
            ulong kernelBytes = before - PhysicalMemory.FreeBytes;
            s_release.Set();
            for (int i = 0; i < ParkedThreads; i++)
                Scheduler.Join(threads[i]);
            Report("kernel thread blocked on an event", kernelBytes, 0);

            var start = (delegate*<int, int>)ExecutionEngine.Compile("schedbench", "OsNet.Apps.SchedBench", "Program", "StartParked");
            var release = (delegate*<int>)ExecutionEngine.Compile("schedbench", "OsNet.Apps.SchedBench", "Program", "ReleaseParked");
            start(4);                                       // compiles the thread start path before measuring
            release();
            Runtime.GcEnvironment.Collect();
            KernelAddressSpace.TrimStackPool();
            before = PhysicalMemory.FreeBytes;
            ulong heapBefore = Runtime.GcEnvironment.BytesInUse;
            Assert.Equal(ParkedThreads, (ulong)start(ParkedThreads), "app threads parked");
            ulong appBytes = before - PhysicalMemory.FreeBytes;
            ulong heapBytes = Runtime.GcEnvironment.BytesInUse - heapBefore;
            Assert.Equal(ParkedThreads, (ulong)release(), "app threads released");
            Report("app thread blocked in ManualResetEventSlim.Wait", appBytes, heapBytes);
        }

        /// <summary>memset and memmove (the asm primitives behind heap zeroing and CoreLib's large copies) over 16 MiB.</summary>
        private static void MemoryPrimitives()
        {
            const ulong Bytes = 16 * 1024 * 1024;
            byte* a = (byte*)KernelAddressSpace.AllocateZeroed(Bytes);
            byte* b = (byte*)KernelAddressSpace.AllocateZeroed(Bytes);
            for (int round = 0; round < Repeats; round++)
            {
                ulong start = Time.Tsc.NanosecondsSinceBoot;
                Runtime.MemoryOps.Zero(a, (nuint)Bytes);
                ulong zeroed = Time.Tsc.NanosecondsSinceBoot;
                Runtime.MemoryOps.Move(b, a, (nuint)Bytes);
                ulong copied = Time.Tsc.NanosecondsSinceBoot;
                Runtime.MemoryOps.Move(a + 1, b + 3, (nuint)(Bytes - 3));
                ulong unaligned = Time.Tsc.NanosecondsSinceBoot;
                Log.Write("bench: memset ");
                Log.WriteDecimal(Bytes * 1000 / (zeroed - start));
                Log.Write(" MB/s, memmove ");
                Log.WriteDecimal(Bytes * 1000 / (copied - zeroed));
                Log.Write(" MB/s, unaligned memmove ");
                Log.WriteDecimal(Bytes * 1000 / (unaligned - copied));
                Log.WriteLine(" MB/s");
            }
            Assert.True(b[Bytes - 1] == 0 && a[0] == 0, "copies intact");
            KernelAddressSpace.FreeZeroed((ulong)a, Bytes);
            KernelAddressSpace.FreeZeroed((ulong)b, Bytes);
        }

        private static void Report(string what, ulong bytes, ulong heapBytes)
        {
            Log.Write("bench: ");
            Log.Write(what);
            Log.Write(": ");
            Log.WriteDecimal(bytes / ParkedThreads);
            Log.Write(" bytes each (of which GC heap commit ");
            Log.WriteDecimal(heapBytes / ParkedThreads);
            Log.WriteLine(")");
        }
    }
}

using OsNet.Kernel.Execution;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Unloading load contexts (OS-Plan.md P6): an app run and unloaded over and over gives back its code, types, statics
    /// and objects. Measured against a warm baseline (the first run compiles the shared framework code it uses, for good).
    /// </summary>
    internal static unsafe class UnloadTests
    {
        private const int Cycles = 20;
        /// <summary>Cycles before the measurement starts: the heaps grow to what a cycle needs, then stay.</summary>
        private const int WarmUp = 5;
        /// <summary>Long enough for idle pool workers to retire (20 s), taking stale stack words with them.</summary>
        private const ulong SettleMilliseconds = 45_000;

        public static void Register(ref TestRun run) => run.Run("ee.unload_reclaims", &UnloadReclaims);

        private struct Usage
        {
            public ulong Live, Native, Code, Types, Free, Heap;

            public static Usage Now()
            {
                GcEnvironment.Collect();
                return new Usage
                {
                    Live = GcEnvironment.BytesInUse,
                    Native = NativeHeap.UsedBytes,
                    Code = CodeHeap.InUseBytes,
                    Types = TypeHeap.CommittedBytes,
                    Free = PhysicalMemory.FreeBytes,
                    Heap = GcStatistics.LastHeapBytes,
                };
            }
        }

        /// <summary>
        /// Collects, letting finalizers run in between, until no churn context is left or <paramref name="milliseconds"/>
        /// pass; returns the milliseconds it took. Stacks are scanned conservatively: a stale word on an idle pool worker's
        /// stack keeps a context until the worker runs other work or retires.
        /// </summary>
        private static ulong WaitReclaimed(ulong milliseconds)
        {
            ulong start = Time.Tsc.NanosecondsSinceBoot;
            while (true)
            {
                GcEnvironment.Collect();
                Finalization.WaitForPending();
                for (int i = 0; i < 20 && ContextCollector.Remains("churn"); i++)
                    Threading.Scheduler.Sleep(5);
                ulong elapsed = (Time.Tsc.NanosecondsSinceBoot - start) / 1_000_000;
                if (!ContextCollector.Remains("churn") || elapsed >= milliseconds)
                    return elapsed;
                Threading.Scheduler.Sleep(100);
            }
        }

        /// <summary>
        /// Runs churn on a thread of its own, as the host's app manager runs apps: stale words on the test thread's stack
        /// would otherwise keep each context (the stack is scanned conservatively).
        /// </summary>
        private static int RunChurn()
        {
            Threading.ThreadControlBlock* thread = Threading.Scheduler.Create(&RunChurnOnThread, null, joinable: true, 1024 * 1024);
            Threading.Scheduler.Join(thread);
            return s_exitCode;
        }

        private static int s_exitCode;

        private static void RunChurnOnThread(void* argument) => s_exitCode = ExecutionEngine.Run("churn");

        private static void UnloadReclaims()
        {
            SystemHostTests.WaitSelfTests();
            for (int i = 0; i < WarmUp; i++)
                Assert.Equal(0, (ulong)RunChurn(), "churn.dll exit code (warm-up)");
            WaitReclaimed(SettleMilliseconds);
            Usage before = Usage.Now();
            ulong reclaimedBefore = ContextCollector.Reclaimed;
            int withinCycle = 0;
            for (int i = 0; i < Cycles; i++)
            {
                Assert.Equal(0, (ulong)RunChurn(), "churn.dll exit code");
                WaitReclaimed(500);
                withinCycle += !ContextCollector.Remains("churn") ? 1 : 0;
            }
            ulong settled = WaitReclaimed(SettleMilliseconds);
            Usage after = Usage.Now();
            Diagnostics.Log.WriteLine("    " + withinCycle.ToString() + " of " + Cycles.ToString() + " contexts reclaimed within 0.5 s of their app's end; the rest within "
                + settled.ToString() + " ms after the last");
            Report("GC heap live", before.Live, after.Live);
            Report("GC heap size", before.Heap, after.Heap);
            Report("native heap", before.Native, after.Native);
            Report("code heap", before.Code, after.Code);
            Report("type heap", before.Types, after.Types);
            Report("physical memory used", before.Free, after.Free, used: true);
            Assert.True(ContextCollector.Reclaimed - reclaimedBefore >= Cycles && !ContextCollector.Remains("churn"), "every churn context collected and reclaimed");
            Assert.True(after.Code <= before.Code + Cycles * 4096UL, "code heap: under 4 KiB per cycle (shared code tiering up)");
            Assert.True(after.Types <= before.Types, "type heap back to the warm baseline");
            // What stays per cycle: shared code tiering up as cycles call it, and (GC heap) the type system's records of the
            // app's types and methods, which its caches keep (Tech-Debt E23).
            Assert.True(after.Native <= before.Native + Cycles * 8192UL, "native heap: under 8 KiB per cycle");
            Assert.True(after.Live <= before.Live + Cycles * 160 * 1024UL, "GC heap: under 160 KiB per cycle");
        }

        /// <param name="used">The values are free bytes: report what was taken.</param>
        private static void Report(string what, ulong before, ulong after, bool used = false)
        {
            long delta = used ? (long)before - (long)after : (long)after - (long)before;
            Diagnostics.Log.WriteLine("    " + what + ": " + (before / 1024).ToString() + " -> " + (after / 1024).ToString() + " KiB, "
                + (delta / Cycles).ToString() + " B per cycle");
        }
    }
}

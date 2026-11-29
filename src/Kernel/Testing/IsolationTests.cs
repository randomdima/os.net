using OsNet.Kernel.Execution;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Isolated universes (OS-Plan.md §3.11, P9), without the host: a ramdisk app runs in a type universe of its own with
    /// its own CoreLib, and its teardown ends its threads and gives everything back, the universe's type-system objects
    /// included (Tech-Debt E23).
    /// </summary>
    internal static unsafe class IsolationTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("ee.isolated_hello", &IsolatedHello);
            run.Run("ee.isolated_threads_end", &IsolatedThreadsEnd);
            run.Run("ee.isolated_reclaims", &IsolatedReclaims);
            run.Run("ee.isolated_bcl", &IsolatedBcl);
        }

        /// <summary>
        /// 3-system/io/storage/tests/apps/Bcl's checks, reflection and System.Text.Json among them, in a universe of its own, twice: each run has a
        /// reflection stack of its own, so the second passes as the first (as a trusted rerun now does too).
        /// </summary>
        private static void IsolatedBcl()
        {
            SystemHostTests.Ensure();
            for (int run = 0; run < 2; run++)
            {
                Assert.Equal(0, (ulong)RunIsolated("bcl", out int id), "isolated bcl.dll failures");
                // A universe of 3,000 types and 18,000 methods takes a while to reclaim when the run is busy.
                Assert.True(WaitReclaimed(id, "bcl", 120_000), "bcl's universe reclaimed");
            }
        }

        /// <summary>Creates a universe for <paramref name="commandLine"/>'s app, runs it, tears it down; its exit code and id.</summary>
        public static int RunIsolated(string commandLine, out int id) => RunIsolated(commandLine, out id, out _);

        /// <param name="universe">The universe's type-system context, weakly: it must die once the universe is reclaimed.</param>
        public static int RunIsolated(string commandLine, out int id, out System.WeakReference universe)
        {
            universe = null;
            string app = commandLine.Split(' ')[0];
            fixed (char* name = app)
                id = Isolation.Create(name, app.Length);
            if (id < 0)
                return -1;
            universe = Watch(id);
            int exitCode;
            const string directory = "/apps/";
            fixed (char* command = commandLine)
            fixed (char* baseDirectory = directory)
                exitCode = Isolation.Run(id, command, commandLine.Length, baseDirectory, directory.Length);
            Isolation.Teardown(id);
            return exitCode;
        }

        /// <summary>Out of line, so no copy of the reference stays in the caller's frame for the conservative stack scan.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static System.WeakReference Watch(int id) => new System.WeakReference(Universes.Find(id));

        /// <summary>Collects until context <paramref name="id"/> is collected or <paramref name="milliseconds"/> pass (another of the same name may remain).</summary>
        private static bool WaitReclaimed(int id, string name, ulong milliseconds)
        {
            ulong start = Time.Tsc.NanosecondsSinceBoot;
            while (true)
            {
                GcEnvironment.Collect();
                Finalization.WaitForPending();
                for (int i = 0; i < 20 && LoadContext.Find(id) != null; i++)
                    Threading.Scheduler.Sleep(5);
                if (LoadContext.Find(id) == null)
                    return true;
                if ((Time.Tsc.NanosecondsSinceBoot - start) / 1_000_000 >= milliseconds)
                    return false;
                Threading.Scheduler.Sleep(100);
            }
        }

        /// <summary>
        /// hello in a universe of its own: its own CoreLib's String and Console, and the trusted one untouched. Logs what
        /// the universe holds once its app returned, against the same app's load context in the trusted universe.
        /// </summary>
        private static void IsolatedHello()
        {
            Assert.Equal(0, (ulong)ExecutionEngine.Run("hello"), "trusted hello (warm-up)");
            Footprint trusted = Footprint.Now();
            ulong started = Time.Tsc.NanosecondsSinceBoot;
            LoadContext context = LoadContext.Create("hello");
            Assert.Equal(0, (ulong)ExecutionEngine.RunIn(context, "hello", System.Array.Empty<string>()), "trusted hello");
            ulong trustedMs = (Time.Tsc.NanosecondsSinceBoot - started) / 1_000_000;
            Footprint.Now().Log("trusted hello's context", trusted, trustedMs);
            context.RequestUnload();

            int types = RuntimeTypes.Count;
            Footprint isolated = Footprint.Now();
            started = Time.Tsc.NanosecondsSinceBoot;
            int id;
            string app = "hello";
            fixed (char* name = app)
                id = Isolation.Create(name, app.Length);
            const string directory = "/apps/";
            int exitCode;
            fixed (char* command = app)
            fixed (char* baseDirectory = directory)
                exitCode = Isolation.Run(id, command, app.Length, baseDirectory, directory.Length);
            ulong isolatedMs = (Time.Tsc.NanosecondsSinceBoot - started) / 1_000_000;
            Footprint.Now().Log("isolated hello's universe", isolated, isolatedMs);
            Isolation.Teardown(id);
            Assert.Equal(0, (ulong)exitCode, "isolated hello exit code");
            Assert.True(RuntimeTypes.Count > types, "the universe built MethodTables of its own (its CoreLib's)");
            Assert.True(WaitReclaimed(id, "hello", 30_000), "the isolated universe was reclaimed");
            Assert.Equal(0, (ulong)ExecutionEngine.Run("hello"), "trusted hello still runs");
        }

        /// <summary>Memory in use, after a collection.</summary>
        private struct Footprint
        {
            public ulong Live, Native, Code, Types;

            public static Footprint Now()
            {
                GcEnvironment.Collect();
                return new Footprint { Live = GcEnvironment.BytesInUse, Native = NativeHeap.UsedBytes, Code = CodeHeap.InUseBytes, Types = TypeHeap.CommittedBytes };
            }

            public void Log(string what, Footprint before, ulong milliseconds)
                => Diagnostics.Log.WriteLine("    " + what + ": " + milliseconds.ToString() + " ms; GC heap +" + Kib(before.Live, Live) + ", native +"
                    + Kib(before.Native, Native) + ", code +" + Kib(before.Code, Code) + ", types +" + Kib(before.Types, Types) + " KiB");

            private static string Kib(ulong before, ulong after) => ((long)(after - before) / 1024).ToString();
        }

        /// <summary>
        /// tasks leaves its universe's pool workers, timer thread and finalizer thread waiting: the teardown ends them all,
        /// and the universe goes.
        /// </summary>
        private static void IsolatedThreadsEnd()
        {
            Assert.Equal(0, (ulong)RunIsolated("tasks", out int id), "isolated tasks exit code");
            Assert.True(WaitReclaimed(id, "tasks", 30_000), "the isolated universe was reclaimed, its threads ended");
        }

        private const int Cycles = 10;

        /// <summary>
        /// churn run isolated over and over: each universe gives back its code, types, statics and objects, and its type
        /// system's records too, which a trusted app's context leaves behind (E23).
        /// </summary>
        private static void IsolatedReclaims()
        {
            Assert.Equal(0, (ulong)RunIsolated("churn", out int first), "isolated churn exit code (warm-up)");
            Assert.True(WaitReclaimed(first, "churn", 30_000), "warm-up universe reclaimed");
            GcEnvironment.Collect();
            ulong live = GcEnvironment.BytesInUse, native = NativeHeap.UsedBytes, code = CodeHeap.InUseBytes, types = TypeHeap.CommittedBytes;
            ulong free = PhysicalMemory.FreeBytes;
            ulong started = Time.Tsc.NanosecondsSinceBoot;
            for (int i = 0; i < Cycles; i++)
            {
                Assert.Equal(0, (ulong)RunIsolated("churn", out int id), "isolated churn exit code");
                Assert.True(WaitReclaimed(id, "churn", 30_000), "universe reclaimed");
            }
            ulong perCycle = (Time.Tsc.NanosecondsSinceBoot - started) / 1_000_000 / Cycles;
            Assert.Equal(0, (ulong)RunIsolated("churn", out int last, out System.WeakReference lastUniverse), "isolated churn exit code (last)");
            Assert.True(WaitReclaimed(last, "churn", 30_000), "last universe reclaimed");
            // Another universe's run overwrites what a stale stack word or register of the last one's might still hold.
            Assert.Equal(0, (ulong)RunIsolated("hello", out int after), "isolated hello after churn");
            Assert.True(WaitReclaimed(after, "hello", 30_000), "hello's universe reclaimed");
            for (int i = 0; i < 100 && lastUniverse.IsAlive; i++)
            {
                GcEnvironment.Collect();
                Threading.Scheduler.Sleep(100);
            }
            Assert.False(lastUniverse.IsAlive, "the universe's type-system context was collected");
            GcEnvironment.Collect();
            Report("GC heap live", live, GcEnvironment.BytesInUse);
            Report("native heap", native, NativeHeap.UsedBytes);
            Report("code heap", code, CodeHeap.InUseBytes);
            Report("type heap", types, TypeHeap.CommittedBytes);
            Report("physical memory used", PhysicalMemory.FreeBytes, free);
            Diagnostics.Log.WriteLine("    " + perCycle.ToString() + " ms per isolated run, teardown and reclamation");
            Assert.True(GcEnvironment.BytesInUse <= live + Cycles * 64 * 1024UL, "GC heap: under 64 KiB per cycle (no type-system records kept)");
            Assert.True(TypeHeap.CommittedBytes <= types, "type heap back to the baseline");
            // The host adapters the isolated BCL calls are trusted code, tiering up over the first cycles.
            Assert.True(CodeHeap.InUseBytes <= code + Cycles * 8192UL, "code heap: under 8 KiB per cycle");
            Assert.True(NativeHeap.UsedBytes <= native + Cycles * 16384UL, "native heap: under 16 KiB per cycle");
            Assert.True(PhysicalMemory.FreeBytes + Cycles * 64 * 1024UL >= free, "physical memory: under 64 KiB per cycle");
        }

        private static void Report(string what, ulong before, ulong after)
        {
            long delta = (long)after - (long)before;
            Diagnostics.Log.WriteLine("    " + what + ": " + (before / 1024).ToString() + " -> " + (after / 1024).ToString() + " KiB, "
                + (delta / Cycles).ToString() + " B per cycle");
        }
    }
}

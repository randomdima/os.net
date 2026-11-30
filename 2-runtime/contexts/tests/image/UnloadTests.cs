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

        public static void Register(ref TestRun run)
        {
            run.Run("ee.caller_ignores_stale_words", &CallerIgnoresStaleWords);
            run.Run("ee.unload_many_kept_by_objects", &ManyKeptByObjects);
            run.Run("ee.unload_kept_by_statics_holder", &KeptByStaticsHolder);
            run.Run("ee.unload_reclaims", &UnloadReclaims);
        }

        /// <summary>
        /// A return address into an app's code that no live frame holds (as a pool worker keeps from an earlier work item)
        /// names no calling app (Tech-Debt C35): a scan of stack words found it.
        /// </summary>
        private static void CallerIgnoresStaleWords()
        {
            LoadContext context = LoadContext.Create("churn");
            try
            {
                Internal.TypeSystem.Ecma.EcmaModule module = context.Load("churn", throwIfNotFound: true);
                ulong main = (ulong)MethodEntryPoints.CompiledBody(module.EntryPoint);
                Assert.True(LoadContext.OfCode(main) == context, "churn's Main compiled into its context");
                ulong* stale = stackalloc ulong[1];
                stale[0] = main + 1;
                Assert.True(LoadContext.OfCallingCode() == null, "no calling app with a stale return address on the stack");
                Assert.Equal(main + 1, System.Threading.Volatile.Read(ref stale[0]), "the stale word stayed on the stack");
            }
            finally
            {
                context.RequestUnload();
            }
        }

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

        /// <summary>
        /// More contexts unload at once than a collection used to try (16): the first ones with nothing left, the last ones each
        /// with a live object of its own type. The first go; none of the last is collected while its object lives, though
        /// it was left out of the collection that took the first; each goes once its object does (Tech-Debt C34).
        /// </summary>
        private static void ManyKeptByObjects()
        {
            s_keptHandles = (void***)Memory.NativeHeap.AllocateZeroed(KeptContexts * (ulong)sizeof(void**));
            s_keptContexts = new LoadContext[KeptContexts];
            Threading.Scheduler.Join(Threading.Scheduler.Create(&LoadKept, null, joinable: true, 1024 * 1024));
            for (int round = 0; round < 3; round++)
            {
                GcEnvironment.Collect();
                Finalization.WaitForPending();
            }
            int collected = 0, collectedHolding = 0;
            for (int i = 0; i < KeptContexts; i++)
            {
                bool gone = s_keptContexts[i].State == LoadContextState.Collected;
                collected += gone ? 1 : 0;
                collectedHolding += gone && s_keptHandles[i] != null ? 1 : 0;
            }
            Assert.Equal(0, (ulong)collectedHolding, "contexts collected while an object of their types lives");
            Assert.True(collected >= KeptContexts - HoldingContexts, "the contexts with nothing left collected");
            for (int i = 0; i < KeptContexts; i++)
            {
                if (s_keptHandles[i] != null)
                    Runtime.RuntimeServices.FreeHandle(s_keptHandles[i]);
            }
            Memory.NativeHeap.Free(s_keptHandles);
            s_keptContexts = null;
            ulong start = Time.Tsc.NanosecondsSinceBoot;
            while (ContextCollector.Remains("kept") && Time.Tsc.NanosecondsSinceBoot - start < SettleMilliseconds * 1_000_000)
            {
                GcEnvironment.Collect();
                Finalization.WaitForPending();
                Threading.Scheduler.Sleep(100);
            }
            Assert.False(ContextCollector.Remains("kept"), "every context reclaimed once its object is gone");
        }

        private const int KeptContexts = 24, HoldingContexts = 8;
        private static LoadContext[] s_keptContexts;
        private static void*** s_keptHandles;

        /// <summary>On a thread of its own, whose stack goes with it: stale words there would keep the contexts.</summary>
        private static void LoadKept(void* argument)
        {
            for (int i = 0; i < KeptContexts; i++)
            {
                LoadContext context = s_keptContexts[i] = LoadContext.Create("kept");
                var program = (Internal.TypeSystem.MetadataType)context.Load("churn", throwIfNotFound: true).GetType("OsNet.Apps.Churn"u8, "Program"u8);
                MethodTable* square = RuntimeTypes.Get(program.GetNestedType("Square"u8));
                if (i >= KeptContexts - HoldingContexts)
                    s_keptHandles[i] = Runtime.RuntimeServices.AllocateHandle(GcEnvironment.Allocate(square, square->BaseSize, 0, 0));
                context.RequestUnload();
            }
        }

        /// <summary>
        /// A context's GC statics holder held from outside (as a stale stack word holds one), its fields still null: the
        /// context is not collected while it lives, since the holder's MethodTable is in the context's memory (Tech-Debt C34).
        /// </summary>
        private static void KeptByStaticsHolder()
        {
            Threading.Scheduler.Join(Threading.Scheduler.Create(&LoadHolder, null, joinable: true, 1024 * 1024));
            for (int round = 0; round < 3; round++)
            {
                GcEnvironment.Collect();
                Finalization.WaitForPending();
            }
            Assert.True(s_holderContext.State != LoadContextState.Collected, "context not collected while its statics holder lives");
            Runtime.RuntimeServices.FreeHandle(s_holderHandle);
            s_holderContext = null;
            ulong start = Time.Tsc.NanosecondsSinceBoot;
            while (ContextCollector.Remains("holder") && Time.Tsc.NanosecondsSinceBoot - start < SettleMilliseconds * 1_000_000)
            {
                GcEnvironment.Collect();
                Finalization.WaitForPending();
                Threading.Scheduler.Sleep(100);
            }
            Assert.False(ContextCollector.Remains("holder"), "context reclaimed once its holder is gone");
        }

        private static LoadContext s_holderContext;
        private static void** s_holderHandle;

        private static void LoadHolder(void* argument)
        {
            LoadContext context = s_holderContext = LoadContext.Create("holder");
            var program = (Internal.TypeSystem.MetadataType)context.Load("churn", throwIfNotFound: true).GetType("OsNet.Apps.Churn"u8, "Program"u8);
            Statics.GetReflectionView(program, out _, out _, out void* gcSlot);
            s_holderHandle = Runtime.RuntimeServices.AllocateHandle(*(void**)gcSlot);
            context.RequestUnload();
        }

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

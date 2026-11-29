using Internal.TypeSystem;
using OsNet.Kernel.Execution;
using OsNet.Kernel.Runtime;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Calls bound to final code (Tech-Debt E30): <c>Binding</c> (objects.dll's, shared; derived.dll's copy, in an app's
    /// own context) calls loop-free methods every way there is; they start at tier 0, tier up, and their precodes are
    /// rebound to the optimized code. Results must not change across
    /// the tiers, for delegates and function pointers taken before, nor after the shared context's tier-0 code is freed
    /// or an app context whose precodes were rebound is unloaded and its memory reused.
    /// </summary>
    internal static unsafe class BindingTests
    {
        private const int Rounds = 100;
        private const int Expected = 13 * Rounds * (Rounds - 1) / 2 + 39 * Rounds;
        private const int AllIdentityChecks = 31;
        private const string UnloadedName = "derived-binding";
        private const int UnloadCycles = 3;
        private const ulong ReclaimMilliseconds = 30_000;

        public static void Register(ref TestRun run)
        {
            run.Run("ee.binding_tier_up", &TierUp);
            run.Run("ee.binding_unload", &Unload);
        }

        private static MetadataType BindingType(ModuleDesc module, System.ReadOnlySpan<byte> nameSpace) => (MetadataType)module.GetType(nameSpace, "Binding"u8);

        /// <summary>The methods <c>Binding.Calls</c> reaches, all loop-free, so each starts at tier 0.</summary>
        private static MethodDesc[] Callees(MetadataType binding) => new[]
        {
            binding.GetMethod("Twice"u8, null),
            binding.GetMethod("Thrice"u8, null),
            binding.GetNestedType("Square"u8).GetMethod("Area"u8, null),
            binding.GetNestedType("Strip"u8).GetMethod("Area"u8, null),
            binding.GetNestedType("Doubler"u8).GetMethod("Step"u8, null),
            binding.GetNestedType("Offset"u8).GetMethod("Step"u8, null),
        };

        /// <summary>Calls, waits for every callee to tier up, calls again; returns the two sums and the methods not rebound.</summary>
        private static void CallAcrossTiers(MetadataType binding, out int first, out int second, out int identity, out bool optimized, out string unbound)
        {
            var calls = (delegate*<int, int>)MethodEntryPoints.EntryPoint(binding.GetMethod("Calls"u8, null));
            first = calls(Rounds);
            MethodDesc[] callees = Callees(binding);
            optimized = false;
            for (int i = 0; i < 300 && !optimized; i++)
            {
                optimized = true;
                foreach (MethodDesc callee in callees)
                    optimized &= MethodEntryPoints.IsOptimized(callee);
                if (!optimized)
                    Threading.Scheduler.Sleep(10);
            }
            unbound = "";
            foreach (MethodDesc method in callees)
            {
                if (!MethodEntryPoints.IsBound(method))
                    unbound += " " + method.ToString();
            }
            second = calls(Rounds);
            identity = ((delegate*<int>)MethodEntryPoints.EntryPoint(binding.GetMethod("Identity"u8, null)))();
        }

        /// <summary>
        /// In the shared context, whose replaced tier-0 code is freed once no stack holds it (OS-Plan.md D42): the calls
        /// after tier-up, and after collections that free it, reach only the optimized code.
        /// </summary>
        private static void TierUp()
        {
            MetadataType binding = BindingType(ExecutionEngine.Context.LoadModule("objects", throwIfNotFound: true), "OsNet.Apps.Objects"u8);
            CallAcrossTiers(binding, out int first, out int second, out int identity, out bool optimized, out string unbound);
            Assert.Equal((ulong)Expected, (ulong)first, "calls at tier 0");
            Assert.True(optimized, "every callee tiered up after " + Rounds.ToString() + " calls");
            Assert.True(unbound.Length == 0 || !MethodEntryPoints.BindingEnabled, "every precode rebound to its optimized code; not:" + unbound);
            Assert.Equal((ulong)Expected, (ulong)second, "the same calls once rebound");
            Assert.Equal(AllIdentityChecks, (ulong)identity, "delegates and a function pointer made at tier 0 equal ones made now (bits)");
            long freed = RetiredCode.FreedMethods;
            for (int i = 0; i < 3; i++)
            {
                GcEnvironment.Collect();
                Threading.Scheduler.Sleep(20);
            }
            var calls = (delegate*<int, int>)MethodEntryPoints.EntryPoint(binding.GetMethod("Calls"u8, null));
            Assert.Equal((ulong)Expected, (ulong)calls(Rounds), "the same calls after collections freed tier-0 code ("
                + (RetiredCode.FreedMethods - freed).ToString() + " methods freed)");
        }

        private struct Cycle
        {
            public int First, Second, Identity;
            public bool Optimized;
            public string Unbound;
        }

        private static readonly Cycle[] s_cycles = new Cycle[UnloadCycles];
        private static int s_cycle;

        /// <summary>
        /// An app context whose precodes were rebound to its own code is unloaded and reclaimed, its code and precode memory
        /// going back to the code heap; the next context's methods, at the same names, get fresh entry points and must
        /// compute the same.
        /// </summary>
        private static void Unload()
        {
            for (s_cycle = 0; s_cycle < UnloadCycles; s_cycle++)
            {
                // On a thread of its own: code addresses left on this thread's stack would keep the context.
                Threading.ThreadControlBlock* thread = Threading.Scheduler.Create(&BindAndUnload, null, joinable: true, 1024 * 1024);
                Threading.Scheduler.Join(thread);
                Cycle cycle = s_cycles[s_cycle];
                string which = " (context " + (s_cycle + 1).ToString() + ")";
                Assert.Equal((ulong)Expected, (ulong)cycle.First, "calls at tier 0" + which);
                Assert.True(cycle.Optimized, "every callee tiered up" + which);
                Assert.True(cycle.Unbound.Length == 0 || !MethodEntryPoints.BindingEnabled, "every precode rebound" + which + "; not:" + cycle.Unbound);
                Assert.Equal((ulong)Expected, (ulong)cycle.Second, "the same calls once rebound" + which);
                Assert.Equal(AllIdentityChecks, (ulong)cycle.Identity, "delegate and function pointer identity" + which);
                ulong waited = WaitReclaimed();
                Assert.True(!ContextCollector.Remains(UnloadedName), "context reclaimed after it unloaded" + which + ", waited "
                    + waited.ToString() + " ms");
            }
        }

        private static void BindAndUnload(void* argument)
        {
            LoadContext context = LoadContext.Create(UnloadedName);
            MetadataType binding = BindingType(context.Load("derived", throwIfNotFound: true), "OsNet.Apps.Derived"u8);
            ref Cycle cycle = ref s_cycles[s_cycle];
            CallAcrossTiers(binding, out cycle.First, out cycle.Second, out cycle.Identity, out cycle.Optimized, out cycle.Unbound);
            context.RequestUnload();
        }

        private static ulong WaitReclaimed()
        {
            ulong start = Time.Tsc.NanosecondsSinceBoot;
            while (true)
            {
                GcEnvironment.Collect();
                Finalization.WaitForPending();
                for (int i = 0; i < 20 && ContextCollector.Remains(UnloadedName); i++)
                    Threading.Scheduler.Sleep(5);
                ulong elapsed = (Time.Tsc.NanosecondsSinceBoot - start) / 1_000_000;
                if (!ContextCollector.Remains(UnloadedName) || elapsed >= ReclaimMilliseconds)
                    return elapsed;
                Threading.Scheduler.Sleep(100);
            }
        }
    }
}

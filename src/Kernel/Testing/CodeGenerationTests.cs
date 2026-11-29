using OsNet.Kernel.Execution;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// What the JIT is told about types to optimize with (Runtime-Perf-Plan.md S1): devirtualized calls reach the method
    /// dispatch would, per shape, and the default comparers it is told of are the ones CoreLib creates. Against
    /// <c>objects.dll</c>'s <c>Devirtualization</c> and <c>Comparers</c>, compiled optimized in the shared context.
    /// </summary>
    internal static unsafe class CodeGenerationTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("ee.devirt_sealed_class", &SealedClass);
            run.Run("ee.devirt_exact_type", &ExactType);
            run.Run("ee.devirt_final_method", &FinalMethod);
            run.Run("ee.devirt_covariant_return", &CovariantReturn);
            run.Run("ee.devirt_generic_virtual", &GenericVirtual);
            run.Run("ee.devirt_generic_classes", &GenericClasses);
            run.Run("ee.devirt_default_interface", &DefaultInterface);
            run.Run("ee.devirt_variance", &Variance);
            run.Run("ee.devirt_explicit_interface", &ExplicitInterface);
            run.Run("ee.devirt_reabstraction", &Reabstraction);
            run.Run("ee.devirt_value_types", &ValueTypes);
            run.Run("ee.devirt_later_subclass", &LaterSubclass);
            run.Run("ee.comparers_enum", &ComparersEnum);
            run.Run("ee.comparers_nullable", &ComparersNullable);
            run.Run("ee.comparers_string", &ComparersString);
            run.Run("ee.comparers_equatable", &ComparersEquatable);
            run.Run("ee.comparers_overridden_equals", &ComparersOverriddenEquals);
            run.Run("ee.vector_isa_matches_saved_state", &VectorIsaMatchesSavedState);
            run.Run("ee.vectorized_bcl_matches_scalar", &VectorizedBclMatchesScalar);
        }

        /// <summary>
        /// Runtime-Perf-Plan.md S3: JIT-compiled code reports, and so emits, exactly the vector widths whose state interrupt
        /// entry saves; Vector&lt;T&gt; stays 16 bytes at every level, as the type system lays it out.
        /// </summary>
        private static void VectorIsaMatchesSavedState()
        {
            Arch.X64.IsaLevel level = Arch.X64.ExtendedState.Level;
            int expected = 1 | 32
                | (level >= Arch.X64.IsaLevel.V3 ? 2 | 8 : 0)
                | (level >= Arch.X64.IsaLevel.V4 ? 4 | 16 : 0);
            Assert.Equal((ulong)expected, (ulong)Call("Vectors", "Widths", out _), "Vector128/256/512, AVX2, AVX-512F, Vector<T> at v" + ((int)level).ToString());
            Assert.Equal(0, (ulong)Call("Vectors", "ExplicitArithmetic", out _), "lanes of explicit 256- and 512-bit arithmetic wrong");
        }

        private static void VectorizedBclMatchesScalar() =>
            Assert.Equal(0, (ulong)Call("Vectors", "BclAgreesWithScalar", out _), "vectorised span, string and UTF-8 answers that differ from scalar loops");

        /// <summary>Compiles and calls <c>typeName.method</c> on this thread; <paramref name="devirtualized"/> counts the calls the JIT had resolved.</summary>
        /// <remarks>objects.dll is in no code cache (the training boot does not run it), so the method is compiled here.</remarks>
        private static int Call(string typeName, string method, out int devirtualized)
        {
            int before = JitHost.DevirtualizedOnThisThread;
            var code = (delegate*<int>)ExecutionEngine.Compile("objects", "OsNet.Apps.Objects", typeName, method);
            devirtualized = JitHost.DevirtualizedOnThisThread - before;
            return code();
        }

        private static void Check(string typeName, string method, int expected, string what, bool resolves)
        {
            Assert.Equal((ulong)expected, (ulong)Call(typeName, method, out int devirtualized), what);
            if (resolves)
                Assert.True(devirtualized > 0, typeName + "." + method + " had calls resolved (" + devirtualized.ToString() + ")");
        }

        private static void SealedClass() => Check("Devirtualization", "SealedClass", 243, "sealed class: own, sealed inherited and inherited overrides", resolves: true);

        private static void ExactType() => Check("Devirtualization", "ExactType", 552, "exact types from new, held as the base type", resolves: true);

        private static void FinalMethod() => Check("Devirtualization", "FinalMethod", 45, "a sealed override on an inexact receiver; the rest dispatches", resolves: true);

        private static void CovariantReturn() => Check("Devirtualization", "CovariantReturn", 333, "covariant return overrides reached through the base slot", resolves: false);

        private static void GenericVirtual() => Check("Devirtualization", "GenericVirtual", 7724, "generic virtual methods on sealed and exact receivers", resolves: true);

        private static void GenericClasses() => Check("Devirtualization", "GenericClasses", 4321, "overrides on generic classes over reference and value types", resolves: true);

        private static void DefaultInterface() => Check("Devirtualization", "DefaultInterface", 211, "default interface methods and a class's own implementation", resolves: true);

        private static void Variance() => Check("Devirtualization", "Variance", 321, "variant interface calls, with and without the exact interface", resolves: true);

        private static void ExplicitInterface() => Check("Devirtualization", "ExplicitInterface", 65, "an explicit implementation beside a public method of its name", resolves: true);

        private static void Reabstraction() => Check("Devirtualization", "Reabstraction", 43, "re-abstracted and diamond defaults implemented by the class", resolves: true);

        private static void ValueTypes() => Check("Devirtualization", "ValueTypes", 1232, "boxed value types' own and inherited overrides", resolves: false);

        /// <summary>
        /// objects.dll's Dispatch is compiled optimized in the shared context against its own subclasses; then 2-runtime/code/tests/apps/Derived,
        /// in a context of its own, calls it with subclasses of its own.
        /// </summary>
        private static void LaterSubclass()
        {
            Assert.Equal(24500, (ulong)Call("Devirtualization", "WarmDispatch", out _), "Dispatch against objects.dll's own types");
            Assert.Equal(1656, (ulong)ExecutionEngine.Run("derived"), "derived.dll exit code: Dispatch reaches the later app's overrides");
        }

        private static void ComparersEnum() => Check("Comparers", "Enums", 127, "enum comparers (bits of the checks that hold)", resolves: true);

        private static void ComparersNullable() => Check("Comparers", "Nullables", 63, "nullable comparers (bits)", resolves: true);

        private static void ComparersString() => Check("Comparers", "Strings", 63, "string comparers (bits)", resolves: true);

        private static void ComparersEquatable() => Check("Comparers", "Equatables", 63, "IEquatable and IComparable comparers (bits)", resolves: true);

        private static void ComparersOverriddenEquals() => Check("Comparers", "OverriddenEquals", 31, "comparers of a class overriding Equals (bits)", resolves: true);
    }
}

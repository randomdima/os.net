using System.Runtime.CompilerServices;
using OsNet.Kernel.Runtime;

namespace OsNet.Kernel.Testing
{
    /// <summary>Managed runtime tests (M2): allocation, object layout, boxing.</summary>
    internal static unsafe class RuntimeTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("runtime.memory_primitives", &MemoryPrimitivesMatchByteLoops);
            run.Run("runtime.allocate_objects", &AllocatesDistinctZeroedObjects);
            run.Run("runtime.allocate_arrays", &AllocatesArraysWithLengthAndElements);
            run.Run("runtime.reference_fields", &StoresAndReadsReferenceFields);
            run.Run("runtime.boxing", &BoxesAndUnboxesValues);
            run.Run("runtime.large_objects", &AllocatesLargeObjects);
            run.Run("runtime.reference_statics", &ReferenceStaticsWork);
            run.Run("runtime.preinitialized_statics", &PreinitializedStaticsHaveValues);
            run.Run("runtime.lazy_class_constructor", &ClassConstructorRunsOnceOnFirstAccess);
        }

        private static Node s_head;
        private static readonly int[] s_primes = { 2, 3, 5, 7, 11, 13 };
        private static readonly string s_greeting = "static string";

        private static class LazyStatics
        {
            public static int ConstructorRuns;
            public static readonly Node Instance = CreateInstance();

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static Node CreateInstance()
            {
                ConstructorRuns++;
                var node = new Node();
                node.Value = 42;
                return node;
            }
        }

        private static void ReferenceStaticsWork()
        {
            Assert.True(s_head == null, "reference static starts null");
            Node node = new Node();
            node.Value = 7;
            s_head = node;
            Assert.True(s_head == node && s_head.Value == 7, "reference static holds the stored object");
        }

        private static void PreinitializedStaticsHaveValues()
        {
            Assert.Equal(6, (ulong)s_primes.Length, "preinitialized array length");
            Assert.Equal(13, (ulong)s_primes[5], "preinitialized array element");
            Assert.Equal(13, (ulong)s_greeting.Length, "string static");
            Assert.True(Runtime.StringData.At(s_greeting, 0) == 's', "string static content");
        }

        private static void ClassConstructorRunsOnceOnFirstAccess()
        {
            Node first = LazyStatics.Instance;
            Node second = LazyStatics.Instance;
            Assert.True(first != null && first == second, "static initialised once and stable");
            Assert.Equal(42, (ulong)first.Value, "initializer result");
            Assert.Equal(1, (ulong)LazyStatics.ConstructorRuns, "constructor ran exactly once");
        }

        private sealed class Node
        {
            public Node Next;
            public long Value;
            public int Small;
        }

        private struct Pair
        {
            public long A;
            public int B;
        }

        /// <summary>Forces an allocation to escape so the JIT cannot stack-allocate it.</summary>
        /// <remarks>Non-generic on purpose: shared generic code needs runtime type lookups the kernel world lacks so far.</remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Keep(object value) { }

        /// <summary>Allocation behind a call boundary, so it cannot be reordered with the count reads around it.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Node NewNode() => new Node();

        /// <summary>memmove and memset against byte loops: sizes around the vector paths' edges, odd alignments, overlaps both ways.</summary>
        private static void MemoryPrimitivesMatchByteLoops()
        {
            const int Span = 1024;
            byte* actual = (byte*)Memory.NativeHeap.Allocate(3 * Span);
            byte* expected = (byte*)Memory.NativeHeap.Allocate(3 * Span);
            byte* scratch = (byte*)Memory.NativeHeap.Allocate(3 * Span);
            int[] sizes = { 0, 1, 15, 16, 17, 31, 32, 33, 47, 63, 64, 65, 79, 127, 128, 129, 200, 511, 700 };
            int[] shifts = { -200, -65, -64, -63, -17, -16, -1, 1, 3, 16, 17, 63, 64, 65, 200 };
            int failures = 0;
            foreach (int size in sizes)
            {
                for (int destination = Span; destination < Span + 18; destination += 5)
                {
                    foreach (int shift in shifts)
                    {
                        int source = destination + shift;
                        Fill(actual, 3 * Span, size + shift);
                        Fill(expected, 3 * Span, size + shift);
                        for (int i = 0; i < size; i++)
                            scratch[i] = expected[source + i];
                        for (int i = 0; i < size; i++)
                            expected[destination + i] = scratch[i];
                        MemoryOps.Move(actual + destination, actual + source, (nuint)size);
                        failures += Differs(actual, expected, 3 * Span) ? 1 : 0;
                    }
                    Fill(actual, 3 * Span, size);
                    Fill(expected, 3 * Span, size);
                    for (int i = 0; i < size; i++)
                        expected[destination + i] = 0;
                    MemoryOps.Zero(actual + destination, (nuint)size);
                    failures += Differs(actual, expected, 3 * Span) ? 1 : 0;
                }
            }
            Assert.Equal(0, (ulong)failures, "memmove/memset results that differ from byte loops");
            Memory.NativeHeap.Free(actual);
            Memory.NativeHeap.Free(expected);
            Memory.NativeHeap.Free(scratch);
        }

        private static void Fill(byte* buffer, int length, int seed)
        {
            for (int i = 0; i < length; i++)
                buffer[i] = (byte)(i * 7 + seed + 1);
        }

        private static bool Differs(byte* a, byte* b, int length)
        {
            for (int i = 0; i < length; i++)
            {
                if (a[i] != b[i])
                    return true;
            }
            return false;
        }

        private static void AllocatesDistinctZeroedObjects()
        {
            Node a = NewNode();
            Node b = NewNode();
            Assert.True(a != b, "distinct references");
            Assert.True(a.Next == null && a.Value == 0 && a.Small == 0, "fields start zeroed");
            a.Small = 7;
            Assert.True(b.Small == 0, "objects do not overlap");
        }

        private static void AllocatesArraysWithLengthAndElements()
        {
            int[] numbers = new int[1000];
            Keep(numbers);
            Assert.Equal(1000, (ulong)numbers.Length, "int[] length");
            ulong sum = 0;
            for (int i = 0; i < numbers.Length; i++)
                numbers[i] = i;
            for (int i = 0; i < numbers.Length; i++)
                sum += (ulong)numbers[i];
            Assert.Equal(999 * 1000 / 2, sum, "elements round-trip");

            Node[] nodes = new Node[16];
            Keep(nodes);
            Assert.Equal(16, (ulong)nodes.Length, "reference array length");
            Assert.True(nodes[15] == null, "reference elements start null");

            byte[] empty = new byte[0];
            Keep(empty);
            Assert.Equal(0, (ulong)empty.Length, "empty array");
        }

        private static void StoresAndReadsReferenceFields()
        {
            Node head = null;
            for (int i = 0; i < 100; i++)
            {
                Node node = new Node();
            Keep(node);
                node.Value = i;
                node.Next = head;   // goes through the RhpAssignRef write barrier
                head = node;
            }
            long total = 0;
            int count = 0;
            for (Node n = head; n != null; n = n.Next)
            {
                total += n.Value;
                count++;
            }
            Assert.Equal(100, (ulong)count, "list length");
            Assert.Equal(4950, (ulong)total, "list contents");

            Node[] slots = new Node[4];
            Keep(slots);
            slots[2] = head;        // reference array store
            Assert.True(slots[2] == head && slots[1] == null, "reference array element store");
        }

        private static void BoxesAndUnboxesValues()
        {
            object boxedInt = 1234;
            Keep(boxedInt);
            Assert.Equal(1234, (ulong)(int)boxedInt, "int round-trips through a box");

            Pair pair;
            pair.A = 0x1122_3344_5566_7788;
            pair.B = 99;
            object boxedPair = pair;
            Keep(boxedPair);
            Pair back = (Pair)boxedPair;
            Assert.Equal(0x1122_3344_5566_7788, (ulong)back.A, "struct field A");
            Assert.Equal(99, (ulong)back.B, "struct field B");
        }

        /// <summary>Arrays past the GC's large-object threshold come from its large object heap, zeroed, and stay put.</summary>
        private static void AllocatesLargeObjects()
        {
            var arrays = new byte[8][];
            for (int i = 0; i < arrays.Length; i++)
            {
                arrays[i] = new byte[256 * 1024];
                arrays[i][i * 1000] = (byte)(i + 1);
            }
            GcEnvironment.Collect();
            bool intact = true;
            for (int i = 0; i < arrays.Length; i++)
                intact &= arrays[i][i * 1000] == i + 1 && arrays[i][i * 1000 + 1] == 0;
            Assert.True(intact, "large arrays survive a collection intact");
        }
    }
}

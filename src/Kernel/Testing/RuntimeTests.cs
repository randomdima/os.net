using System.Runtime.CompilerServices;
using OsNet.Kernel.Runtime;

namespace OsNet.Kernel.Testing
{
    /// <summary>Managed runtime tests (M2): allocation, object layout, boxing.</summary>
    internal static unsafe class RuntimeTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("runtime.allocate_objects", &AllocatesDistinctZeroedObjects);
            run.Run("runtime.allocate_arrays", &AllocatesArraysWithLengthAndElements);
            run.Run("runtime.reference_fields", &StoresAndReadsReferenceFields);
            run.Run("runtime.boxing", &BoxesAndUnboxesValues);
            run.Run("runtime.heap_grows", &HeapGrowsAcrossCommitChunks);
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

        private static void AllocatesDistinctZeroedObjects()
        {
            ulong before = GcHeap.ObjectCount;
            Node a = NewNode();
            Node b = NewNode();
            Assert.True(a != b, "distinct references");
            Assert.True(a.Next == null && a.Value == 0 && a.Small == 0, "fields start zeroed");
            Assert.Equal(before + 2, GcHeap.ObjectCount, "object count");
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

        private static void HeapGrowsAcrossCommitChunks()
        {
            ulong committedBefore = GcHeap.CommittedBytes;
            for (int i = 0; i < 64; i++)
                Keep(new byte[16 * 1024]);
            Assert.True(GcHeap.CommittedBytes >= committedBefore + 1024 * 1024, "heap committed at least 1 MiB more");
        }
    }
}

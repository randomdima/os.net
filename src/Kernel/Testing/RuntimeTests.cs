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

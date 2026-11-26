using System.Runtime.CompilerServices;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Testing
{
    /// <summary>The mark-sweep collector: reclamation, root sets, and heap integrity.</summary>
    internal static unsafe class GcTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("gc.reclaims_garbage", &ReclaimsGarbageBeyondPhysicalMemory);
            run.Run("gc.keeps_reachable_graph", &KeepsReachableGraph);
            run.Run("gc.static_roots", &StaticRootsSurvive);
            run.Run("gc.other_thread_roots", &OtherThreadsStackRootsSurvive);
            run.Run("gc.interior_pointer_root", &InteriorPointerKeepsArrayAlive);
            run.Run("gc.heap_integrity", &HeapStaysWalkableAcrossReuse);
            run.Run("gc.weak_handles", &WeakHandlesClearWhenTargetDies);
            run.Run("gc.dependent_handles", &DependentHandlesAreEphemerons);
            run.Run("gc.handle_slots_reused", &FreedHandleSlotsAreReused);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static System.WeakReference WeakToGarbage() => new System.WeakReference(new Node { Value = 1 });

        private static void WeakHandlesClearWhenTargetDies()
        {
            var live = new Node { Value = 2 };
            var toLive = new System.WeakReference(live);
            System.WeakReference toGarbage = WeakToGarbage();
            MakeGarbage(16, 64);                // overwrite stack slots that may still hold the dead object
            System.GC.Collect();
            Assert.True(toLive.IsAlive && toLive.Target == live, "weak handle to a reachable object survives");
            Assert.False(toGarbage.IsAlive, "weak handle to an unreachable object is cleared");
            Keep(live);
        }

        /// <summary>A dependent kept alive only through a dependent handle whose target is <paramref name="target"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static System.Runtime.DependentHandle Depend(object target, out System.WeakReference toDependent)
        {
            var dependent = new Node { Value = 3 };
            toDependent = new System.WeakReference(dependent);
            return new System.Runtime.DependentHandle(target, dependent);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static System.Runtime.DependentHandle DependOnGarbage(out System.WeakReference toDependent) =>
            Depend(new Node { Value = 4 }, out toDependent);

        private static void DependentHandlesAreEphemerons()
        {
            var target = new Node { Value = 5 };
            System.Runtime.DependentHandle kept = Depend(target, out System.WeakReference toKeptDependent);
            System.Runtime.DependentHandle dropped = DependOnGarbage(out System.WeakReference toDroppedDependent);
            MakeGarbage(16, 64);
            System.GC.Collect();
            Assert.True(toKeptDependent.IsAlive && kept.Dependent != null, "dependent of a live target survives");
            Assert.True(dropped.Target == null && !toDroppedDependent.IsAlive, "dead target: handle cleared, dependent collected");
            kept.Dispose();
            dropped.Dispose();
            Keep(target);
        }

        private static void FreedHandleSlotsAreReused()
        {
            var obj = new Node();
            for (int i = 0; i < 40_000; i++)
                System.Runtime.InteropServices.GCHandle.Alloc(obj).Free();
            Assert.True(true, "more handles allocated and freed than the table holds");
        }

        private sealed class Node
        {
            public Node Next;
            public long Value;
            public byte[] Payload;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Keep(object o) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MakeGarbage(int count, int size)
        {
            for (int i = 0; i < count; i++)
                Keep(new byte[size]);
        }

        private static void ReclaimsGarbageBeyondPhysicalMemory()
        {
            ulong collectionsBefore = GarbageCollector.Collections;
            // 400 MiB of short-lived arrays against 256 MiB of RAM: only reclamation makes this possible.
            MakeGarbage(100 * 1024, 4096);
            Assert.True(GarbageCollector.Collections > collectionsBefore, "allocation pressure triggered collections");
            Assert.True(GcHeap.CommittedBytes < 96UL * 1024 * 1024, "committed heap stayed bounded");
            Assert.True(GcHeap.Verify() == null, "heap walkable");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Node BuildList(int count)
        {
            Node head = null;
            for (int i = 0; i < count; i++)
            {
                var node = new Node();
                node.Value = i;
                node.Payload = new byte[16 + i % 64];
                node.Payload[0] = (byte)i;
                node.Next = head;
                head = node;
            }
            return head;
        }

        private static bool ListIsIntact(Node head, int count)
        {
            int expected = count - 1;
            for (Node n = head; n != null; n = n.Next, expected--)
            {
                if (n.Value != expected || n.Payload == null || n.Payload.Length != 16 + expected % 64 || n.Payload[0] != (byte)expected)
                    return false;
            }
            return expected == -1;
        }

        private static void KeepsReachableGraph()
        {
            Node head = BuildList(10_000);
            GarbageCollector.Collect();
            MakeGarbage(20_000, 256);      // reuses freed blocks: any wrongly freed node would be overwritten
            GarbageCollector.Collect();
            MakeGarbage(20_000, 256);
            Assert.True(ListIsIntact(head, 10_000), "every list node and payload survived and is unchanged");
            Keep(head);
        }

        private static Node s_staticRoot;

        private static void StaticRootsSurvive()
        {
            s_staticRoot = BuildList(1000);
            GarbageCollector.Collect();
            MakeGarbage(10_000, 128);
            GarbageCollector.Collect();
            Assert.True(ListIsIntact(s_staticRoot, 1000), "list reachable only from a static survived");
            s_staticRoot = null;
        }

        private static KernelEvent s_holderReady;
        private static KernelEvent s_collectDone;
        private static bool s_holderSawIntact;

        private static void HoldListAcrossCollection(void* argument)
        {
            Node mine = BuildList(2000);          // reachable only from this thread's stack
            s_holderReady.Set();
            s_collectDone.Wait();
            s_holderSawIntact = ListIsIntact(mine, 2000);
            Keep(mine);
        }

        private static void OtherThreadsStackRootsSurvive()
        {
            s_holderReady = new KernelEvent(autoReset: false);
            s_collectDone = new KernelEvent(autoReset: false);
            s_holderSawIntact = false;
            ThreadControlBlock* holder = Scheduler.Create(&HoldListAcrossCollection, null, joinable: true);
            s_holderReady.Wait();
            GarbageCollector.Collect();
            MakeGarbage(20_000, 256);
            GarbageCollector.Collect();
            s_collectDone.Set();
            Scheduler.Join(holder);
            Assert.True(s_holderSawIntact, "objects held only by a blocked thread survived");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadThroughInteriorReference(ref int element)
        {
            GarbageCollector.Collect();
            MakeGarbage(20_000, 64);
            return element;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int[] NewNumbers()
        {
            var numbers = new int[1000];
            for (int i = 0; i < numbers.Length; i++)
                numbers[i] = i * 3;
            return numbers;
        }

        private static void InteriorPointerKeepsArrayAlive()
        {
            // Only a ref to element 500 stays live during the collections in the callee.
            int value = ReadThroughInteriorReference(ref NewNumbers()[500]);
            Assert.Equal(1500, (ulong)value, "array kept alive by an interior reference");
        }

        private static void HeapStaysWalkableAcrossReuse()
        {
            for (int round = 0; round < 5; round++)
            {
                Node keep = BuildList(500 + round * 100);
                for (int i = 0; i < 5000; i++)
                    Keep(new byte[(i * 37 + round * 11) % 700]);
                GarbageCollector.Collect();
                string problem = GcHeap.Verify();
                Assert.True(problem == null, "heap verifies after a collection");
                if (problem != null)
                    Diagnostics.Log.WriteLine(problem);
                Assert.True(ListIsIntact(keep, 500 + round * 100), "survivors intact");
            }
            Assert.True(GarbageCollector.LastFreedBytes > 0, "collections freed memory");
        }
    }
}

using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The remaining native imports of the system module: allocation variants, memory helpers, GC handles and
    /// GC queries (the finalizer protocol is in <see cref="Finalization"/>). Signatures follow <c>InternalCalls.cs</c>/<c>RuntimeImports.cs</c>
    /// in third_party/dotnet-runtime.
    /// </summary>
    internal static unsafe class RuntimeServices
    {
        /// <summary>
        /// Handles live in segments of <see cref="SegmentSlots"/> slots, added as the table fills. A segment is aligned
        /// to its size, so a slot's segment (and its kind byte) follows from the slot's address.
        /// </summary>
        private const int SegmentSlots = 4096;
        private const ulong SegmentBytes = 64 * 1024;
        private const int MaxSegments = 256;

        /// <summary>Handle kinds (GCHandleType, plus dependent-handle halves and free slots).</summary>
        private enum HandleKind : byte
        {
            Weak = 0,
            WeakTrackResurrection = 1,
            Normal = 2,
            Pinned = 3,
            DependentPrimary = 6,
            DependentSecondary = 7,
            Free = 0xFF,
        }

        /// <summary>Segment base addresses: <see cref="SegmentSlots"/> slots, then as many kind bytes.</summary>
        private static byte** s_segments;
        private static int s_segmentCount;
        /// <summary>Slots handed out so far from the last segment; earlier segments are full.</summary>
        private static int s_lastSegmentUsed;
        /// <summary>Freed single slots and freed dependent pairs, each a list linked through the (first) slot.</summary>
        private static void** s_freeSlots;
        private static void** s_freePairs;
        private static ulong s_frozenSegments;

        public static void Initialize()
        {
            s_segments = (byte**)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(1, PhysicalMemory.FrameSize));
            AddSegment();
        }

        private static void AddSegment()
        {
            if (s_segmentCount == MaxSegments)
                Panic.Halt("GC handle table full");
            ulong frames = PhysicalMemory.AlignUp((ulong)SegmentSlots * (ulong)(sizeof(void*) + sizeof(HandleKind)), PhysicalMemory.FrameSize) / PhysicalMemory.FrameSize;
            s_segments[s_segmentCount++] = (byte*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(frames, SegmentBytes));
            s_lastSegmentUsed = 0;
        }

        private static HandleKind* KindOf(void** slot)
        {
            byte* segment = (byte*)((ulong)slot & ~(SegmentBytes - 1));
            return (HandleKind*)(segment + SegmentSlots * sizeof(void*)) + (slot - (void**)segment);
        }

        /// <summary>Visits every slot handed out so far, free ones included (their kind is <see cref="HandleKind.Free"/>).</summary>
        private static void ForEachSlot<TVisitor>(ref TVisitor visitor) where TVisitor : struct, ISlotVisitor
        {
            for (int s = 0; s < s_segmentCount; s++)
            {
                var slots = (void**)s_segments[s];
                var kinds = (HandleKind*)(s_segments[s] + SegmentSlots * sizeof(void*));
                int used = s == s_segmentCount - 1 ? s_lastSegmentUsed : SegmentSlots;
                for (int i = 0; i < used; i++)
                    visitor.Visit(&slots[i], kinds[i]);
            }
        }

        private interface ISlotVisitor
        {
            void Visit(void** slot, HandleKind kind);
        }

        private struct StrongSlots : ISlotVisitor
        {
            public delegate*<void**, void> Callback;

            public void Visit(void** slot, HandleKind kind)
            {
                if (kind is HandleKind.Normal or HandleKind.Pinned)
                    Callback(slot);
            }
        }

        private struct DependentSecondaries : ISlotVisitor
        {
            public delegate*<void*, bool> IsLive;
            public delegate*<void*, void> Mark;
            public bool Marked;

            public void Visit(void** slot, HandleKind kind)
            {
                if (kind != HandleKind.DependentPrimary || slot[0] == null || slot[1] == null)
                    return;
                if (IsLive(slot[0]) && !IsLive(slot[1]))
                {
                    Mark(slot[1]);
                    Marked = true;
                }
            }
        }

        private struct DeadWeakSlots : ISlotVisitor
        {
            public delegate*<void*, bool> IsLive;
            public bool TrackResurrection;

            public void Visit(void** slot, HandleKind kind)
            {
                bool applies = TrackResurrection
                    ? kind is HandleKind.WeakTrackResurrection or HandleKind.DependentPrimary
                    : kind == HandleKind.Weak;
                if (!applies || *slot == null || IsLive(*slot))
                    return;
                *slot = null;
                if (kind == HandleKind.DependentPrimary)
                    slot[1] = null;
            }
        }

        /// <summary>Visits every handle slot that is a GC root: normal and pinned handles.</summary>
        public static void ForEachStrongHandleSlot(delegate*<void**, void> visit)
        {
            var visitor = new StrongSlots { Callback = visit };
            ForEachSlot(ref visitor);
        }

        /// <summary>
        /// Dependent handles as ephemerons: marks the secondary of each handle whose primary is live. Returns whether
        /// anything was marked, so the caller can trace and repeat until nothing changes.
        /// </summary>
        public static bool MarkDependentSecondaries(delegate*<void*, bool> isLive, delegate*<void*, void> mark)
        {
            var visitor = new DependentSecondaries { IsLive = isLive, Mark = mark };
            ForEachSlot(ref visitor);
            return visitor.Marked;
        }

        /// <summary>
        /// After marking: clears handles whose target is not live. Short weak handles first
        /// (<paramref name="trackResurrection"/> false); then, once finalizable objects are resurrected, long weak and
        /// dependent handles.
        /// </summary>
        public static void ClearDeadWeakHandles(delegate*<void*, bool> isLive, bool trackResurrection)
        {
            var visitor = new DeadWeakSlots { IsLive = isLive, TrackResurrection = trackResurrection };
            ForEachSlot(ref visitor);
        }

        // ---- allocation ----

        [RuntimeExport("RhAllocateNewObject")]
        private static void AllocateNewObject(MethodTable* type, uint flags, void** result) =>
            *result = GcHeap.AllocatePinned(type);

        [RuntimeExport("RhAllocateNewArray")]
        private static void AllocateNewArray(MethodTable* arrayType, uint length, uint flags, void** result)
        {
            if (length > int.MaxValue)
            {
                *result = null;
                return;
            }
            *result = GcHeap.NewArrayUnchecked(arrayType, (int)length);
        }

        [RuntimeExport("RhpNewFinalizable")]
        private static void* NewFinalizable(MethodTable* type)
        {
            void* obj = GcHeap.AllocatePinned(type);
            Finalization.Register(obj);
            return obj;
        }

        [RuntimeExport("RhRegisterFrozenSegment")]
        private static nint RegisterFrozenSegment(void* start, nuint allocSize, nuint commitSize, nuint reservedSize) =>
            (nint)(++s_frozenSegments);

        // ---- memory ----

        /// <remarks>No card table yet (non-generational heap), so the barrier part is a plain move.</remarks>
        [RuntimeExport("RhBulkMoveWithWriteBarrier")]
        private static void BulkMoveWithWriteBarrier(byte* destination, byte* source, nuint size) =>
            MemoryOps.Move(destination, source, size);

        [RuntimeExport("RhpGcSafeZeroMemory")]
        private static byte* GcSafeZeroMemory(byte* destination, nuint size)
        {
            MemoryOps.Zero(destination, size);
            return destination;
        }

        // ---- handles ----

        /// <summary>A strong handle: a GC root slot holding <paramref name="obj"/>.</summary>
        public static void** AllocateHandle(void* obj) => HandleAlloc(obj, (int)HandleKind.Normal);

        public static void FreeHandle(void** handle) => HandleFree(handle);

        [RuntimeExport("RhpHandleAlloc")]
        private static void** HandleAlloc(void* obj, int type)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            void** slot = s_freeSlots;
            if (slot != null)
                s_freeSlots = (void**)*slot;
            else
                slot = TakeFreshSlots(1);
            *slot = obj;
            *KindOf(slot) = (HandleKind)type;
            guard.Exit();
            return slot;
        }

        /// <summary>Dependent handle: two consecutive slots of one segment, primary then secondary.</summary>
        [RuntimeExport("RhpHandleAllocDependent")]
        private static void** HandleAllocDependent(void* primary, void* secondary)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            void** slot = s_freePairs;
            if (slot != null)
                s_freePairs = (void**)*slot;
            else
                slot = TakeFreshSlots(2);
            slot[0] = primary;
            slot[1] = secondary;
            HandleKind* kinds = KindOf(slot);
            kinds[0] = HandleKind.DependentPrimary;
            kinds[1] = HandleKind.DependentSecondary;
            guard.Exit();
            return slot;
        }

        /// <summary>Never-used slots from the last segment, adding one when it is full; caller holds the guard.</summary>
        private static void** TakeFreshSlots(int count)
        {
            if (s_lastSegmentUsed + count > SegmentSlots)
            {
                if (s_lastSegmentUsed < SegmentSlots)
                {
                    // The segment's last slot cannot hold a pair: it joins the single free list.
                    void** rest = (void**)s_segments[s_segmentCount - 1] + s_lastSegmentUsed;
                    *KindOf(rest) = HandleKind.Free;
                    *rest = s_freeSlots;
                    s_freeSlots = rest;
                    s_lastSegmentUsed++;
                }
                AddSegment();
            }
            void** slot = (void**)s_segments[s_segmentCount - 1] + s_lastSegmentUsed;
            s_lastSegmentUsed += count;
            return slot;
        }

        [RuntimeExport("RhHandleGetDependent")]
        private static void* HandleGetDependent(void** handle, void** secondary)
        {
            *secondary = handle[1];
            return handle[0];
        }

        [RuntimeExport("RhHandleSetDependentSecondary")]
        private static void HandleSetDependentSecondary(void** handle, void* secondary) => handle[1] = secondary;

        [RuntimeExport("RhHandleSet")]
        private static void HandleSet(void** handle, void* value) => *handle = value;

        /// <summary>Returns the slot, or a dependent handle's pair of slots, to its free list.</summary>
        [RuntimeExport("RhHandleFree")]
        private static void HandleFree(void** handle)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            HandleKind* kinds = KindOf(handle);
            if (kinds[0] == HandleKind.DependentPrimary)
            {
                handle[1] = null;
                kinds[1] = HandleKind.Free;
                *handle = s_freePairs;
                s_freePairs = handle;
            }
            else
            {
                *handle = s_freeSlots;
                s_freeSlots = handle;
            }
            kinds[0] = HandleKind.Free;
            guard.Exit();
        }

        // ---- GC queries ----

        [RuntimeExport("RhGetMaxGcGeneration")]
        private static int GetMaxGcGeneration() => 0;

        [RuntimeExport("RhpSetThreadDoNotTriggerGC")]
        private static void SetThreadDoNotTriggerGC() { }

        // ---- stack traces (managed exception dispatch step) ----

        [RuntimeExport("RhpGetCurrentThreadStackTrace")]
        private static int GetCurrentThreadStackTrace(nint* buffer, uint length, nuint addressInCurrentFrame) => 0;
    }

    /// <summary>Bulk memory operations: the <c>rep movsb</c>/<c>rep stosb</c> routines in boot/entry.S.</summary>
    internal static unsafe class MemoryOps
    {
        [RuntimeImport("memmove"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void* MemMove(void* destination, void* source, nuint size);

        [RuntimeImport("memset"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void* MemSet(void* destination, int value, nuint size);

        /// <summary>Copies <paramref name="size"/> bytes; the ranges may overlap.</summary>
        public static void Move(byte* destination, byte* source, nuint size) => MemMove(destination, source, size);

        public static void Zero(byte* destination, nuint size) => MemSet(destination, 0, size);

        public static void Fill(byte* destination, byte value, nuint size) => MemSet(destination, value, size);
    }
}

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
        private const int HandleCapacity = 16384;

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

        private static void** s_handles;
        private static HandleKind* s_handleKinds;
        private static int* s_freeHandles;
        private static int s_freeHandleCount;
        private static int s_handleCount;
        private static ulong s_frozenSegments;

        public static void Initialize()
        {
            ulong bytes = (ulong)HandleCapacity * (ulong)(sizeof(void*) + sizeof(HandleKind) + sizeof(int));
            byte* table = (byte*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(
                PhysicalMemory.AlignUp(bytes, PhysicalMemory.FrameSize) / PhysicalMemory.FrameSize, PhysicalMemory.FrameSize));
            s_handles = (void**)table;
            s_freeHandles = (int*)(table + HandleCapacity * sizeof(void*));
            s_handleKinds = (HandleKind*)(table + HandleCapacity * (sizeof(void*) + sizeof(int)));
        }

        /// <summary>Visits every handle slot that is a GC root: normal and pinned handles.</summary>
        public static void ForEachStrongHandleSlot(delegate*<void**, void> visit)
        {
            for (int i = 0; i < s_handleCount; i++)
            {
                if (s_handleKinds[i] is HandleKind.Normal or HandleKind.Pinned)
                    visit(&s_handles[i]);
            }
        }

        /// <summary>
        /// Dependent handles as ephemerons: marks the secondary of each handle whose primary is live. Returns whether
        /// anything was marked, so the caller can trace and repeat until nothing changes.
        /// </summary>
        public static bool MarkDependentSecondaries(delegate*<void*, bool> isLive, delegate*<void*, void> mark)
        {
            bool marked = false;
            for (int i = 0; i < s_handleCount; i++)
            {
                if (s_handleKinds[i] != HandleKind.DependentPrimary || s_handles[i] == null || s_handles[i + 1] == null)
                    continue;
                if (isLive(s_handles[i]) && !isLive(s_handles[i + 1]))
                {
                    mark(s_handles[i + 1]);
                    marked = true;
                }
            }
            return marked;
        }

        /// <summary>
        /// After marking: clears handles whose target is not live. Short weak handles first
        /// (<paramref name="trackResurrection"/> false); then, once finalizable objects are resurrected, long weak and
        /// dependent handles.
        /// </summary>
        public static void ClearDeadWeakHandles(delegate*<void*, bool> isLive, bool trackResurrection)
        {
            for (int i = 0; i < s_handleCount; i++)
            {
                HandleKind kind = s_handleKinds[i];
                bool applies = trackResurrection
                    ? kind is HandleKind.WeakTrackResurrection or HandleKind.DependentPrimary
                    : kind == HandleKind.Weak;
                if (!applies || s_handles[i] == null || isLive(s_handles[i]))
                    continue;
                s_handles[i] = null;
                if (kind == HandleKind.DependentPrimary)
                    s_handles[i + 1] = null;
            }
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

        [RuntimeExport("RhpHandleAlloc")]
        private static void** HandleAlloc(void* obj, int type)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            int index = s_freeHandleCount != 0 ? s_freeHandles[--s_freeHandleCount] : s_handleCount < HandleCapacity ? s_handleCount++ : -1;
            if (index >= 0)
            {
                s_handles[index] = obj;
                s_handleKinds[index] = (HandleKind)type;
            }
            guard.Exit();
            if (index < 0)
                Panic.Halt("GC handle table full");
            return &s_handles[index];
        }

        /// <summary>Dependent handle: two consecutive slots, primary then secondary (never from the free list).</summary>
        [RuntimeExport("RhpHandleAllocDependent")]
        private static void** HandleAllocDependent(void* primary, void* secondary)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            bool full = s_handleCount + 2 > HandleCapacity;
            int index = s_handleCount;
            if (!full)
            {
                s_handles[index] = primary;
                s_handles[index + 1] = secondary;
                s_handleKinds[index] = HandleKind.DependentPrimary;
                s_handleKinds[index + 1] = HandleKind.DependentSecondary;
                s_handleCount += 2;
            }
            guard.Exit();
            if (full)
                Panic.Halt("GC handle table full");
            return &s_handles[index];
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

        /// <summary>Returns the slot (both slots of a dependent handle) to the free list.</summary>
        [RuntimeExport("RhHandleFree")]
        private static void HandleFree(void** handle)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            int index = (int)(handle - s_handles);
            int slots = s_handleKinds[index] == HandleKind.DependentPrimary ? 2 : 1;
            for (int i = index; i < index + slots; i++)
            {
                s_handles[i] = null;
                s_handleKinds[i] = HandleKind.Free;
                s_freeHandles[s_freeHandleCount++] = i;
            }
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
    }
}

using System.Runtime;
using Internal.Runtime;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The remaining native imports of the system module: allocation variants, memory helpers, GC handles,
    /// GC queries and the finalizer protocol. Signatures follow <c>InternalCalls.cs</c>/<c>RuntimeImports.cs</c>
    /// in third_party/dotnet-runtime.
    /// </summary>
    internal static unsafe class RuntimeServices
    {
        private const int HandleCapacity = 4096;

        private static void** s_handles;
        private static int s_handleCount;
        private static ulong s_frozenSegments;

        public static void Initialize()
        {
            ulong bytes = (ulong)HandleCapacity * (ulong)sizeof(void*);
            s_handles = (void**)PhysicalMemory.ToVirtual(
                PhysicalMemory.AllocateContiguous(bytes / PhysicalMemory.FrameSize, PhysicalMemory.FrameSize));
        }

        /// <summary>Visits every GC handle slot (GC roots for the collector).</summary>
        public static void ForEachHandleSlot(delegate*<void**, void> visit)
        {
            for (int i = 0; i < s_handleCount; i++)
                visit(&s_handles[i]);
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

        /// <remarks>Finalizers are not run yet: the object is allocated like any other (finalization arrives with the GC).</remarks>
        [RuntimeExport("RhpNewFinalizable")]
        private static void* NewFinalizable(MethodTable* type) => GcHeap.AllocatePinned(type);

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

        /// <remarks>Every handle type is treated as strong; slots are never freed (no RhHandleFree import yet).</remarks>
        [RuntimeExport("RhpHandleAlloc")]
        private static void** HandleAlloc(void* obj, int type)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            bool full = s_handleCount == HandleCapacity;
            void** slot = full ? null : &s_handles[s_handleCount++];
            if (slot != null)
                *slot = obj;
            guard.Exit();
            if (full)
                Panic.Halt("GC handle table full");
            return slot;
        }

        // ---- GC queries (no collector yet) ----

        [RuntimeExport("RhCollect")]
        private static void Collect(int generation, int mode, int lowMemory) { }

        [RuntimeExport("RhGetGcCollectionCount")]
        private static int GetGcCollectionCount(int generation, int getSpecialGcCount) => 0;   // DllImport bool marshals as 4-byte BOOL

        [RuntimeExport("RhGetMaxGcGeneration")]
        private static int GetMaxGcGeneration() => 0;

        [RuntimeExport("RhpSetThreadDoNotTriggerGC")]
        private static void SetThreadDoNotTriggerGC() { }

        // ---- finalizer thread protocol (no finalizer thread yet) ----

        [RuntimeExport("RhpGetNextFinalizableObject")]
        private static void* GetNextFinalizableObject() => null;

        [RuntimeExport("RhpWaitForFinalizerRequest")]
        private static uint WaitForFinalizerRequest()
        {
            Panic.Halt("RhpWaitForFinalizerRequest: no finalizer thread exists yet");
            return 0;
        }

        [RuntimeExport("RhpSignalFinalizationComplete")]
        private static void SignalFinalizationComplete(uint fCount, int observedFullGcCount) { }

        // ---- stack traces (managed exception dispatch step) ----

        [RuntimeExport("RhpGetCurrentThreadStackTrace")]
        private static int GetCurrentThreadStackTrace(nint* buffer, uint length, nuint addressInCurrentFrame) => 0;
    }

    internal static unsafe class MemoryOps
    {
        public static void Move(byte* destination, byte* source, nuint size)
        {
            if (destination <= source || destination >= source + size)
            {
                for (nuint i = 0; i < size; i++)
                    destination[i] = source[i];
            }
            else
            {
                for (nuint i = size; i > 0; i--)
                    destination[i - 1] = source[i - 1];
            }
        }

        public static void Zero(byte* destination, nuint size)
        {
            for (nuint i = 0; i < size; i++)
                destination[i] = 0;
        }
    }
}

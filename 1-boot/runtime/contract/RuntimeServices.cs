using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The remaining native imports of the system module: allocation variants, memory helpers and GC handles, the GC's
    /// (the finalizer protocol is in <see cref="Finalization"/>, collections in <see cref="GcEnvironment"/>). Signatures follow <c>InternalCalls.cs</c>/<c>RuntimeImports.cs</c>
    /// in third_party/dotnet-runtime.
    /// </summary>
    internal static unsafe class RuntimeServices
    {
        /// <summary>The GC's handle types (dotnet/runtime gc/gcinterface.h HandleType), as GCHandleType numbers them.</summary>
        private const int StrongHandle = 2;

        [RuntimeImport("osnet_gc_handle_alloc"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void** GcHandleAlloc(void* obj, int type);

        [RuntimeImport("osnet_gc_handle_alloc_dependent"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void** GcHandleAllocDependent(void* primary, void* secondary);

        [RuntimeImport("osnet_gc_handle_free"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcHandleFree(void** handle);

        [RuntimeImport("osnet_gc_handle_set"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcHandleSet(void** handle, void* obj);

        [RuntimeImport("osnet_gc_handle_get_dependent"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void* GcHandleGetDependent(void** handle);

        [RuntimeImport("osnet_gc_handle_set_dependent"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcHandleSetDependent(void** handle, void* secondary);

        [RuntimeImport("osnet_gc_bulk_barrier"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcBulkBarrier(void* destination, nuint length);

        [RuntimeImport("RhpCheckedAssignRef"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void CheckedAssignRef(void** destination, void* value);

        // ---- allocation ----

        [RuntimeExport("RhAllocateNewObject")]
        private static void AllocateNewObject(MethodTable* type, uint flags, void** result) =>
            *result = GcHeap.AllocateWithFlags(type, 0, flags);

        [RuntimeExport("RhAllocateNewArray")]
        private static void AllocateNewArray(MethodTable* arrayType, uint length, uint flags, void** result)
        {
            if (length > int.MaxValue)
            {
                *result = null;
                return;
            }
            *result = GcHeap.AllocateWithFlags(arrayType, (int)length, flags);
        }

        /// <remarks>Frozen objects lie outside the GC's range, which ignores them; nothing walks them.</remarks>
        [RuntimeExport("RhRegisterFrozenSegment")]
        private static nint RegisterFrozenSegment(void* start, nuint allocSize, nuint commitSize, nuint reservedSize) =>
            (nint)(++s_frozenSegments);

        private static ulong s_frozenSegments;

        // ---- memory ----

        /// <summary>
        /// <c>*destination = value</c> through the write barrier, for a reference stored by address (a static field of a
        /// GC statics holder, a field of an object): a plain pointer store marks no card, and a young collection then misses
        /// <paramref name="value"/> if nothing else references it. Outside the heap it is a plain store.
        /// </summary>
        public static void StoreReference(void** destination, void* value) => CheckedAssignRef(destination, value);

        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        /// <summary>What a reference copy or clear does with interrupts off at a time: a few microseconds.</summary>
        private const nuint ReferenceChunkBytes = 16 * 1024;

        /// <remarks>
        /// A collection stops a thread at any instruction (OS-Plan.md D38), and memmove's byte loops write a reference a
        /// byte at a time: each chunk is copied and its cards marked with interrupts off, so no collection sees a reference
        /// half-copied, or copied without its card (Tech-Debt C36).
        /// </remarks>
        [RuntimeExport("RhBulkMoveWithWriteBarrier")]
        private static void BulkMoveWithWriteBarrier(byte* destination, byte* source, nuint size)
        {
            bool backward = destination > source && destination < source + size;
            for (nuint done = 0; done < size;)
            {
                nuint chunk = size - done < ReferenceChunkBytes ? size - done : ReferenceChunkBytes;
                nuint offset = backward ? size - done - chunk : done;
                ulong flags = SaveFlagsAndDisable();
                MemoryOps.Move(destination + offset, source + offset, chunk);
                GcBulkBarrier(destination + offset, chunk);
                RestoreFlags(flags);
                done += chunk;
            }
        }

        /// <remarks>As <see cref="BulkMoveWithWriteBarrier"/>: memset's byte loop would leave a collection half a reference.</remarks>
        [RuntimeExport("RhpGcSafeZeroMemory")]
        private static byte* GcSafeZeroMemory(byte* destination, nuint size)
        {
            for (nuint done = 0; done < size;)
            {
                nuint chunk = size - done < ReferenceChunkBytes ? size - done : ReferenceChunkBytes;
                ulong flags = SaveFlagsAndDisable();
                MemoryOps.Zero(destination + done, chunk);
                RestoreFlags(flags);
                done += chunk;
            }
            return destination;
        }

        // ---- handles: the GC's handle table ----

        /// <summary>A strong handle: a GC root slot holding <paramref name="obj"/>.</summary>
        public static void** AllocateHandle(void* obj) => GcHandleAlloc(obj, StrongHandle);

        /// <summary>A handle of a GCHandleType (weak, weak tracking resurrection, normal, pinned).</summary>
        public static void** AllocateHandle(void* obj, int type) => GcHandleAlloc(obj, type);

        /// <summary>A dependent handle: <paramref name="secondary"/> lives as long as <paramref name="primary"/> does.</summary>
        public static void** AllocateDependentHandle(void* primary, void* secondary) => GcHandleAllocDependent(primary, secondary);

        public static void FreeHandle(void** handle) => GcHandleFree(handle);

        [RuntimeExport("RhpHandleAlloc")]
        private static void** HandleAlloc(void* obj, int type) => GcHandleAlloc(obj, type);

        [RuntimeExport("RhpHandleAllocDependent")]
        private static void** HandleAllocDependent(void* primary, void* secondary) => GcHandleAllocDependent(primary, secondary);

        [RuntimeExport("RhHandleGetDependent")]
        private static void* HandleGetDependent(void** handle, void** secondary)
        {
            *secondary = GcHandleGetDependent(handle);
            return *handle;
        }

        [RuntimeExport("RhHandleSetDependentSecondary")]
        private static void HandleSetDependentSecondary(void** handle, void* secondary) => GcHandleSetDependent(handle, secondary);

        [RuntimeExport("RhHandleSet")]
        private static void HandleSet(void** handle, void* value) => GcHandleSet(handle, value);

        [RuntimeExport("RhHandleFree")]
        private static void HandleFree(void** handle) => GcHandleFree(handle);

        // ---- GC queries ----

        [RuntimeExport("RhpSetThreadDoNotTriggerGC")]
        private static void SetThreadDoNotTriggerGC() { }

        // ---- stack traces (managed exception dispatch step) ----

        [RuntimeExport("RhpGetCurrentThreadStackTrace")]
        private static int GetCurrentThreadStackTrace(nint* buffer, uint length, nuint addressInCurrentFrame) => 0;
    }

    /// <summary>Bulk memory operations: the <c>rep movsb</c>/<c>rep stosb</c> routines in 1-boot/machine/boot/entry.S.</summary>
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

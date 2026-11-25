using System.Runtime;
using Internal.Runtime;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The managed object heap: allocation entry points that ILC-generated code calls (<c>RhpNew*</c>).
    /// </summary>
    /// <remarks>
    /// <para>Layout: one contiguous virtual range, committed (backed by zeroed frames) on demand. Objects are
    /// laid out back to back, each <c>[header 8][MethodTable* 8][fields...]</c>, 8-byte aligned, so the heap
    /// stays walkable by object size, which the mark-sweep collector relies on.</para>
    /// <para>Allocation only, no collection yet (next M2 step). Never called from interrupt handlers.</para>
    /// </remarks>
    internal static unsafe class GcHeap
    {
        private const ulong ReservedBytes = 1UL << 30;
        private const ulong CommitChunkBytes = 256 * 1024;
        private const ulong ObjectAlignment = 8;

        /// <summary>Bytes before the MethodTable pointer in every object: the object header (sync block word).</summary>
        public const int ObjectHeaderSize = 8;

        private static ulong s_start;
        private static ulong s_allocationPointer;
        private static ulong s_committedEnd;
        private static ulong s_objectCount;

        public static ulong Start => s_start;
        public static ulong UsedBytes => s_allocationPointer - s_start;
        public static ulong CommittedBytes => s_committedEnd - s_start;
        /// <remarks>
        /// RyuJIT treats allocation helpers as free of observable side effects and may move a <c>new</c>
        /// across neighbouring calls and loads, so this count is only meaningful around non-inlined code.
        /// </remarks>
        public static ulong ObjectCount => s_objectCount;

        public static void Initialize()
        {
            s_start = KernelAddressSpace.ReserveRange(ReservedBytes);
            s_allocationPointer = s_start;
            s_committedEnd = s_start;
        }

        /// <summary>True if <paramref name="address"/> points into allocated heap memory (objects, not frozen image data).</summary>
        public static bool Contains(ulong address) => address >= s_start && address < s_allocationPointer;

        /// <summary>Allocation that must never move (static bases). Every object is pinned in this non-moving heap.</summary>
        public static void* AllocatePinned(MethodTable* type) => Allocate(type, type->BaseSize, 0);

        [RuntimeExport("RhpNewFast")]
        private static void* NewObject(MethodTable* type) => Allocate(type, type->BaseSize, 0);

        [RuntimeExport("RhpNewArrayFast")]
        private static void* NewArray(MethodTable* arrayType, int length) => NewArrayCore(arrayType, length);

        [RuntimeExport("RhpNewPtrArrayFast")]
        private static void* NewReferenceArray(MethodTable* arrayType, int length) => NewArrayCore(arrayType, length);

        /// <summary>Array allocation for runtime callers that already validated <paramref name="length"/> as non-negative.</summary>
        public static void* NewArrayUnchecked(MethodTable* arrayType, int length) => NewArrayCore(arrayType, length);

        private static void* NewArrayCore(MethodTable* arrayType, int length)
        {
            if (length < 0)
                Panic.Halt("negative array length");   // OverflowException once exceptions exist
            ulong size = arrayType->BaseSize + (ulong)arrayType->ComponentSize * (ulong)length;
            if (size > ReservedBytes)
                Panic.Halt("array allocation larger than the heap");
            return Allocate(arrayType, size, length);
        }

        /// <returns>The object reference: the address of its MethodTable pointer, just after the header.</returns>
        private static void* Allocate(MethodTable* type, ulong size, int length)
        {
            if (Interrupts.InHandler)
                Panic.Halt("managed allocation inside an interrupt handler");

            size = (size + ObjectAlignment - 1) & ~(ObjectAlignment - 1);
            InterruptGuard guard = InterruptGuard.Enter();
            ulong block = s_allocationPointer;
            ulong end = block + size;
            if (end > s_committedEnd)
                Commit(end);
            s_allocationPointer = end;
            s_objectCount++;
            guard.Exit();

            // Committed memory comes from zeroed frames and is never reused before the collector exists,
            // so fields are already zero.
            void* obj = (void*)(block + ObjectHeaderSize);
            *(MethodTable**)obj = type;
            if (type->HasComponentSize)
                *(int*)((byte*)obj + sizeof(nint)) = length;
            return obj;
        }

        private static void Commit(ulong required)
        {
            if (required > s_start + ReservedBytes)
                Panic.Halt("managed heap exhausted");
            PageTables* tables = KernelAddressSpace.Tables;
            while (s_committedEnd < required)
            {
                ulong chunkEnd = s_committedEnd + CommitChunkBytes;
                for (ulong page = s_committedEnd; page < chunkEnd; page += PageTables.Size4K)
                    tables->Map4K(page, PhysicalMemory.AllocateZeroedFrame(), PageFlags.Writable);
                s_committedEnd = chunkEnd;
            }
        }
    }
}

using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>The GC's <c>gc_alloc_context</c> (dotnet/runtime src/coreclr/gc/gcinterface.h, v11.0.0): a CPU's bump range.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct GcAllocContext
    {
        public ulong Pointer;
        public ulong Limit;
        public long Bytes;
        public long BytesUoh;
        public void* Reserved1;
        public void* Reserved2;
        public int Count;
    }

    /// <summary>
    /// The managed heap (OS-Plan.md §3.9): the whole-RAM range upstream's GC collects, and the allocation entry points
    /// compiled code calls (<c>RhpNew*</c>).
    /// </summary>
    /// <remarks>
    /// <para>At boot every free frame but a fixed reserve is mapped into one range and handed to the GC, which takes it
    /// as its regions range of "large pages": committed once, never decommitted. The reserve serves page tables, stacks,
    /// the native, code and type heaps, DMA and the GC's bookkeeping (<c>gc.Reserve</c>, MiB, on the kernel command line).</para>
    /// <para>Small objects are bumped from the running thread's context by 1-boot/machine/boot/entry.S's <c>RhpNewFast</c> and
    /// <c>RhpNewArrayFast</c> with interrupts on: the interrupt entry restarts one interrupted before its commit, so no stop
    /// for a collection lands between claiming the bytes and writing the MethodTable (OS-Plan.md D57). What they cannot do
    /// comes here, where the bump is tried again with interrupts off before the GC refills the context in
    /// <see cref="GcEnvironment.Allocate"/>. Contexts are per thread, as upstream has them, not per CPU: the GC may let a
    /// thread wait, and move to another CPU, in the middle of refilling one.</para>
    /// </remarks>
    internal static unsafe class GcHeap
    {
        /// <summary>Bytes before the MethodTable pointer in every object: the object header (sync block word).</summary>
        public const int ObjectHeaderSize = 8;

        /// <summary>Smallest object: header, MethodTable pointer, and one more word (array length or a field).</summary>
        public const ulong MinBlockBytes = 24;

        /// <summary>Objects this large go to the large object heap (the GC's default <c>LOH_THRESHOLD</c>).</summary>
        private const ulong LargeObjectBytes = 85000;

        /// <summary>
        /// What the reserve gets by default: 3/8 of free memory, at least this. Roslyn compiling under TCG on 512 MiB
        /// (code, JIT arenas, images, stacks) needs about 100 MiB besides the heap.
        /// </summary>
        private const ulong ReserveFloorBytes = 128UL * 1024 * 1024;
        private const ulong HugePage = 2UL * 1024 * 1024;
        /// <summary>The GC's largest basic region; the range starts aligned to it.</summary>
        private const ulong RangeAlignment = 32UL * 1024 * 1024;

        private const uint FinalizeFlag = 1;
        private const uint LargeObjectHeapFlag = 32;
        private const uint PinnedObjectHeapFlag = 64;

        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        /// <summary>
        /// The GC's address space, heap first, then its bookkeeping (<see cref="ReserveLow"/>): in the lower half, where
        /// addresses are positive. Regions keep an offset or an address in one field and tell them apart by sign.
        /// </summary>
        private const ulong LowHalfBase = 0x0000_1000_0000_0000;
        private const ulong LowHalfEnd = 0x0000_7000_0000_0000;
        private static ulong s_nextLow;

        private static ulong s_start;
        private static ulong s_bytes;
        private static MethodTable* s_freeType;

        /// <summary>The range the GC collects.</summary>
        public static ulong Start => s_start;
        public static ulong Bytes => s_bytes;
        public static MethodTable* FreeType => s_freeType;

        /// <summary>Carves the heap out of physical memory; before anything but the boot structures took frames.</summary>
        public static void Initialize()
        {
            ulong free = PhysicalMemory.FreeBytes;
            ulong reserve = Boot.CommandLine.Number("gc.Reserve", 0) * 1024 * 1024;
            if (reserve == 0)
                reserve = free * 3 / 8 > ReserveFloorBytes ? free * 3 / 8 : ReserveFloorBytes;
            if (reserve + 64 * 1024 * 1024 > free)
                Panic.Halt("too little memory for the GC heap");
            ulong bytes = PhysicalMemory.AlignDown(free - reserve, HugePage * 2);

            s_start = LowHalfBase;
            s_nextLow = s_start + PhysicalMemory.AlignUp(bytes, RangeAlignment);
            s_bytes = bytes;
            PageTables* tables = KernelAddressSpace.Tables;
            ulong mapped = 0;
            while (mapped < bytes)
            {
                ulong run = PhysicalMemory.TryAllocateContiguous(HugePage / PhysicalMemory.FrameSize, HugePage);
                if (run == 0)
                    break;
                tables->Map2M(s_start + mapped, run, PageFlags.Writable);
                mapped += HugePage;
            }
            for (; mapped < bytes; mapped += PageTables.Size4K)
                tables->Map4K(s_start + mapped, PhysicalMemory.AllocateZeroedFrame(), PageFlags.Writable);

            // Shaped like a byte[] type, as the GC's free objects are: component size 1, base size header + MethodTable + length.
            ulong page = PhysicalMemory.ToVirtual(PhysicalMemory.AllocateZeroedFrame());
            s_freeType = (MethodTable*)(page + 64);
            *(uint*)s_freeType = 0x8000_0000u | 1;
            *((uint*)s_freeType + 1) = (uint)MinBlockBytes;
        }

        /// <summary>Address space after the heap for the GC's bookkeeping, aligned to <paramref name="alignment"/>; never reused.</summary>
        public static ulong ReserveLow(ulong bytes, ulong alignment)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            ulong start = PhysicalMemory.AlignUp(s_nextLow, alignment);
            s_nextLow = start + PhysicalMemory.AlignUp(bytes, PageTables.Size4K);
            guard.Exit();
            if (s_nextLow > LowHalfEnd)
                Panic.Halt("GC address space exhausted");
            return start;
        }

        public static ulong* Header(void* obj) => (ulong*)((byte*)obj - ObjectHeaderSize);

        /// <summary>Whether <paramref name="address"/> lies in the GC's range (objects elsewhere are frozen, in the image).</summary>
        public static bool Contains(void* address) => (ulong)address - s_start < s_bytes;

        // ---- allocation ----

        /// <summary>An object that never moves: static bases, whose addresses compiled code embeds.</summary>
        public static void* AllocatePinned(MethodTable* type) => GcEnvironment.Allocate(type, type->BaseSize, 0, PinnedObjectHeapFlag);

        [RuntimeImport("osnet_alloc_restart_count"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong RestartCount();

        /// <summary>Fast-path allocations interrupted before their commit and started again (1-boot/machine/boot/entry.S).</summary>
        public static ulong FastPathRestarts => RestartCount();

        [RuntimeImport("osnet_barrier_completion_count"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong BarrierCompletionCount();

        /// <summary>Write barriers the interrupt entry found running and marked the card of (1-boot/machine/boot/entry.S).</summary>
        public static ulong BarrierCompletions => BarrierCompletionCount();

        /// <summary>RhpNewFast's slow path: the context is full, or a stress collection is due.</summary>
        [RuntimeExport("osnet_new_object_slow")]
        private static void* NewObjectSlow(MethodTable* type) => Allocate(type, type->BaseSize, 0);

        [RuntimeExport("RhpNewFinalizable")]
        private static void* NewFinalizable(MethodTable* type)
            => GcEnvironment.Allocate(type, type->BaseSize, 0, type->IsDynamicType ? FinalizeFlag : 0);

        /// <summary>RhpNewArrayFast's (and RhNewString's) slow path: a large array, a full context, a length out of range.</summary>
        [RuntimeExport("osnet_new_array_slow")]
        private static void* NewArraySlow(MethodTable* arrayType, nint length)
        {
            if (length > int.MaxValue)
                Panic.Halt("array length out of range");   // OverflowException once allocation can throw
            return NewArrayCore(arrayType, (int)length, 0);
        }

        /// <summary>An array (or string) that never moves, for runtime callers that validated <paramref name="length"/>.</summary>
        public static void* NewPinnedArray(MethodTable* arrayType, int length) => NewArrayCore(arrayType, length, PinnedObjectHeapFlag);

        /// <summary>Array allocation for runtime callers that already validated <paramref name="length"/> as non-negative.</summary>
        public static void* NewArrayUnchecked(MethodTable* arrayType, int length) => NewArrayCore(arrayType, length, 0);

        /// <summary><c>RhAllocateNewObject</c> and friends: the GC_ALLOC_FLAGS CoreLib asks for (pinned, for instance).</summary>
        public static void* AllocateWithFlags(MethodTable* type, int length, uint flags)
        {
            if (type->HasComponentSize)
                return NewArrayCore(type, length, flags);
            return GcEnvironment.Allocate(type, type->BaseSize, 0, flags & PinnedObjectHeapFlag);
        }

        private static void* NewArrayCore(MethodTable* arrayType, int length, uint flags)
        {
            if (length < 0)
                Panic.Halt("negative array length");   // OverflowException once allocation can throw
            ulong size = arrayType->BaseSize + (ulong)arrayType->ComponentSize * (ulong)length;
            if (size > s_bytes)
                Panic.Halt("array allocation larger than the heap");
            if ((flags & PinnedObjectHeapFlag) != 0)
                return GcEnvironment.Allocate(arrayType, size, length, PinnedObjectHeapFlag);
            return Allocate(arrayType, size, length);
        }

        private static void* Allocate(MethodTable* type, ulong size, int length)
        {
            size = (size + 7) & ~7UL;
            if (size < MinBlockBytes)
                size = MinBlockBytes;
            if (size >= LargeObjectBytes)
                return GcEnvironment.Allocate(type, size, length, LargeObjectHeapFlag);

            ulong flags = SaveFlagsAndDisable();
            GcAllocContext* context = &PerCpu.ReadCurrentThread()->AllocContext;
            ulong obj = context->Pointer;
            if (obj + size <= context->Limit && GcEnvironment.StressCountdown())
            {
                context->Pointer = obj + size;
                *(MethodTable**)obj = type;
                if (type->HasComponentSize)
                    *(int*)(obj + (ulong)sizeof(nint)) = length;
                RestoreFlags(flags);
                if (GcEnvironment.TracingTypes)
                    GcEnvironment.TraceTypedAllocation(type, size);
                return (void*)obj;
            }
            RestoreFlags(flags);
            return GcEnvironment.Allocate(type, size, length, 0);
        }
    }
}

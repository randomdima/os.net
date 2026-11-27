using System.Runtime;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The managed object heap: allocation entry points that ILC-generated code calls (<c>RhpNew*</c>), block
    /// layout, and the free list that <see cref="GarbageCollector"/> refills.
    /// </summary>
    /// <remarks>
    /// <para>One contiguous virtual range, committed on demand. Blocks lie back to back, 8-byte aligned, each
    /// either an object (<c>[header 8][MethodTable* 8][fields...]</c>) or a free block formatted as an object
    /// of <see cref="FreeType"/>. The heap is therefore always walkable by block size.</para>
    /// <para>An object-start bitmap (one bit per 8 bytes) marks where blocks begin, so the collector can map
    /// an interior pointer to its object. Objects never move.</para>
    /// <para>Free blocks keep their free-list link in the header word. Live objects use bit 63 of the header
    /// as the collector's mark bit; the rest of the header stays unused.</para>
    /// <para>Small objects come from a per-CPU allocation context (Tech-Debt R8): a zeroed chunk claimed under the kernel
    /// lock, then bumped with interrupts off and no lock, so a collection, which stops every CPU by IPI, never sees half an
    /// allocation. A collection first turns each context's unused rest into a free block (<see cref="RetireContexts"/>),
    /// which keeps the heap walkable. This is deliberately minimal: upstream's GC brings its own contexts (P7).</para>
    /// </remarks>
    internal static unsafe class GcHeap
    {
        private const ulong ReservedBytes = 1UL << 30;
        private const ulong CommitChunkBytes = 256 * 1024;
        private const ulong ObjectAlignment = 8;

        /// <summary>Bytes before the MethodTable pointer in every object: the object header (sync block word).</summary>
        public const int ObjectHeaderSize = 8;

        /// <summary>Smallest block: header, MethodTable pointer, and one more word (array length or a field).</summary>
        public const ulong MinBlockBytes = 24;

        /// <summary>What an allocation context claims at a time.</summary>
        private const ulong ChunkBytes = 32 * 1024;
        /// <summary>Larger objects skip the contexts.</summary>
        private const ulong ContextObjectLimit = 4 * 1024;

        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        /// <summary>Allocation volume between automatic collections, until live data dominates.</summary>
        private const ulong MinCollectionBudget = 16 * 1024 * 1024;
        private const ulong LowMemoryBytes = 24 * 1024 * 1024;
        private const ulong LowMemoryMinimumGrowth = 2 * 1024 * 1024;

        private static ulong s_start;
        private static ulong s_allocationPointer;
        /// <summary>Highest bump pointer ever reached: memory below it may be dirty after the sweep trims the heap end.</summary>
        private static ulong s_highWater;
        private static ulong s_committedEnd;
        private static ulong* s_startBits;
        private static ulong s_objectCount;

        /// <summary>Free blocks smaller than this are kept in exact-size lists; larger ones in one list.</summary>
        /// <remarks>Every block on the large list can hold a context (<see cref="TakeChunk"/>).</remarks>
        private const ulong SmallBlockLimit = 1024;
        private const int SizeClassCount = (int)(SmallBlockLimit / ObjectAlignment);

        /// <summary>
        /// Free blocks (block addresses, not object references) linked through their header words: one list per
        /// small size (index size / ObjectAlignment) for O(1) reuse, and one list of large blocks to split from.
        /// </summary>
        private static ulong* s_sizeClasses;
        private static ulong s_largeBlocks;
        private static ulong s_allocatedSinceCollection;
        private static ulong s_collectionBudget;
        private static int s_collecting;

        /// <summary>Type of free blocks: an array of bytes, so a block's size is encoded like any array's.</summary>
        private static MethodTable* s_freeType;

        public static ulong Start => s_start;
        public static ulong End => s_allocationPointer;
        public static ulong UsedBytes => s_allocationPointer - s_start;
        public static ulong CommittedBytes => s_committedEnd - s_start;
        public static MethodTable* FreeType => s_freeType;

        /// <remarks>
        /// RyuJIT treats allocation helpers as free of observable side effects and may move a <c>new</c>
        /// across neighbouring calls and loads, so this count is only meaningful around non-inlined code.
        /// </remarks>
        public static ulong ObjectCount
        {
            get
            {
                ulong count = s_objectCount;
                for (int i = 0; i < Scheduler.CpuCount; i++)
                {
                    PerCpu* cpu = Scheduler.CpuAt(i);
                    if (cpu != null)
                        count += System.Threading.Volatile.Read(ref cpu->AllocObjects);
                }
                return count;
            }
        }

        /// <summary>Bytes allocated since the last collection (blocks, including headers).</summary>
        public static ulong AllocatedSinceCollection => s_allocatedSinceCollection;

        public static void Initialize()
        {
            s_start = KernelAddressSpace.ReserveRange(ReservedBytes);
            s_allocationPointer = s_start;
            s_highWater = s_start;
            s_committedEnd = s_start;
            s_startBits = (ulong*)KernelAddressSpace.ReserveRange(ReservedBytes / ObjectAlignment / 8);
            s_collectionBudget = MinCollectionBudget;
            s_sizeClasses = (ulong*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateZeroedFrame());   // SizeClassCount words

            // Shaped like a byte[] type: component size 1, base size = header + MethodTable* + length + padding.
            ulong page = PhysicalMemory.ToVirtual(PhysicalMemory.AllocateZeroedFrame());
            s_freeType = (MethodTable*)(page + 64);
            *(uint*)s_freeType = 0x8000_0000u | 1;                     // HasComponentSize, ComponentSize = 1
            *((uint*)s_freeType + 1) = (uint)MinBlockBytes;            // BaseSize
        }

        // ---- block geometry ----

        /// <summary>Size in bytes of the block holding the object at <paramref name="obj"/> (the MethodTable slot).</summary>
        public static ulong BlockSize(void* obj)
        {
            MethodTable* type = *(MethodTable**)obj;
            ulong size = type->BaseSize;
            if (type->HasComponentSize)
                size += (ulong)type->ComponentSize * *(uint*)((byte*)obj + sizeof(nint));
            return (size + ObjectAlignment - 1) & ~(ObjectAlignment - 1);
        }

        public static bool IsFree(void* obj) => *(MethodTable**)obj == s_freeType;

        public static ulong* Header(void* obj) => (ulong*)((byte*)obj - ObjectHeaderSize);

        /// <summary>The object whose block contains <paramref name="address"/>, or null (outside the heap, or in a free block).</summary>
        public static void* FindObject(ulong address)
        {
            if (address < s_start || address >= s_allocationPointer)
                return null;
            ulong index = (address - s_start) / ObjectAlignment;
            ulong word = index / 64;
            ulong bits = s_startBits[word] & (ulong.MaxValue >> (int)(63 - index % 64));
            while (bits == 0)
            {
                if (word == 0)
                    return null;
                bits = s_startBits[--word];
            }
            ulong block = s_start + (word * 64 + (ulong)System.Numerics.BitOperations.Log2(bits)) * ObjectAlignment;
            void* obj = (void*)(block + ObjectHeaderSize);
            if (IsFree(obj) || address >= block + BlockSize(obj))
                return null;
            return obj;
        }

        /// <remarks>Atomic: CPUs bumping their contexts set bits in shared words.</remarks>
        public static void SetBlockStart(ulong block) =>
            System.Threading.Interlocked.Or(ref s_startBits[(block - s_start) / ObjectAlignment / 64], 1UL << (int)((block - s_start) / ObjectAlignment % 64));

        public static void ClearBlockStart(ulong block) =>
            s_startBits[(block - s_start) / ObjectAlignment / 64] &= ~(1UL << (int)((block - s_start) / ObjectAlignment % 64));

        // ---- free list (rebuilt by the collector's sweep) ----

        public static void ResetFreeList()
        {
            for (int i = 0; i < SizeClassCount; i++)
                s_sizeClasses[i] = 0;
            s_largeBlocks = 0;
        }

        /// <summary>Formats <c>[block, block + size)</c> as a free block and puts it on its list.</summary>
        public static void AddFreeBlock(ulong block, ulong size)
        {
            void* obj = (void*)(block + ObjectHeaderSize);
            *(MethodTable**)obj = s_freeType;
            *(uint*)((byte*)obj + sizeof(nint)) = (uint)(size - MinBlockBytes);
            ref ulong head = ref size < SmallBlockLimit ? ref s_sizeClasses[size / ObjectAlignment] : ref s_largeBlocks;
            *(ulong*)block = head;
            head = block;
        }

        /// <summary>Gives back the tail of the heap: everything from <paramref name="block"/> to the bump pointer is free.</summary>
        public static void TrimEnd(ulong block) => s_allocationPointer = block;

        public static void OnCollectionFinished(ulong liveBytes, ulong liveObjects)
        {
            s_allocatedSinceCollection = 0;
            s_collectionBudget = liveBytes > MinCollectionBudget ? liveBytes : MinCollectionBudget;
            s_objectCount = liveObjects;
            for (int i = 0; i < Scheduler.CpuCount; i++)
            {
                PerCpu* cpu = Scheduler.CpuAt(i);
                if (cpu != null)
                    cpu->AllocObjects = 0;
            }
        }

        /// <summary>
        /// With every other CPU stopped and the kernel lock held: each CPU's unused context rest becomes a free block, and
        /// the contexts start over empty.
        /// </summary>
        public static void RetireContexts()
        {
            for (int i = 0; i < Scheduler.CpuCount; i++)
            {
                PerCpu* cpu = Scheduler.CpuAt(i);
                if (cpu != null)
                    Retire(cpu);
            }
        }

        private static void Retire(PerCpu* cpu)
        {
            if (cpu->AllocChunkEnd != 0)
            {
                SetBlockStart(cpu->AllocPointer);
                AddFreeBlock(cpu->AllocPointer, cpu->AllocChunkEnd - cpu->AllocPointer);
            }
            cpu->AllocPointer = cpu->AllocLimit = cpu->AllocChunkEnd = 0;
        }

        // ---- allocation ----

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
                Panic.Halt("negative array length");   // OverflowException once allocation can throw
            ulong size = arrayType->BaseSize + (ulong)arrayType->ComponentSize * (ulong)length;
            if (size > ReservedBytes)
                Panic.Halt("array allocation larger than the heap");
            return Allocate(arrayType, size, length);
        }

        /// <summary>
        /// The budget since the last collection is spent, or physical memory runs low with enough allocated since
        /// to be worth reclaiming (growing the heap would then exhaust memory rather than reuse garbage).
        /// </summary>
        private static bool NeedsCollection(ulong size)
            => s_allocatedSinceCollection + size > s_collectionBudget
               || (PhysicalMemory.FreeBytes < LowMemoryBytes && s_allocatedSinceCollection > LowMemoryMinimumGrowth);

        /// <returns>The object reference: the address of its MethodTable pointer, just after the header.</returns>
        private static void* Allocate(MethodTable* type, ulong size, int length)
        {
            size = (size + ObjectAlignment - 1) & ~(ObjectAlignment - 1);
            if (size < MinBlockBytes)
                size = MinBlockBytes;

            if (size <= ContextObjectLimit)
            {
                ulong flags = SaveFlagsAndDisable();
                PerCpu* cpu = PerCpu.This;
                ulong block = cpu->AllocPointer;
                if (block + size <= cpu->AllocLimit && block != 0)
                {
                    cpu->AllocPointer = block + size;
                    cpu->AllocObjects++;
                    void* obj = Format(block, type, length);
                    RestoreFlags(flags);
                    return obj;
                }
                RestoreFlags(flags);
            }
            return AllocateSlow(type, size, length);
        }

        private static void* Format(ulong block, MethodTable* type, int length)
        {
            SetBlockStart(block);
            void* obj = (void*)(block + ObjectHeaderSize);
            *(MethodTable**)obj = type;
            if (type->HasComponentSize)
                *(int*)((byte*)obj + sizeof(nint)) = length;
            return obj;
        }

        /// <summary>
        /// Collects if the budget is spent, then gives a small object a fresh context chunk, zeroed outside the lock, and a
        /// large one a block of its own.
        /// </summary>
        private static void* AllocateSlow(MethodTable* type, ulong size, int length)
        {
            if (Interrupts.InHandler)
                Panic.Halt("managed allocation inside an interrupt handler");

            ulong claim = size <= ContextObjectLimit ? ChunkBytes : size;
            if (NeedsCollection(claim) && GarbageCollector.CanCollect
                && System.Threading.Interlocked.CompareExchange(ref s_collecting, 1, 0) == 0)
            {
                GarbageCollector.Collect();
                System.Threading.Volatile.Write(ref s_collecting, 0);
            }

            InterruptGuard guard = InterruptGuard.Enter();
            if (size > ContextObjectLimit)
            {
                ulong large = TakeBlock(size, zero: true);
                s_objectCount++;
                s_allocatedSinceCollection += size;
                void* obj = Format(large, type, length);
                guard.Exit();
                return obj;
            }

            // Interrupts stay off from here to the end, so no collection starts before the chunk is a context again.
            PerCpu* cpu = PerCpu.This;
            Retire(cpu);
            bool dirty;
            ulong chunk = TakeChunk(size, out ulong chunkBytes, out dirty);
            s_allocatedSinceCollection += chunkBytes;
            KernelLock.Release();
            if (dirty)
                MemoryOps.Zero((byte*)chunk, (nuint)chunkBytes);
            cpu->AllocChunkEnd = chunk + chunkBytes;
            cpu->AllocLimit = cpu->AllocChunkEnd - MinBlockBytes;
            cpu->AllocPointer = chunk + size;
            cpu->AllocObjects++;
            void* first = Format(chunk, type, length);
            KernelLock.Acquire();
            guard.Exit();
            return first;
        }

        /// <summary>
        /// A context's chunk for a first object of <paramref name="size"/> bytes: the first large free block that holds it
        /// and a free block after it (at most <see cref="ChunkBytes"/> of the block), so the holes collections leave are
        /// bumped through; else <see cref="ChunkBytes"/> from the bump pointer. <paramref name="dirty"/> if it needs zeroing.
        /// </summary>
        private static ulong TakeChunk(ulong size, out ulong bytes, out bool dirty)
        {
            ulong previous = 0;
            for (ulong block = s_largeBlocks; block != 0; previous = block, block = *(ulong*)block)
            {
                bytes = BlockSize((void*)(block + ObjectHeaderSize));
                if (bytes < size + MinBlockBytes)
                    continue;
                if (previous == 0)
                    s_largeBlocks = *(ulong*)block;
                else
                    *(ulong*)previous = *(ulong*)block;
                if (bytes >= ChunkBytes + SmallBlockLimit)
                {
                    SetBlockStart(block + ChunkBytes);
                    AddFreeBlock(block + ChunkBytes, bytes - ChunkBytes);
                    bytes = ChunkBytes;
                }
                dirty = true;
                return block;
            }
            bytes = ChunkBytes;
            return BumpBlock(ChunkBytes, out dirty);
        }

        private static ulong TakeBlock(ulong size, bool zero)
        {
            ulong block = TakeFromFreeList(size, zero);
            if (block != 0)
                return block;
            block = BumpBlock(size, out bool dirty);
            if (dirty && zero)
                MemoryOps.Zero((byte*)block, (nuint)size);
            return block;
        }

        /// <summary>Takes <paramref name="size"/> bytes from the bump pointer; <paramref name="dirty"/> if any lies below the high water.</summary>
        private static ulong BumpBlock(ulong size, out bool dirty)
        {
            ulong block = s_allocationPointer;
            ulong end = block + size;
            if (end > s_committedEnd)
                Commit(end);
            dirty = block < s_highWater;
            if (end > s_highWater)
                s_highWater = end;
            s_allocationPointer = end;
            return block;
        }

        /// <summary>
        /// A zeroed free block of exactly <paramref name="size"/> bytes, or 0: the head of its size class, else a
        /// piece of a large block (first fit; the remainder goes back on its list).
        /// </summary>
        private static ulong TakeFromFreeList(ulong size, bool zero)
        {
            ulong block;
            if (size < SmallBlockLimit && (block = s_sizeClasses[size / ObjectAlignment]) != 0)
            {
                s_sizeClasses[size / ObjectAlignment] = *(ulong*)block;
                if (zero)
                    MemoryOps.Zero((byte*)block, (nuint)size);
                return block;
            }

            ulong previous = 0;
            for (block = s_largeBlocks; block != 0; previous = block, block = *(ulong*)block)
            {
                ulong blockSize = BlockSize((void*)(block + ObjectHeaderSize));
                if (blockSize != size && blockSize < size + MinBlockBytes)
                    continue;
                ulong next = *(ulong*)block;
                if (previous == 0)
                    s_largeBlocks = next;
                else
                    *(ulong*)previous = next;
                if (blockSize != size)
                {
                    ulong rest = block + size;
                    SetBlockStart(rest);
                    AddFreeBlock(rest, blockSize - size);
                }
                if (zero)
                    MemoryOps.Zero((byte*)block, (nuint)size);
                return block;
            }
            return 0;
        }

        private static void Commit(ulong required)
        {
            if (required > s_start + ReservedBytes)
                Panic.Halt("managed heap exhausted");
            PageTables* tables = KernelAddressSpace.Tables;
            while (s_committedEnd < required)
            {
                ulong chunkEnd = s_committedEnd + CommitChunkBytes;
                KernelAddressSpace.Commit(s_committedEnd, chunkEnd);

                // Object-start bitmap pages covering the new chunk.
                ulong bitsStart = PhysicalMemory.AlignDown((ulong)s_startBits + (s_committedEnd - s_start) / ObjectAlignment / 8, PageTables.Size4K);
                ulong bitsEnd = (ulong)s_startBits + (chunkEnd - s_start) / ObjectAlignment / 8;
                for (ulong page = bitsStart; page < bitsEnd; page += PageTables.Size4K)
                {
                    if (tables->Translate(page) == ulong.MaxValue)
                        tables->Map4K(page, PhysicalMemory.AllocateZeroedFrame(), PageFlags.Writable);
                }
                s_committedEnd = chunkEnd;
            }
        }

        /// <summary>Checks the heap's structural invariants with every other CPU stopped; returns the first violation, or null.</summary>
        public static string Verify()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            Smp.StopOthers();
            RetireContexts();
            string problem = VerifyStopped();
            Smp.ResumeOthers();
            guard.Exit();
            return problem;
        }

        private static string VerifyStopped()
        {
            ulong block = s_start;
            while (block < s_allocationPointer)
            {
                void* obj = (void*)(block + ObjectHeaderSize);
                if ((s_startBits[(block - s_start) / ObjectAlignment / 64] & (1UL << (int)((block - s_start) / ObjectAlignment % 64))) == 0)
                    return "block start bit missing";
                if (*(MethodTable**)obj == null)
                    return "block without a type";
                ulong size = BlockSize(obj);
                if (size < MinBlockBytes || block + size > s_allocationPointer)
                    return "block size out of range";
                if (!IsFree(obj) && (*Header(obj) & GarbageCollector.MarkBit) != 0)
                    return "mark bit left set";
                block += size;
            }
            return block == s_allocationPointer ? null : "heap walk overran the bump pointer";
        }
    }
}

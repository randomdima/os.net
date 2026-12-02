using System.Numerics;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Memory
{
    /// <summary>
    /// Unmanaged allocations (CoreLib's NativeMemory, OS-ABI malloc, runtime structures): a two-level segregated fit
    /// (TLSF) over a reserved range committed on demand, with free blocks coalesced at once.
    /// </summary>
    /// <remarks>
    /// <para>Every block has a 16-byte header: its size, which includes the header and is a multiple of 16, with
    /// <see cref="FreeFlag"/> and <see cref="PreviousFreeFlag"/> in its low bits, then the size of the block before it,
    /// valid while that one is free. Payloads are 16-byte aligned. A free block keeps its list links in its payload.</para>
    /// <para>Free blocks sit in lists by size: 16 classes per power of two (16-byte steps below 256 bytes), found through
    /// two bitmaps, so allocating and freeing cost the same however many blocks are free (Tech-Debt R34). Allocation
    /// takes the first block of the size's own list if it fits, else the first list whose every block fits. The block
    /// that ends at the range's end is never free: freeing it moves the end back instead.</para>
    /// <para>The range is near the kernel image, with the JIT code heap: NativeAOT's runtime data structures hold 32-bit
    /// relative pointers between MethodTables, LSDAs, reflection tables and code, all of which live in one of these.</para>
    /// <para>Frames go back to the reserve beside the GC heap in <see cref="Trim"/>, not on every free (a JIT compilation
    /// frees its arenas each time): a free block of at least <see cref="TrimBytes"/> loses the pages wholly inside it past
    /// its links (its interior), and the range's end above the last block moves down. A free block whose interior may lack
    /// pages carries <see cref="UnmappedFlag"/>, and taking it maps them again; <see cref="TrimmedFlag"/> says none is
    /// left, so the next trim skips it. Allocated blocks, and every free block's header and links, are always mapped.</para>
    /// </remarks>
    internal static unsafe class NativeHeap
    {
        private const ulong ReservedBytes = 256UL * 1024 * 1024;
        private const ulong HeaderBytes = 16;
        private const ulong Granule = 16;
        private const ulong MinBlockBytes = HeaderBytes + 2 * sizeof(ulong);
        private const ulong CommitChunkBytes = 64 * 1024;
        private const ulong PageBytes = PageTables.Size4K;
        /// <summary>The smallest free block, or unused end of the range, that <see cref="Trim"/> gives back.</summary>
        public const ulong TrimBytes = 256 * 1024;

        private const ulong FreeFlag = 1;
        private const ulong PreviousFreeFlag = 2;
        private const ulong UnmappedFlag = 4;
        private const ulong TrimmedFlag = 8;
        private const ulong InteriorFlags = UnmappedFlag | TrimmedFlag;
        private const ulong FlagMask = Granule - 1;

        /// <summary>Second-level classes per power of two (log2), and the first size split by power of two.</summary>
        private const int ClassBits = 4;
        private const ulong SmallBytes = Granule << ClassBits;
        private const int SmallShift = 8;               // log2(SmallBytes)
        private const int FirstLevels = 28 - SmallShift + 2;

        private struct Block
        {
            public ulong SizeAndFlags;
            public ulong PreviousSize;
            public Block* NextFree;
            public Block* PreviousFree;
        }

        /// <summary>Inline tables, so the heap needs no class constructor (it serves the GC's and the JIT's own allocations).</summary>
        private struct FreeLists
        {
            public uint FirstLevelMap;
            public fixed ushort SecondLevelMaps[FirstLevels];
            public fixed ulong Heads[FirstLevels << ClassBits];
        }

        private static ulong s_start;
        private static ulong s_end;
        private static ulong s_committedEnd;
        private static FreeLists s_lists;
        private static ulong s_used;
        private static ulong s_mapped;

        /// <summary>Bytes in allocated blocks, headers included.</summary>
        public static ulong UsedBytes => System.Threading.Volatile.Read(ref s_used);

        /// <summary>Bytes backed by frames, in blocks and above the last one.</summary>
        public static ulong MappedBytes => System.Threading.Volatile.Read(ref s_mapped);

        /// <summary>The size of the block <paramref name="pointer"/> starts, header included.</summary>
        public static ulong SizeOf(void* pointer) => pointer == null ? 0 : *(ulong*)((ulong)pointer - HeaderBytes) & ~FlagMask;

        public static void Initialize()
        {
            s_start = KernelAddressSpace.ReserveNearKernel(ReservedBytes);
            s_end = s_start;
            s_committedEnd = s_start;
        }

        public static void* Allocate(ulong bytes)
        {
            ulong size = ((bytes + Granule - 1) & ~(Granule - 1)) + HeaderBytes;
            if (size < MinBlockBytes)
                size = MinBlockBytes;
            InterruptGuard guard = InterruptGuard.Enter();
            Block* block = TakeFree(size);
            if (block == null)
            {
                block = (Block*)s_end;
                ulong end = s_end + size;
                if (end > s_start + ReservedBytes)
                {
                    guard.Exit();
                    return null;
                }
                while (s_committedEnd < end)
                {
                    KernelAddressSpace.Commit(s_committedEnd, s_committedEnd + CommitChunkBytes);
                    s_committedEnd += CommitChunkBytes;
                    s_mapped += CommitChunkBytes;
                }
                s_end = end;
                block->SizeAndFlags = size;         // the block before it is never free (see remarks)
            }
            s_used += block->SizeAndFlags & ~FlagMask;
            guard.Exit();
            return (byte*)block + HeaderBytes;
        }

        public static void* AllocateZeroed(ulong bytes)
        {
            byte* p = (byte*)Allocate(bytes);
            if (p != null)
                Runtime.MemoryOps.Zero(p, (nuint)bytes);
            return p;
        }

        /// <summary>Over-allocates and keeps the original pointer just below the payload (for any alignment, so <see cref="FreeAligned"/> needs none).</summary>
        public static void* AllocateAligned(ulong alignment, ulong bytes)
        {
            if (alignment < sizeof(ulong))
                alignment = sizeof(ulong);
            byte* raw = (byte*)Allocate(bytes + alignment + sizeof(ulong));
            if (raw == null)
                return null;
            ulong aligned = ((ulong)raw + sizeof(ulong) + alignment - 1) & ~(alignment - 1);
            ((ulong*)aligned)[-1] = (ulong)raw;
            return (void*)aligned;
        }

        public static void FreeAligned(void* pointer)
        {
            if (pointer != null)
                Free((void*)((ulong*)pointer)[-1]);
        }

        public static void Free(void* pointer)
        {
            if (pointer == null)
                return;
            var block = (Block*)((ulong)pointer - HeaderBytes);
            InterruptGuard guard = InterruptGuard.Enter();
            ulong header = block->SizeAndFlags;
            ulong size = header & ~FlagMask;
            if ((ulong)block < s_start || (ulong)block + size > s_end || size < MinBlockBytes || (header & FreeFlag) != 0)
                Panic.Halt("NativeHeap.Free of a pointer it did not allocate");
            s_used -= size;

            // The merged block's interior may lack pages if a neighbour's did; it is not trimmed, the freed block is mapped.
            ulong unmapped = 0;
            var next = (Block*)((ulong)block + size);
            if ((ulong)next < s_end && (next->SizeAndFlags & FreeFlag) != 0)
            {
                Unlink(next);
                unmapped |= next->SizeAndFlags & UnmappedFlag;
                size += next->SizeAndFlags & ~FlagMask;
            }
            if ((header & PreviousFreeFlag) != 0)
            {
                var previous = (Block*)((ulong)block - block->PreviousSize);
                Unlink(previous);
                unmapped |= previous->SizeAndFlags & UnmappedFlag;
                size += block->PreviousSize;
                block = previous;
            }
            if ((ulong)block + size == s_end)
            {
                s_end = (ulong)block;
                if (unmapped != 0)
                    DecommitEnd();                      // growing at the end takes everything below the committed end as mapped
            }
            else
            {
                Insert(block, size, unmapped);
            }
            guard.Exit();
        }

        /// <summary>
        /// Gives the frames of large free blocks' interiors, and of the range's unused end, back to the physical allocator;
        /// returns how many bytes. Called when much was freed at once: a context's reclaim.
        /// </summary>
        public static ulong Trim()
        {
            ulong pages = 0;
            InterruptGuard guard = InterruptGuard.Enter();
            Classify(TrimBytes, out int firstLevel, out _);
            for (int first = firstLevel; first < FirstLevels; first++)
            {
                for (int second = 0; second < 1 << ClassBits; second++)
                {
                    for (var block = (Block*)Heads()[(first << ClassBits) + second]; block != null; block = block->NextFree)
                    {
                        ulong size = block->SizeAndFlags & ~FlagMask;
                        if (size < TrimBytes || (block->SizeAndFlags & TrimmedFlag) != 0)
                            continue;
                        ulong start = InteriorStart(block), end = InteriorEnd(block, size);
                        if (start < end)
                            pages += Decommit(start, end);
                        block->SizeAndFlags |= InteriorFlags;
                    }
                }
            }
            if (s_committedEnd - PhysicalMemory.AlignUp(s_end, PageBytes) >= TrimBytes)
                pages += DecommitEnd();
            guard.Exit();
            return pages * PageBytes;
        }

        /// <summary>Unmaps the range above <see cref="s_end"/>; returns how many pages were mapped. Under the guard.</summary>
        private static ulong DecommitEnd()
        {
            ulong end = PhysicalMemory.AlignUp(s_end, PageBytes);
            ulong pages = Decommit(end, s_committedEnd);
            s_committedEnd = end;
            return pages;
        }

        private static ulong Decommit(ulong start, ulong end)
        {
            ulong pages = (ulong)KernelAddressSpace.Decommit(start, end);
            s_mapped -= pages * PageBytes;
            return pages;
        }

        /// <summary>The first page a free block may lack: past its header and links, which stay mapped.</summary>
        private static ulong InteriorStart(Block* block) => PhysicalMemory.AlignUp((ulong)block + MinBlockBytes, PageBytes);

        /// <summary>The end of its last whole page; the page after holds the next block's header.</summary>
        private static ulong InteriorEnd(Block* block, ulong size) => PhysicalMemory.AlignDown((ulong)block + size, PageBytes);

        /// <summary>Maps fresh frames where [<paramref name="start"/>, <paramref name="end"/>) has none. Under the guard.</summary>
        private static void MapMissing(ulong start, ulong end)
        {
            PageTables* tables = KernelAddressSpace.Tables;
            for (ulong page = start; page < end; page += PageBytes)
            {
                if (tables->Translate(page) == ulong.MaxValue)
                {
                    tables->Map4K(page, PhysicalMemory.AllocateZeroedFrame(), PageFlags.Writable);
                    s_mapped += PageBytes;
                }
            }
        }

        /// <summary>Marks <paramref name="block"/> free, files it under its size and tells the block after it.</summary>
        private static void Insert(Block* block, ulong size, ulong interior)
        {
            block->SizeAndFlags = size | FreeFlag | interior;      // a free block's neighbours are never free: they would have merged
            var next = (Block*)((ulong)block + size);
            next->SizeAndFlags |= PreviousFreeFlag;
            next->PreviousSize = size;

            Classify(size, out int first, out int second);
            ulong* head = &((ulong*)Heads())[(first << ClassBits) + second];
            block->PreviousFree = null;
            block->NextFree = (Block*)*head;
            if (block->NextFree != null)
                block->NextFree->PreviousFree = block;
            *head = (ulong)block;
            s_lists.FirstLevelMap |= 1u << first;
            SecondLevelMaps()[first] |= (ushort)(1 << second);
        }

        private static void Unlink(Block* block)
        {
            Classify(block->SizeAndFlags & ~FlagMask, out int first, out int second);
            if (block->NextFree != null)
                block->NextFree->PreviousFree = block->PreviousFree;
            if (block->PreviousFree != null)
            {
                block->PreviousFree->NextFree = block->NextFree;
                return;
            }
            ulong* head = &((ulong*)Heads())[(first << ClassBits) + second];
            *head = (ulong)block->NextFree;
            if (*head == 0)
            {
                SecondLevelMaps()[first] &= (ushort)~(1 << second);
                if (SecondLevelMaps()[first] == 0)
                    s_lists.FirstLevelMap &= ~(1u << first);
            }
        }

        /// <summary>A free block of at least <paramref name="size"/> bytes, unlinked and marked used, split if worth it; or null.</summary>
        private static Block* TakeFree(ulong size)
        {
            Classify(size, out int first, out int second);
            if (first >= FirstLevels)
                return null;
            var block = (Block*)((ulong*)Heads())[(first << ClassBits) + second];
            if (block == null || (block->SizeAndFlags & ~FlagMask) < size)
            {
                // The next class up, where every block fits.
                ulong rounded = size;
                if (size >= SmallBytes)
                    rounded += (1UL << (BitOperations.Log2(size) - ClassBits)) - 1;
                Classify(rounded, out first, out second);
                if (first >= FirstLevels)
                    return null;
                uint secondMap = SecondLevelMaps()[first] & (~0u << second);
                if (secondMap == 0)
                {
                    uint firstMap = s_lists.FirstLevelMap & (first + 1 < 32 ? ~0u << (first + 1) : 0);
                    if (firstMap == 0)
                        return null;
                    first = BitOperations.TrailingZeroCount(firstMap);
                    secondMap = SecondLevelMaps()[first];
                }
                second = BitOperations.TrailingZeroCount(secondMap);
                block = (Block*)((ulong*)Heads())[(first << ClassBits) + second];
            }
            Unlink(block);

            ulong available = block->SizeAndFlags & ~FlagMask;
            ulong interior = block->SizeAndFlags & InteriorFlags;
            var next = (Block*)((ulong)block + available);
            bool split = available - size >= MinBlockBytes;
            if (interior != 0)
            {
                // The block, and the remainder's header and links; the remainder's own interior stays as it was.
                ulong end = InteriorEnd(block, available);
                ulong needed = PhysicalMemory.AlignUp((ulong)block + size + MinBlockBytes, PageBytes);
                MapMissing(InteriorStart(block), split && needed < end ? needed : end);
            }
            if (split)
            {
                block->SizeAndFlags = size;
                Insert((Block*)((ulong)block + size), available - size, interior);
            }
            else
            {
                block->SizeAndFlags = available;
                next->SizeAndFlags &= ~PreviousFreeFlag;
            }
            return block;
        }

        /// <summary>The free list for blocks of <paramref name="size"/> bytes: below 256 one per 16 bytes, then 16 per power of two.</summary>
        private static void Classify(ulong size, out int first, out int second)
        {
            if (size < SmallBytes)
            {
                first = 0;
                second = (int)(size / Granule);
                return;
            }
            int log = BitOperations.Log2(size);
            first = log - SmallShift + 1;
            second = (int)(size >> (log - ClassBits)) & ((1 << ClassBits) - 1);
        }

        private static ushort* SecondLevelMaps()
        {
            fixed (ushort* maps = s_lists.SecondLevelMaps)
                return maps;
        }

        private static ulong* Heads()
        {
            fixed (ulong* heads = s_lists.Heads)
                return heads;
        }
    }
}

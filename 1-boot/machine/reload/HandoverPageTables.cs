namespace OsNet.Kernel.Reload
{
    /// <summary>
    /// Physically contiguous memory the handover's structures are carved from, reached through <see cref="Window"/>: the
    /// HHDM in the nucleus, a block of host memory in the unit tests. Allocations are zeroed (the memory starts zeroed).
    /// </summary>
    internal unsafe struct HandoverArena
    {
        public byte* Window;
        public ulong Physical;
        public ulong Size;
        public ulong Used;

        public HandoverArena(byte* window, ulong physical, ulong size)
        {
            Window = window;
            Physical = physical;
            Size = size;
            Used = 0;
        }

        /// <returns>The physical address of <paramref name="bytes"/> bytes aligned to <paramref name="alignment"/>; 0 when the arena is full.</returns>
        public ulong Allocate(ulong bytes, ulong alignment = 16)
        {
            ulong at = (Physical + Used + alignment - 1) & ~(alignment - 1);
            if (at + bytes > Physical + Size)
                return 0;
            Used = at + bytes - Physical;
            return at;
        }

        public byte* At(ulong physical) => Window + (physical - Physical);
    }

    /// <summary>What a mapping allows, as Limine gives it: read always, write and execute per range, and the framebuffer write-combining.</summary>
    [System.Flags]
    internal enum HandoverAccess
    {
        Read = 0,
        Write = 1,
        Execute = 2,
        WriteCombining = 4,
    }

    /// <summary>
    /// The 4-level page tables a reloaded nucleus starts on, built in a <see cref="HandoverArena"/>. Pure logic, shared with
    /// the host unit tests.
    /// </summary>
    /// <remarks>
    /// Each range is mapped with the largest pages its alignment allows (1 GiB where the CPU has them, 2 MiB, 4 KiB). A page
    /// already mapped is left alone: HHDM ranges that round to a shared 4 KiB page overlap, as Limine's do. Leaf entries
    /// select the PAT entry Limine programs: index 0 (WB) normally, index 5 (WC) for the framebuffer; tables above the
    /// leaves allow everything.
    /// </remarks>
    internal unsafe struct HandoverPageTables
    {
        public const ulong Size4K = 4096, Size2M = 2UL << 20, Size1G = 1UL << 30;

        private const ulong Present = 1, Writable = 2, WriteThrough = 8, Large = 0x80;
        private const ulong PatLarge = 1UL << 12, Pat4K = 0x80;
        private const ulong NoExecute = 1UL << 63;
        private const ulong AddressMask = 0x000F_FFFF_FFFF_F000;

        private readonly HandoverArena* _arena;
        private readonly bool _gigabytePages;
        private readonly bool _noExecute;

        public ulong Root { get; }

        /// <returns>Tables with an empty root; <see cref="Root"/> is 0 when the arena had no room.</returns>
        public HandoverPageTables(HandoverArena* arena, bool gigabytePages, bool noExecute)
        {
            _arena = arena;
            _gigabytePages = gigabytePages;
            _noExecute = noExecute;
            Root = arena->Allocate(Size4K, Size4K);
        }

        /// <summary>Maps [<paramref name="virtualAddress"/>, +<paramref name="bytes"/>) to <paramref name="physical"/>, page-rounded outwards.</summary>
        /// <returns>False when the arena ran out of room for tables.</returns>
        public bool Map(ulong virtualAddress, ulong physical, ulong bytes, HandoverAccess access)
        {
            ulong offset = virtualAddress & (Size4K - 1);
            if ((physical & (Size4K - 1)) != offset)
                return false;
            ulong va = virtualAddress - offset, pa = physical - offset;
            ulong end = (virtualAddress + bytes + Size4K - 1) & ~(Size4K - 1);
            while (va < end)
            {
                ulong remaining = end - va;
                int level = 0;
                if (_gigabytePages && remaining >= Size1G && (va & (Size1G - 1)) == 0 && (pa & (Size1G - 1)) == 0)
                    level = 2;
                else if (remaining >= Size2M && (va & (Size2M - 1)) == 0 && (pa & (Size2M - 1)) == 0)
                    level = 1;
                ulong* slot = Walk(va, level, out ulong covered);
                if (slot == null)
                {
                    if (covered == 0)
                        return false;
                    ulong skip = covered - (va & (covered - 1));       // inside a larger page mapped before
                    va += skip;
                    pa += skip;
                    continue;
                }
                ulong size = level == 2 ? Size1G : level == 1 ? Size2M : Size4K;
                if ((*slot & Present) != 0)
                {
                    if (level > 0 && (*slot & Large) == 0)
                    {
                        // A table below: some of this range is mapped in smaller pages; finish it a level down.
                        if (!MapBelow(va, pa, size, level, access))
                            return false;
                    }
                }
                else
                {
                    *slot = pa | Leaf(level, access);
                }
                va += size;
                pa += size;
            }
            return true;
        }

        /// <summary>The physical address <paramref name="virtualAddress"/> maps to, or <see cref="ulong.MaxValue"/>.</summary>
        public ulong Translate(ulong virtualAddress) => Translate(virtualAddress, out _);

        /// <summary>As <see cref="Translate(ulong)"/>, with the leaf entry that maps it (0 if none).</summary>
        public ulong Translate(ulong virtualAddress, out ulong leaf)
        {
            ulong table = Root;
            leaf = 0;
            for (int level = 3; level >= 0; level--)
            {
                ulong entry = ((ulong*)_arena->At(table))[Index(virtualAddress, level)];
                if ((entry & Present) == 0)
                    return ulong.MaxValue;
                if (level == 0 || (entry & Large) != 0)
                {
                    ulong pageMask = level == 2 ? Size1G - 1 : level == 1 ? Size2M - 1 : Size4K - 1;
                    leaf = entry;
                    return (entry & AddressMask & ~pageMask) + (virtualAddress & pageMask);
                }
                table = entry & AddressMask;
            }
            return ulong.MaxValue;
        }

        private bool MapBelow(ulong va, ulong pa, ulong size, int level, HandoverAccess access)
        {
            ulong step = level == 2 ? Size2M : Size4K;
            for (ulong done = 0; done < size; done += step)
            {
                ulong* slot = Walk(va + done, level - 1, out _);
                if (slot == null)
                    return false;
                if ((*slot & Present) == 0)
                    *slot = (pa + done) | Leaf(level - 1, access);
                else if (level - 1 > 0 && (*slot & Large) == 0 && !MapBelow(va + done, pa + done, step, level - 1, access))
                    return false;
            }
            return true;
        }

        private ulong Leaf(int level, HandoverAccess access)
        {
            ulong entry = Present;
            if ((access & HandoverAccess.Write) != 0)
                entry |= Writable;
            if ((access & HandoverAccess.Execute) == 0 && _noExecute)
                entry |= NoExecute;
            if ((access & HandoverAccess.WriteCombining) != 0)
                entry |= WriteThrough | (level == 0 ? Pat4K : PatLarge);     // PAT index 5
            if (level > 0)
                entry |= Large;
            return entry;
        }

        /// <summary>
        /// The entry for <paramref name="va"/> at <paramref name="level"/> (0: 4 KiB page), creating tables above it. Null
        /// when a larger page above already maps it (<paramref name="covered"/> is that page's size) or the arena is full
        /// (<paramref name="covered"/> is 0).
        /// </summary>
        private ulong* Walk(ulong va, int level, out ulong covered)
        {
            covered = 0;
            ulong table = Root;
            for (int at = 3; at > level; at--)
            {
                var entries = (ulong*)_arena->At(table);
                ulong* entry = &entries[Index(va, at)];
                if ((*entry & Present) == 0)
                {
                    ulong next = _arena->Allocate(Size4K, Size4K);
                    if (next == 0)
                        return null;
                    *entry = next | Present | Writable;
                }
                else if ((*entry & Large) != 0)
                {
                    covered = at == 2 ? Size1G : Size2M;
                    return null;
                }
                table = *entry & AddressMask;
            }
            return &((ulong*)_arena->At(table))[Index(va, level)];
        }

        private static ulong Index(ulong va, int level) => (va >> (12 + 9 * level)) & 0x1FF;
    }
}

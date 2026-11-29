using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Memory
{
    [System.Flags]
    internal enum PageFlags : ulong
    {
        None = 0,
        Writable = 1UL << 1,
        Executable = 1UL << 62,     // software-only: absence maps to the NX bit
        Global = 1UL << 8,
    }

    /// <summary>Memory types selectable through the PAT layout Limine programs (PAT0 WB, PAT3 UC, PAT5 WC).</summary>
    internal enum CacheMode
    {
        WriteBack,
        Uncached,
        WriteCombining,
    }

    /// <summary>A 4-level x86_64 page-table hierarchy, edited through the HHDM.</summary>
    internal unsafe struct PageTables
    {
        public const ulong Size4K = 4096;
        public const ulong Size2M = 2 * 1024 * 1024;

        private const ulong Present = 1UL << 0;
        private const ulong WritableBit = 1UL << 1;
        private const ulong WriteThrough = 1UL << 3;
        private const ulong CacheDisable = 1UL << 4;
        private const ulong HugePage = 1UL << 7;            // in PD/PDPT entries
        private const ulong Pat4K = 1UL << 7;               // in PT entries
        private const ulong Pat2M = 1UL << 12;              // in PD entries with HugePage
        private const ulong GlobalBit = 1UL << 8;
        private const ulong NoExecute = 1UL << 63;
        private const ulong AddressMask = 0x000F_FFFF_FFFF_F000;
        private const ulong TableFlags = Present | WritableBit;

        /// <summary>Set once at boot; the NX bit is reserved (faults) on CPUs without it.</summary>
        private static ulong s_noExecuteBit;

        private ulong _root;

        public ulong RootPhysical => _root;

        public static void ConfigureNoExecute(bool supported) => s_noExecuteBit = supported ? NoExecute : 0;

        public static PageTables Create()
        {
            PageTables tables;
            tables._root = PhysicalMemory.AllocateZeroedFrame();
            return tables;
        }

        public void Map4K(ulong virtualAddress, ulong physicalAddress, PageFlags flags, CacheMode cache = CacheMode.WriteBack)
        {
            ulong* pt = Walk(virtualAddress, 1, create: true);
            ulong* entry = &pt[Index(virtualAddress, 1)];
            if ((*entry & Present) != 0)
                Panic.Halt("page already mapped");
            *entry = (physicalAddress & AddressMask) | LeafBits(flags) | CacheBits4K(cache);
        }

        public void Map2M(ulong virtualAddress, ulong physicalAddress, PageFlags flags, CacheMode cache = CacheMode.WriteBack)
        {
            ulong* pd = Walk(virtualAddress, 2, create: true);
            ulong* entry = &pd[Index(virtualAddress, 2)];
            if ((*entry & Present) != 0)
                Panic.Halt("2 MiB page already mapped");
            *entry = (physicalAddress & AddressMask) | LeafBits(flags) | HugePage | CacheBits2M(cache);
        }

        /// <summary>Creates the page table (level 1) covering <paramref name="virtualAddress"/> if it is missing.</summary>
        public void PrepareTable(ulong virtualAddress) => Walk(virtualAddress, 1, create: true);

        /// <summary>
        /// Maps <paramref name="physicalAddress"/> at <paramref name="virtualAddress"/> unless something is mapped there; the
        /// leaf table must exist (<see cref="PrepareTable"/>). Allocation-free; true if it mapped.
        /// </summary>
        public bool TryMap4KInPreparedTable(ulong virtualAddress, ulong physicalAddress, PageFlags flags)
        {
            ulong* pt = Walk(virtualAddress, 1, create: false);
            if (pt == null)
                return false;
            ulong* entry = &pt[Index(virtualAddress, 1)];
            if ((*entry & Present) != 0)
                return false;
            *entry = (physicalAddress & AddressMask) | LeafBits(flags);
            return true;
        }

        /// <summary>Removes a 4 KiB mapping without flushing any TLB; returns the physical address it mapped, or 0.</summary>
        public ulong UnmapWithoutFlush(ulong virtualAddress)
        {
            ulong* pt = Walk(virtualAddress, 1, create: false);
            if (pt == null)
                return 0;
            ulong* entry = &pt[Index(virtualAddress, 1)];
            ulong physical = (*entry & Present) != 0 ? *entry & AddressMask : 0;
            *entry = 0;
            return physical;
        }

        /// <summary>Removes a 4 KiB mapping and flushes it from this CPU's TLB; returns the physical address it mapped.</summary>
        public ulong Unmap4K(ulong virtualAddress)
        {
            ulong* pt = Walk(virtualAddress, 1, create: false);
            if (pt == null)
                return 0;
            ulong* entry = &pt[Index(virtualAddress, 1)];
            ulong physical = *entry & AddressMask;
            *entry = 0;
            Cpu.InvalidatePage(virtualAddress);
            return physical;
        }

        /// <returns>The physical address <paramref name="virtualAddress"/> maps to, or <see cref="ulong.MaxValue"/> if unmapped.</returns>
        public ulong Translate(ulong virtualAddress)
        {
            ulong table = _root;
            for (int level = 4; level >= 1; level--)
            {
                ulong entry = ((ulong*)PhysicalMemory.ToVirtual(table))[Index(virtualAddress, level)];
                if ((entry & Present) == 0)
                    return ulong.MaxValue;
                if (level == 1)
                    return (entry & AddressMask) | (virtualAddress & (Size4K - 1));
                if ((entry & HugePage) != 0)
                {
                    ulong pageSize = level == 2 ? Size2M : Size2M * 512;
                    return (entry & AddressMask & ~(pageSize - 1)) | (virtualAddress & (pageSize - 1));
                }
                table = entry & AddressMask;
            }
            return ulong.MaxValue;
        }

        public void Activate() => Cpu.WriteCr3(_root);

        /// <summary>Returns the table at <paramref name="targetLevel"/> (1 = PT) covering the address.</summary>
        private ulong* Walk(ulong virtualAddress, int targetLevel, bool create)
        {
            ulong* table = (ulong*)PhysicalMemory.ToVirtual(_root);
            for (int level = 4; level > targetLevel; level--)
            {
                ulong* entry = &table[Index(virtualAddress, level)];
                if ((*entry & Present) == 0)
                {
                    if (!create)
                        return null;
                    *entry = PhysicalMemory.AllocateZeroedFrame() | TableFlags;
                }
                else if ((*entry & HugePage) != 0)
                {
                    Panic.Halt("mapping inside an existing huge page");
                }
                table = (ulong*)PhysicalMemory.ToVirtual(*entry & AddressMask);
            }
            return table;
        }

        private static int Index(ulong virtualAddress, int level) => (int)((virtualAddress >> (12 + 9 * (level - 1))) & 0x1FF);

        private static ulong LeafBits(PageFlags flags)
        {
            ulong bits = Present;
            if ((flags & PageFlags.Writable) != 0)
                bits |= WritableBit;
            if ((flags & PageFlags.Global) != 0)
                bits |= GlobalBit;
            if ((flags & PageFlags.Executable) == 0)
                bits |= s_noExecuteBit;
            return bits;
        }

        /// <remarks>PAT index = PAT·PCD·PWT; matches Limine's PAT programming (PROTOCOL.md, x86-64 caching).</remarks>
        private static ulong CacheBits4K(CacheMode cache)
        {
            switch (cache)
            {
                case CacheMode.Uncached: return CacheDisable | WriteThrough;    // PAT3
                case CacheMode.WriteCombining: return Pat4K | WriteThrough;      // PAT5
                default: return 0;                                               // PAT0
            }
        }

        /// <remarks>In a 2 MiB entry the PAT bit is bit 12 (bit 7 is the page-size bit).</remarks>
        private static ulong CacheBits2M(CacheMode cache)
        {
            switch (cache)
            {
                case CacheMode.Uncached: return CacheDisable | WriteThrough;    // PAT3
                case CacheMode.WriteCombining: return Pat2M | WriteThrough;      // PAT5
                default: return 0;                                               // PAT0
            }
        }
    }
}

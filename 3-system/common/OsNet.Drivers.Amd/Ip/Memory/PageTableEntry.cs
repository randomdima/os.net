using System;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>A GFX10/11 page-table entry's flag bits (<c>amdgpu_vm.h</c> <c>AMDGPU_PTE_*</c>).</summary>
    [Flags]
    public enum PteFlags : ulong
    {
        None = 0,
        Valid = 1UL << 0,
        /// <summary>The address is system memory (a bus address), not the frame buffer's.</summary>
        System = 1UL << 1,
        /// <summary>The access snoops the CPU's caches: memory the CPU maps write-back.</summary>
        Snooped = 1UL << 2,
        Executable = 1UL << 4,
        Readable = 1UL << 5,
        Writeable = 1UL << 6,
    }

    /// <summary>
    /// The memory type an access through a mapping gets in the GPU's caches: <c>soc21_enum.h</c>'s <c>TCC_MTYPE</c>
    /// (NC, WC, CC) and <c>MTYPE</c> (UC).
    /// </summary>
    public enum MemoryType : uint
    {
        NonCoherent = 0,
        WriteCombined = 1,
        CacheCoherent = 2,
        Uncached = 3,
    }

    /// <summary>Encodes GFX10/11 page-table entries (<c>amdgpu_gmc.h</c> <c>amdgpu_gmc_set_pte_pde()</c>).</summary>
    public static class PageTableEntry
    {
        public const ulong PageSize = 4096;

        /// <summary><c>AMDGPU_PTE_MTYPE_NV10_SHIFT</c>: the memory type's place, 3 bits.</summary>
        public const int MemoryTypeShift = 48;

        /// <summary>Bits 47:12, the page's address; amdgpu's <c>gmc_v11_0_get_vm_pde()</c> refuses others with <c>BUG_ON</c>.</summary>
        public const ulong AddressMask = 0x0000_FFFF_FFFF_F000;

        /// <exception cref="ArgumentException"><paramref name="address"/> is not a page's, or above 48 bits.</exception>
        public static ulong Encode(ulong address, PteFlags flags, MemoryType type)
        {
            if ((address & ~AddressMask) != 0)
                throw new ArgumentException($"0x{address:x} is not a 48-bit page address", nameof(address));
            return address | (ulong)flags | (ulong)type << MemoryTypeShift;
        }

        public static ulong AddressOf(ulong entry) => entry & AddressMask;

        public static PteFlags FlagsOf(ulong entry) => (PteFlags)(entry & 0x7F);

        public static MemoryType TypeOf(ulong entry) => (MemoryType)((entry >> MemoryTypeShift) & 7);
    }
}

using System.Collections.Generic;

namespace OsNet.Drivers.Hardware
{
    /// <summary>What a range of the physical memory map holds (Limine's memory map types).</summary>
    public enum MemoryRegionKind
    {
        Usable = 0,
        Reserved = 1,
        AcpiReclaimable = 2,
        AcpiNvs = 3,
        BadMemory = 4,
        BootloaderReclaimable = 5,
        ExecutableAndModules = 6,
        Framebuffer = 7,
        ReservedMapped = 8,
    }

    /// <summary>One entry of the physical memory map: [<see cref="Start"/>, <see cref="Start"/> + <see cref="Length"/>).</summary>
    public readonly record struct MemoryRegion(ulong Start, ulong Length, MemoryRegionKind Kind)
    {
        public ulong End => Start + Length;
    }

    /// <summary>
    /// The physical memory map this boot was given: the boot loader's, built from the firmware's (UEFI's), or after a
    /// reload the handover's, which keeps every firmware entry unchanged. Sorted by start.
    /// </summary>
    public static unsafe class PhysicalMemoryMap
    {
        public static IReadOnlyList<MemoryRegion> Read()
        {
            var regions = new List<MemoryRegion>();
            ulong start, length;
            for (int kind; (kind = Nucleus.MemoryMap(regions.Count, &start, &length)) >= 0;)
                regions.Add(new MemoryRegion(start, length, (MemoryRegionKind)kind));
            return regions;
        }
    }
}

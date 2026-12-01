using System.Runtime.InteropServices;

namespace OsNet.Kernel.Boot
{
    /// <summary>Limine's memory map response (<c>limine.h</c>); apart from <see cref="Limine"/> so the host unit tests can build maps.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MemmapResponse
    {
        public ulong Revision;
        public ulong EntryCount;
        public MemmapEntry** Entries;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemmapEntry
    {
        public ulong Base;
        public ulong Length;
        public MemmapType Type;
    }

    internal enum MemmapType : ulong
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
}

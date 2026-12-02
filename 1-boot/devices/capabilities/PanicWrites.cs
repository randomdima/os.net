using System.Threading;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The register writes a panic makes before it draws its report (<see cref="Capabilities.PciPanicWrites"/>): how a
    /// display controller that shows another buffer shows the boot framebuffer again (GPU-Device-Plan.md R11).
    /// </summary>
    /// <remarks>
    /// Plain statics with no initialiser, so the class has no constructor to run: the panic path may be the first to touch
    /// it, with any lock held and the allocator possibly broken.
    /// </remarks>
    internal static unsafe class PanicWrites
    {
        public const int Max = 4;

        private struct Table
        {
            public fixed ulong Addresses[Max];
            public fixed uint Values[Max];
        }

        private static Table s_table;
        private static int s_count;

        /// <summary>The PCI capability that gave the writes; 0 for none.</summary>
        public static nint Owner { get; private set; }

        /// <summary>Replaces the writes: 32-bit values at mapped, uncached addresses. The caller serialises.</summary>
        public static void Set(nint owner, ulong* addresses, uint* values, int count)
        {
            Clear();
            for (int i = 0; i < count && i < Max; i++)
            {
                s_table.Addresses[i] = addresses[i];
                s_table.Values[i] = values[i];
            }
            Owner = owner;
            Volatile.Write(ref s_count, count < Max ? count : Max);
        }

        public static void Clear()
        {
            Volatile.Write(ref s_count, 0);
            Owner = 0;
        }

        /// <summary>
        /// The writes, in order; no lock and no allocation. A panic calls it twice: before the report, so the report is
        /// seen, and again after the NMI that halts the other CPUs, so a surface address a driver was writing on one of
        /// them meanwhile is overwritten whole.
        /// </summary>
        public static void Run()
        {
            int count = Volatile.Read(ref s_count);
            for (int i = 0; i < count; i++)
                Volatile.Write(ref *(uint*)s_table.Addresses[i], s_table.Values[i]);
        }
    }
}

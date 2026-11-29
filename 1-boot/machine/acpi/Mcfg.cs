using System.Runtime.InteropServices;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>MCFG: where PCI Express enhanced configuration space (ECAM) is, per segment and bus range.</summary>
    internal static unsafe class Mcfg
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Allocation
        {
            public ulong BaseAddress;
            public ushort Segment;
            public byte StartBus;
            public byte EndBus;
            public uint Reserved;
        }

        /// <summary>Physical base of segment 0's ECAM window (the address of bus 0), or 0 without one.</summary>
        public static ulong EcamBase { get; private set; }
        public static byte StartBus { get; private set; }
        public static byte EndBus { get; private set; }

        public static void Initialize()
        {
            AcpiTables.Header* mcfg = AcpiTables.Find("MCFG");
            if (mcfg == null)
                return;
            var entry = (Allocation*)((byte*)(mcfg + 1) + sizeof(ulong));      // after 8 reserved bytes
            var end = (Allocation*)((byte*)mcfg + mcfg->Length);
            for (; entry + 1 <= end; entry++)
            {
                if (entry->Segment != 0)
                    continue;
                // The base is the address of bus 0, even when the range starts later.
                EcamBase = entry->BaseAddress;
                StartBus = entry->StartBus;
                EndBus = entry->EndBus;
                return;
            }
        }
    }
}

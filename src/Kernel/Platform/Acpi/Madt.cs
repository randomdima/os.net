using System.Runtime.InteropServices;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>MADT ("APIC" table): the I/O APIC and how legacy ISA IRQs map onto its inputs.</summary>
    internal static unsafe class Madt
    {
        private const byte EntryIoApic = 1;
        private const byte EntryInterruptSourceOverride = 2;
        private const int IsaIrqCount = 16;

        [StructLayout(LayoutKind.Sequential)]
        private struct IsaRouting
        {
            public fixed uint Gsi[IsaIrqCount];
            public fixed ushort Flags[IsaIrqCount];
        }

#pragma warning disable CS0169 // accessed through `fixed`
        private static IsaRouting s_isa;
#pragma warning restore CS0169

        public static ulong IoApicAddress { get; private set; }
        public static uint IoApicGsiBase { get; private set; }

        public static void Initialize()
        {
            fixed (uint* gsi = s_isa.Gsi)
            fixed (ushort* flags = s_isa.Flags)
            {
                for (uint irq = 0; irq < IsaIrqCount; irq++)
                {
                    gsi[irq] = irq;            // identity unless overridden
                    flags[irq] = 0;            // bus default: ISA is edge-triggered, active high
                }

                AcpiTables.Header* madt = AcpiTables.Find("APIC");
                if (madt == null)
                    Panic.Halt("ACPI MADT not found");

                byte* entry = (byte*)madt + sizeof(AcpiTables.Header) + 8;   // skip local APIC address + flags
                byte* end = (byte*)madt + madt->Length;
                while (entry + 2 <= end)
                {
                    byte type = entry[0];
                    byte length = entry[1];
                    if (length < 2)
                        break;
                    if (type == EntryIoApic && IoApicAddress == 0)
                    {
                        IoApicAddress = *(uint*)(entry + 4);
                        IoApicGsiBase = *(uint*)(entry + 8);
                    }
                    else if (type == EntryInterruptSourceOverride && entry[3] < IsaIrqCount)
                    {
                        gsi[entry[3]] = *(uint*)(entry + 4);
                        flags[entry[3]] = *(ushort*)(entry + 8);
                    }
                    entry += length;
                }
                if (IoApicAddress == 0)
                    Panic.Halt("MADT lists no I/O APIC");
            }
        }

        /// <summary>Global system interrupt that legacy ISA <paramref name="irq"/> is wired to.</summary>
        public static uint IsaGsi(int irq)
        {
            fixed (uint* gsi = s_isa.Gsi)
                return gsi[irq];
        }

        /// <summary>MPS INTI flags for <paramref name="irq"/>: bits 0-1 polarity, bits 2-3 trigger mode (0 = bus default).</summary>
        public static ushort IsaFlags(int irq)
        {
            fixed (ushort* flags = s_isa.Flags)
                return flags[irq];
        }
    }
}

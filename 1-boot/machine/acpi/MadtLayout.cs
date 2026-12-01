using System;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>
    /// What the nucleus reads from the MADT ("APIC"; ACPI 6.5 §5.2.12): every I/O APIC with the global system interrupts
    /// it serves, and how the 16 ISA IRQs map onto them (interrupt source overrides). Hardware-free, so stock .NET tests it.
    /// </summary>
    /// <remarks>
    /// A machine may have several I/O APICs, listed in any order: the Ryzen 7 255 mini PC has two (Hardware-Plan.md
    /// §1.1). An ISA IRQ goes to whichever one's range holds its GSI, not to the first listed.
    /// </remarks>
    internal unsafe struct MadtLayout
    {
        public const int MaxIoApics = 8;
        public const int IsaIrqCount = 16;
        private const int EntriesOffset = 44;                  // the header, the local APIC address and the flags
        private const byte EntryIoApic = 1;
        private const byte EntryInterruptSourceOverride = 2;

        private fixed uint _ioApicAddresses[MaxIoApics];
        private fixed uint _ioApicGsiBases[MaxIoApics];
        private fixed uint _isaGsis[IsaIrqCount];
        private fixed ushort _isaFlags[IsaIrqCount];

        /// <summary>I/O APICs listed, at most <see cref="MaxIoApics"/>; any beyond are left out.</summary>
        public int IoApicCount { get; private set; }

        public uint IoApicAddress(int index) => _ioApicAddresses[index];
        public uint IoApicGsiBase(int index) => _ioApicGsiBases[index];

        /// <summary>Global system interrupt that legacy ISA <paramref name="irq"/> is wired to: itself unless overridden.</summary>
        public uint IsaGsi(int irq) => _isaGsis[irq];

        /// <summary>MPS INTI flags for <paramref name="irq"/>: bits 0-1 polarity, bits 2-3 trigger mode (0 = bus default, ISA's edge and active high).</summary>
        public ushort IsaFlags(int irq) => _isaFlags[irq];

        public static bool TryParse(ReadOnlySpan<byte> table, out MadtLayout layout)
        {
            layout = default;
            if (table.Length < EntriesOffset || table[0] != 'A' || table[1] != 'P' || table[2] != 'I' || table[3] != 'C' || Fadt.U32(table, 4) != table.Length)
                return false;
            for (int irq = 0; irq < IsaIrqCount; irq++)
                layout._isaGsis[irq] = (uint)irq;
            for (int offset = EntriesOffset; offset + 2 <= table.Length;)
            {
                byte type = table[offset];
                byte length = table[offset + 1];
                if (length < 2 || offset + length > table.Length)
                    break;
                if (type == EntryIoApic && length >= 12 && layout.IoApicCount < MaxIoApics)
                {
                    layout._ioApicAddresses[layout.IoApicCount] = Fadt.U32(table, offset + 4);
                    layout._ioApicGsiBases[layout.IoApicCount] = Fadt.U32(table, offset + 8);
                    layout.IoApicCount++;
                }
                else if (type == EntryInterruptSourceOverride && length >= 10 && table[offset + 3] < IsaIrqCount)
                {
                    layout._isaGsis[table[offset + 3]] = Fadt.U32(table, offset + 4);
                    layout._isaFlags[table[offset + 3]] = (ushort)(table[offset + 8] | table[offset + 9] << 8);
                }
                offset += length;
            }
            return true;
        }

        /// <summary>The I/O APIC whose inputs start at the highest base at or below <paramref name="gsi"/>; -1 if none does.</summary>
        /// <remarks>Only the bases are known here; the caller checks the input against that I/O APIC's own count.</remarks>
        public int IoApicFor(uint gsi)
        {
            int found = -1;
            for (int i = 0; i < IoApicCount; i++)
            {
                if (_ioApicGsiBases[i] <= gsi && (found < 0 || _ioApicGsiBases[i] > _ioApicGsiBases[found]))
                    found = i;
            }
            return found;
        }
    }
}

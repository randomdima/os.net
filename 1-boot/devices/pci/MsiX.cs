using System.Threading;
using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Drivers.Pci
{
    /// <summary>
    /// A device's MSI-X capability (PCI Local Bus 3.0, 6.8.2): a table of message address/data pairs in a memory
    /// BAR, one per interrupt source. Each routed entry delivers a fixed, edge-triggered vector to one CPU, the CPUs taken
    /// in turn (Tech-Debt R26).
    /// </summary>
    internal sealed unsafe class MsiX
    {
        private const byte CapabilityId = 0x11;
        private const byte MsiCapabilityId = 0x05;
        private const ushort ControlEnable = 0x8000;
        private const ushort ControlFunctionMask = 0x4000;
        private const ulong MessageAddressBase = 0xFEE0_0000;
        private const int EntryBytes = 16;

        private readonly byte* _table;

        private MsiX(PciDevice pci, int capability)
        {
            ushort control = pci.ReadWord(capability + 2);
            TableSize = (control & 0x7FF) + 1;
            uint tableLocation = pci.ReadDword(capability + 4);
            _table = pci.MapBar((int)(tableLocation & 7), tableLocation & ~7u, (uint)(TableSize * EntryBytes));
            for (int entry = 0; entry < TableSize; entry++)
                Volatile.Write(ref *(uint*)(_table + entry * EntryBytes + 12), 1);      // masked until routed
            int msi = pci.NextCapability(MsiCapabilityId);                                // never both: PCI Local Bus 3.0, 6.8.2
            if (msi != 0)
                pci.WriteWord(msi + 2, (ushort)(pci.ReadWord(msi + 2) & ~1));
            pci.WriteWord(capability + 2, (ushort)((control | ControlEnable) & ~ControlFunctionMask));
        }

        public int TableSize { get; }

        /// <summary>Enables MSI-X on <paramref name="pci"/> with every entry masked; null if the device lacks it.</summary>
        public static MsiX TryEnable(PciDevice pci)
        {
            int capability = pci.NextCapability(CapabilityId);
            return capability == 0 ? null : new MsiX(pci, capability);
        }

        /// <summary>Stops table entry <paramref name="entry"/> from signalling.</summary>
        public void Mask(int entry) => Volatile.Write(ref *(uint*)(_table + entry * EntryBytes + 12), 1);

        /// <summary>Points table entry <paramref name="entry"/> at <paramref name="vector"/> on the next CPU in turn and unmasks it.</summary>
        public void Route(int entry, byte vector)
        {
            byte* slot = _table + entry * EntryBytes;
            uint destination = (uint)Threading.Scheduler.NextInterruptTarget();
            Volatile.Write(ref *(uint*)slot, (uint)(MessageAddressBase | (destination << 12)));
            Volatile.Write(ref *(uint*)(slot + 4), 0);
            Volatile.Write(ref *(uint*)(slot + 8), vector);
            Volatile.Write(ref *(uint*)(slot + 12), 0);
        }
    }
}

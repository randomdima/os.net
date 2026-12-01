using System.Collections.Generic;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Pci
{
    /// <summary>A PCI function as enumeration finds it: where it is and what it is.</summary>
    public sealed record PciFunctionInfo(PciAddress Address, ushort VendorId, ushort DeviceId, byte Class, byte Subclass, byte ProgIf)
    {
        public override string ToString() => $"{Address} {VendorId:x4}:{DeviceId:x4} class {Class:x2}.{Subclass:x2}.{ProgIf:x2}";
    }

    /// <summary>Walks PCI configuration space through the nucleus's window: bus 0, then the buses behind its bridges.</summary>
    public static unsafe class PciEnumerator
    {
        private const ushort NoDevice = 0xFFFF;
        private const byte ClassBridge = 0x06;
        private const byte SubclassPciBridge = 0x04;

        /// <summary>Every function present; empty without a configuration window (no ECAM).</summary>
        public static IReadOnlyList<PciFunctionInfo> Scan()
        {
            var found = new List<PciFunctionInfo>();
            int startBus, endBus;
            if (Nucleus.PciRange(&startBus, &endBus) == 0)
                ScanBus((byte)startBus, endBus, found);
            return found;
        }

        private static void ScanBus(byte bus, int endBus, List<PciFunctionInfo> found)
        {
            for (byte device = 0; device < 32; device++)
            {
                if (Read(new PciAddress(bus, device, 0), 0x00, 2) == NoDevice)
                    continue;
                bool multiFunction = (Read(new PciAddress(bus, device, 0), 0x0E, 1) & 0x80) != 0;
                for (byte function = 0; function < (multiFunction ? 8 : 1); function++)
                {
                    var address = new PciAddress(bus, device, function);
                    uint identity = Read(address, 0x00, 4);
                    if ((ushort)identity == NoDevice)
                        continue;
                    uint classes = Read(address, 0x08, 4);
                    var info = new PciFunctionInfo(address, (ushort)identity, (ushort)(identity >> 16), (byte)(classes >> 24), (byte)(classes >> 16), (byte)(classes >> 8));
                    found.Add(info);
                    if (info.Class == ClassBridge && info.Subclass == SubclassPciBridge)
                    {
                        byte secondary = (byte)Read(address, 0x19, 1);
                        if (secondary > bus && secondary <= endBus)
                            ScanBus(secondary, endBus, found);
                    }
                }
            }
        }

        private static uint Read(PciAddress address, int offset, int width)
        {
            uint value;
            return Nucleus.PciRead(address.Value, offset, width, &value) == 0 ? value : uint.MaxValue;
        }
    }
}

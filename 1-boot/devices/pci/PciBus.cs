using System.Collections.Generic;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Platform.Acpi;

namespace OsNet.Kernel.Drivers.Pci
{
    /// <summary>
    /// PCI(e) configuration space through ECAM (ACPI MCFG), and the devices found by walking bus 0 and the buses behind
    /// its bridges. Each bus's 1 MiB configuration window is mapped when first touched.
    /// </summary>
    internal static unsafe class PciBus
    {
        private const ushort NoDevice = 0xFFFF;
        private const byte ClassBridge = 0x06;
        private const byte SubclassPciBridge = 0x04;

        private static readonly byte*[] s_busWindows = new byte*[256];
        private static readonly List<PciDevice> s_devices = new List<PciDevice>();

        public static IReadOnlyList<PciDevice> Devices => s_devices;

        public static void Initialize()
        {
            Mcfg.Initialize();
            if (Mcfg.EcamBase == 0)
            {
                Log.WriteLine("pci: no ECAM (ACPI MCFG); no PCI devices");
                return;
            }
            ScanBus(Mcfg.StartBus);
        }

        /// <summary>Whether configuration space exists for <paramref name="bus"/>: ECAM covers it.</summary>
        public static bool HasBus(int bus) => Mcfg.EcamBase != 0 && bus >= Mcfg.StartBus && bus <= Mcfg.EndBus;

        /// <summary>The function at <paramref name="address"/> (bus &lt;&lt; 8 | device &lt;&lt; 3 | function) found at boot, or null.</summary>
        public static PciDevice FindAt(uint address)
        {
            foreach (PciDevice device in s_devices)
            {
                if (device.Address == address)
                    return device;
            }
            return null;
        }

        /// <summary>The configuration space of one function: 4 KiB, uncached MMIO.</summary>
        public static byte* Config(byte bus, byte device, byte function)
        {
            byte* window = s_busWindows[bus];
            if (window == null)
            {
                ulong physical = Mcfg.EcamBase + ((ulong)bus << 20);
                window = (byte*)KernelAddressSpace.MapMmio(physical, 1UL << 20);
                s_busWindows[bus] = window;
            }
            return window + ((uint)device << 15) + ((uint)function << 12);
        }

        private static void ScanBus(byte bus)
        {
            for (byte device = 0; device < 32; device++)
            {
                byte* config = Config(bus, device, 0);
                if (*(ushort*)config == NoDevice)
                    continue;
                bool multiFunction = (config[0x0E] & 0x80) != 0;
                for (byte function = 0; function < (multiFunction ? 8 : 1); function++)
                {
                    byte* functionConfig = Config(bus, device, function);
                    if (*(ushort*)functionConfig == NoDevice)
                        continue;
                    var found = new PciDevice(bus, device, function, functionConfig);
                    found.SizeBars();
                    s_devices.Add(found);
                    if (found.Class == ClassBridge && found.Subclass == SubclassPciBridge)
                    {
                        byte secondary = functionConfig[0x19];
                        if (secondary > bus && secondary <= Mcfg.EndBus)
                            ScanBus(secondary);
                    }
                }
            }
        }

        /// <summary>The first device with this vendor and device ID, or null.</summary>
        public static PciDevice Find(ushort vendor, ushort deviceId)
        {
            foreach (PciDevice device in s_devices)
            {
                if (device.VendorId == vendor && device.DeviceId == deviceId)
                    return device;
            }
            return null;
        }
    }
}

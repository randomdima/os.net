using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using OsNet.Apps;
using OsNet.Drivers.Pci;
using OsNet.Network;

namespace OsNet.Host
{
    /// <summary>
    /// The host's <see cref="ISystemInformation"/>, from the sources the shell's commands print (<c>devices</c>, <c>display</c>,
    /// <c>net</c>, <c>status</c>): CPUID, the PCI list the drivers were matched from, the screen, the network stack.
    /// </summary>
    internal sealed class SystemInformationService(ISystemStatus status, PciDeviceList devices, NetworkStack network, ScreenService screen,
        AmdGpuService amd) : ISystemInformation
    {
        private const int AmdVendor = 0x1002;

        private readonly Lazy<ProcessorInformation> _processor = new Lazy<ProcessorInformation>(ReadProcessor);

        public SystemInformation Read()
        {
            SystemStatus now = status.Sample();
            PciDeviceInformation[] pci = PciDevices();
            bool amdRunning = amd.Gpu != null;
            (int width, int height) = screen.Mode;
            return new SystemInformation
            {
                Processor = _processor.Value,
                MemoryBytes = now.MemoryBytes,
                PciDevices = pci,
                Gpus = pci.Where(device => device.ClassCode >> 16 == 0x03).Select(device => new GpuInformation
                {
                    Address = device.Address,
                    VendorId = device.VendorId,
                    DeviceId = device.DeviceId,
                    Driver = device.Driver ?? (amdRunning && device.VendorId == AmdVendor ? "amd" : null),
                }).ToArray(),
                VulkanBackend = OsNet.Vulkan.FrontEnd.VulkanDriver.Current?.Backend?.Name,
                Display = width > 0 ? new DisplayInformation { Identity = screen.Display, Width = width, Height = height, RefreshMillihertz = screen.RefreshMillihertz } : null,
                Network = Network(pci),
                OperatingSystem = "os.net",
                RuntimeVersion = RuntimeInformation.FrameworkDescription,
                ImageBuild = now.ImageBuild,
                ImageSource = now.ImageSource,
                BootId = now.BootId,
                ReloadBoot = now.ReloadBoot,
                UptimeNanoseconds = now.UptimeNanoseconds,
            };
        }

        /// <summary>What the shell's <c>devices</c> lists.</summary>
        public PciDeviceInformation[] PciDevices()
            => devices.Devices.Select(device => new PciDeviceInformation
            {
                Address = device.Function.Address.ToString(),
                VendorId = device.Function.VendorId,
                DeviceId = device.Function.DeviceId,
                ClassCode = device.Function.Class << 16 | device.Function.Subclass << 8 | device.Function.ProgIf,
                Kind = SystemFacts.PciKind(device.Function.Class << 16 | device.Function.Subclass << 8 | device.Function.ProgIf),
                Driver = device.Driver,
                Name = device.Name,
            }).ToArray();

        private NetworkInformation Network(PciDeviceInformation[] pci)
        {
            if (!network.HasInterface)
                return null;
            bool configured = network.Address != 0;
            return new NetworkInformation
            {
                Driver = pci.FirstOrDefault(device => device.Name != null && device.Name.StartsWith("net", StringComparison.Ordinal))?.Driver,
                MacAddress = string.Join(':', network.MacAddress.ToArray().Select(b => b.ToString("x2"))),
                Address = configured ? IPv4.Format(network.Address) : null,
                SubnetMask = configured ? IPv4.Format(network.SubnetMask) : null,
                Gateway = configured ? IPv4.Format(network.Gateway) : null,
                DnsServer = configured ? IPv4.Format(network.DnsServer) : null,
            };
        }

        private static ProcessorInformation ReadProcessor()
        {
            (_, uint ebx, uint ecx, uint edx) = Nucleus.Cpuid(0);
            string vendor = SystemFacts.Vendor(ebx, edx, ecx);
            (int family, int model, int stepping) = SystemFacts.Signature(Nucleus.Cpuid(1).Eax);
            string brand = null;
            if (Nucleus.Cpuid(0x8000_0000).Eax >= 0x8000_0004)
            {
                Span<uint> registers = stackalloc uint[12];
                for (uint leaf = 0; leaf < 3; leaf++)
                {
                    (uint a, uint b, uint c, uint d) = Nucleus.Cpuid(0x8000_0002 + leaf);
                    registers[(int)leaf * 4] = a;
                    registers[(int)leaf * 4 + 1] = b;
                    registers[(int)leaf * 4 + 2] = c;
                    registers[(int)leaf * 4 + 3] = d;
                }
                brand = SystemFacts.Brand(registers);
            }
            return new ProcessorInformation
            {
                Vendor = vendor,
                Model = string.IsNullOrEmpty(brand) ? vendor : brand,
                Family = family,
                ModelNumber = model,
                Stepping = stepping,
                Processors = Environment.ProcessorCount,
                InstructionSet = Avx512F.IsSupported ? "x86-64-v4" : Avx2.IsSupported ? "x86-64-v3" : "x86-64-v2",
            };
        }
    }
}

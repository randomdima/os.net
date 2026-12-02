using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OsNet.Devices;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Virtio;

namespace OsNet.Drivers.Pci
{
    /// <summary>
    /// A driver for PCI functions (OS-Plan.md §3.5): what it binds to, the service its instances provide, and how one
    /// starts on a function it was granted.
    /// </summary>
    public interface IPciDriver
    {
        string Name { get; }

        /// <summary>Instances are named this plus a number, as keyed services: <c>disk0</c>, <c>disk1</c>.</summary>
        string DevicePrefix { get; }

        /// <summary>The service an instance provides (keyed by its name, and in the collection of all of them).</summary>
        Type ServiceType { get; }

        bool Matches(PciFunctionInfo function);

        /// <summary>Starts an instance on <paramref name="function"/>, which it owns from now on (and disposes).</summary>
        object Start(PciFunction function, IServiceProvider services);
    }

    /// <summary>A function the enumerator found, and the driver instance it was matched to, if any.</summary>
    public sealed record PciDevice(PciFunctionInfo Function, string Driver, string Name);

    /// <summary>What the enumerator found at composition time.</summary>
    public sealed class PciDeviceList(IReadOnlyList<PciDevice> devices)
    {
        public IReadOnlyList<PciDevice> Devices => devices;
    }

    /// <summary>virtio-blk disks as <see cref="IBlockDevice"/>s named <c>disk0</c>, <c>disk1</c>, …</summary>
    public sealed class VirtioBlockDriver : IPciDriver
    {
        public string Name => "virtio-blk";
        public string DevicePrefix => "disk";
        public Type ServiceType => typeof(IBlockDevice);

        public bool Matches(PciFunctionInfo function)
            => function.VendorId == VirtioPciTransport.VendorId && function.DeviceId == VirtioPciTransport.ModernDeviceIdBase + VirtioBlock.DeviceType;

        public object Start(PciFunction function, IServiceProvider services) => new VirtioBlock(function);
    }

    /// <summary>virtio-net interfaces as <see cref="INetworkInterface"/>s named <c>net0</c>, <c>net1</c>, …</summary>
    public sealed class VirtioNetDriver : IPciDriver
    {
        public string Name => "virtio-net";
        public string DevicePrefix => "net";
        public Type ServiceType => typeof(INetworkInterface);

        public bool Matches(PciFunctionInfo function)
            => function.VendorId == VirtioPciTransport.VendorId && function.DeviceId == VirtioPciTransport.ModernDeviceIdBase + VirtioNet.DeviceType;

        public object Start(PciFunction function, IServiceProvider services) => new VirtioNet(function);
    }

    /// <summary>Realtek RTL8125 2.5 GbE controllers as <see cref="INetworkInterface"/>s named <c>net0</c>, … (Hardware-Plan.md H3).</summary>
    /// <remarks>A variant it does not know fails to start, logged; whoever resolves the interface carries on without it.</remarks>
    public sealed class Rtl8125Driver : IPciDriver
    {
        public string Name => "rtl8125";
        public string DevicePrefix => "net";
        public Type ServiceType => typeof(INetworkInterface);

        public bool Matches(PciFunctionInfo function) => Realtek.Rtl8125.Matches(function.VendorId, function.DeviceId);

        public object Start(PciFunction function, IServiceProvider services)
            => new Realtek.Rtl8125(function, services.GetService<ILoggerFactory>()?.CreateLogger("OsNet.Drivers.Realtek") ?? NullLogger.Instance);
    }

    /// <summary>virtio-gpu displays (virtio-gpu-pci and virtio-vga) as <see cref="VirtioGpu"/>s named <c>gpu0</c>, <c>gpu1</c>, …</summary>
    public sealed class VirtioGpuDriver : IPciDriver
    {
        public string Name => "virtio-gpu";
        public string DevicePrefix => "gpu";
        public Type ServiceType => typeof(VirtioGpu);

        public bool Matches(PciFunctionInfo function)
            => function.VendorId == VirtioPciTransport.VendorId && function.DeviceId == VirtioPciTransport.ModernDeviceIdBase + VirtioGpu.DeviceType;

        public object Start(PciFunction function, IServiceProvider services) => new VirtioGpu(function);
    }

    /// <summary>virtio-input keyboards, mice and tablets as <see cref="VirtioInput"/>s named <c>input0</c>, …, delivering to the host's <see cref="Input.IInputSink"/>.</summary>
    public sealed class VirtioInputDriver : IPciDriver
    {
        public string Name => "virtio-input";
        public string DevicePrefix => "input";
        public Type ServiceType => typeof(VirtioInput);

        public bool Matches(PciFunctionInfo function)
            => function.VendorId == VirtioPciTransport.VendorId && function.DeviceId == VirtioPciTransport.ModernDeviceIdBase + VirtioInput.DeviceType;

        public object Start(PciFunction function, IServiceProvider services)
            => new VirtioInput(function, services.GetRequiredService<Input.IInputSink>());
    }

    /// <summary>xHCI USB host controllers as <see cref="Usb.XhciController"/>s named <c>usb0</c>, …, their keyboards and mice delivering to the host's <see cref="Input.IInputSink"/>.</summary>
    public sealed class XhciDriver : IPciDriver
    {
        /// <summary>Boot keyboards and mice in the boot protocol, not through their report descriptors (configuration <c>Usb:HidProtocol=boot</c>).</summary>
        public bool HidBootProtocol { get; init; }

        public string Name => "xhci";
        public string DevicePrefix => "usb";
        public Type ServiceType => typeof(Usb.XhciController);

        public bool Matches(PciFunctionInfo function)
            => function.Class == Usb.XhciController.PciClass && function.Subclass == Usb.XhciController.PciSubclass && function.ProgIf == Usb.XhciController.PciProgIf;

        public object Start(PciFunction function, IServiceProvider services)
            => new Usb.XhciController(function, services.GetRequiredService<Input.IInputSink>(),
                services.GetService<ILoggerFactory>()?.CreateLogger("OsNet.Drivers.Usb") ?? NullLogger.Instance, HidBootProtocol);
    }

    public static class PciServiceCollectionExtensions
    {
        /// <summary>
        /// Enumerates the PCI bus now and registers, for each function a driver matches, a singleton started on first use:
        /// keyed by its name (<c>disk0</c>), and in the collection of the driver's service type. The container disposes
        /// the instances when the host stops, which frees their functions for the next start.
        /// </summary>
        public static IServiceCollection AddPciDevices(this IServiceCollection services, params IPciDriver[] drivers)
        {
            var devices = new List<PciDevice>();
            var counts = new Dictionary<string, int>();
            foreach (PciFunctionInfo function in PciEnumerator.Scan())
            {
                IPciDriver driver = Array.Find(drivers, d => d.Matches(function));
                if (driver == null)
                {
                    devices.Add(new PciDevice(function, null, null));
                    continue;
                }
                counts.TryGetValue(driver.DevicePrefix, out int number);
                counts[driver.DevicePrefix] = number + 1;
                string name = driver.DevicePrefix + number;
                devices.Add(new PciDevice(function, driver.Name, name));
                PciAddress address = function.Address;
                services.AddKeyedSingleton(driver.ServiceType, name, (provider, _) => driver.Start(
                    PciFunction.Open(address) ?? throw new InvalidOperationException($"PCI function {address} is held by another driver"), provider));
                services.AddSingleton(driver.ServiceType, provider => provider.GetRequiredKeyedService(driver.ServiceType, name));
            }
            services.AddSingleton(new PciDeviceList(devices));
            return services;
        }
    }
}

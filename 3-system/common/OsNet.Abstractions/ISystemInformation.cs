using System.Collections.Generic;
using OsNet.Devices;

namespace OsNet.Apps
{
    /// <summary>
    /// What the machine is and runs (Desktop-Plan.md DT5): its hardware and software as plain values, read when asked; the
    /// host keeps nothing per caller. The shell's <c>sysinfo</c> prints the same, and <c>devices</c> its PCI list.
    /// </summary>
    /// <remarks>
    /// No version to wait on: these facts change only at a display's hot-plug, a mode change or a DHCP lease, and a reading
    /// costs no device access beyond what the screen caches, so a view reads it again when shown. What changes every second
    /// is <see cref="ISystemStatus"/>'s.
    /// </remarks>
    public interface ISystemInformation
    {
        SystemInformation Read();
    }

    /// <summary>One reading of <see cref="ISystemInformation"/>.</summary>
    public sealed class SystemInformation
    {
        public ProcessorInformation Processor { get; init; }

        /// <summary>Physical memory the nucleus manages (what the firmware reported usable, less what the nucleus itself took).</summary>
        public long MemoryBytes { get; init; }

        /// <summary>Every PCI function found at boot, by address.</summary>
        public IReadOnlyList<PciDeviceInformation> PciDevices { get; init; }

        /// <summary>The PCI display controllers among <see cref="PciDevices"/>, with what drives them.</summary>
        public IReadOnlyList<GpuInformation> Gpus { get; init; }

        /// <summary>The Vulkan front end's backend (as "Venus" or the AMD driver's); null when Vulkan has none.</summary>
        public string VulkanBackend { get; init; }

        /// <summary>The display shown on; null without a screen.</summary>
        public DisplayInformation Display { get; init; }

        /// <summary>The network interface; null with loopback only.</summary>
        public NetworkInformation Network { get; init; }

        /// <summary>The OS and its build, as <c>"os.net"</c>.</summary>
        public string OperatingSystem { get; init; }

        /// <summary>The .NET the system and the apps run on (<c>RuntimeInformation.FrameworkDescription</c>).</summary>
        public string RuntimeVersion { get; init; }

        /// <summary>The image's build ID, as <see cref="SystemStatus.ImageBuild"/>; null for an image built before the stamp.</summary>
        public string ImageBuild { get; init; }

        /// <summary>The commit the image was built from, as <see cref="SystemStatus.ImageSource"/>.</summary>
        public string ImageSource { get; init; }

        /// <summary>This start of the host, as <see cref="SystemStatus.BootId"/>.</summary>
        public string BootId { get; init; }

        /// <summary>Reloads since the firmware started the machine (<see cref="SystemStatus.ReloadBoot"/>).</summary>
        public int ReloadBoot { get; init; }

        /// <summary>Time since boot when read.</summary>
        public long UptimeNanoseconds { get; init; }
    }

    /// <summary>The processor as CPUID names it; every CPU of the machine is the same model.</summary>
    public sealed class ProcessorInformation
    {
        /// <summary>The vendor's identification, as <c>"AuthenticAMD"</c>.</summary>
        public string Vendor { get; init; }

        /// <summary>The brand string, as <c>"AMD Ryzen 9 7940HS w/ Radeon 780M Graphics"</c>; the vendor's when the CPU has none.</summary>
        public string Model { get; init; }

        public int Family { get; init; }

        public int ModelNumber { get; init; }

        public int Stepping { get; init; }

        /// <summary>CPUs running.</summary>
        public int Processors { get; init; }

        /// <summary>The x86-64 level JIT-compiled code is given (OS-Plan.md D59): <c>"x86-64-v2"</c>, <c>"-v3"</c> or <c>"-v4"</c>.</summary>
        public string InstructionSet { get; init; }
    }

    /// <summary>A PCI function and the driver bound to it.</summary>
    public sealed class PciDeviceInformation
    {
        /// <summary>Bus, device and function, as <c>"00:02.0"</c>.</summary>
        public string Address { get; init; }

        public int VendorId { get; init; }

        public int DeviceId { get; init; }

        /// <summary>Class, subclass and programming interface, as one number (<c>0x030000</c>, a VGA controller).</summary>
        public int ClassCode { get; init; }

        /// <summary>The class in words, as <c>"display controller"</c>.</summary>
        public string Kind { get; init; }

        /// <summary>The driver bound to it (as <c>"virtio-net"</c>); null for none.</summary>
        public string Driver { get; init; }

        /// <summary>The device's name in the system (as <c>"net0"</c>); null without a driver.</summary>
        public string Name { get; init; }
    }

    public sealed class GpuInformation
    {
        public string Address { get; init; }

        public int VendorId { get; init; }

        public int DeviceId { get; init; }

        /// <summary>The driver that runs it (<c>"virtio-gpu"</c>, <c>"amd"</c>); null when none does, as for the firmware's framebuffer only.</summary>
        public string Driver { get; init; }
    }

    public sealed class DisplayInformation
    {
        /// <summary>What the display's EDID says of itself; null without one.</summary>
        public DisplayIdentity Identity { get; init; }

        /// <summary>The mode shown, in device pixels.</summary>
        public int Width { get; init; }

        public int Height { get; init; }

        public int RefreshMillihertz { get; init; }
    }

    public sealed class NetworkInformation
    {
        /// <summary>The interface's driver, as <c>"rtl8125"</c>.</summary>
        public string Driver { get; init; }

        /// <summary>As <c>"52:54:00:12:34:56"</c>.</summary>
        public string MacAddress { get; init; }

        /// <summary>Dotted IPv4 addresses; null until DHCP answered.</summary>
        public string Address { get; init; }

        public string SubnetMask { get; init; }

        public string Gateway { get; init; }

        public string DnsServer { get; init; }
    }
}

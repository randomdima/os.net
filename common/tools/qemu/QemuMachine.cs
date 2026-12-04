using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OsNet.Qemu
{
    /// <summary>The GPU QEMU gives the guest.</summary>
    public enum Gpu
    {
        /// <summary>q35's standard VGA: the firmware framebuffer.</summary>
        Standard,

        /// <summary>virtio-vga: the host's virtio-gpu driver in 2D, no host GPU needed.</summary>
        TwoD,

        /// <summary>virtio-gpu-gl with blob resources, Venus and a host-visible region: needs KVM and a host GPU.</summary>
        Venus,
    }

    /// <summary>
    /// The machine every os.net run boots, as QEMU arguments: what the runner (<see cref="Program"/>) and the system test
    /// (common/tests/system) share. Each adds its own display, serial and monitors.
    /// </summary>
    public sealed class QemuMachine
    {
        public const string Program = "qemu-system-x86_64";

        public static readonly string[] OvmfCandidates = ["/usr/share/edk2/ovmf/OVMF.stateless.fd", "/usr/share/ovmf/OVMF.fd", "/usr/share/qemu/OVMF.fd"];

        /// <summary>Input-Plan.md I0: a virtio keyboard, mouse and tablet beside q35's PS/2 keyboard.</summary>
        public static readonly string[] InputDevices =
        [
            "virtio-keyboard-pci,disable-legacy=on", "virtio-mouse-pci,disable-legacy=on", "virtio-tablet-pci,disable-legacy=on",
        ];

        /// <summary>The ISO to boot.</summary>
        public required string Image { get; init; }

        public string Memory { get; init; } = "512M";

        /// <summary>The virtio-gpu display's preferred size, <c>WxH</c> (QEMU's default 1280x800 when null).</summary>
        public string DisplaySize { get; init; }

        private string DisplayOptions => DisplaySize?.Split('x') is [string width, string height] ? $",xres={width},yres={height}" : "";

        public string Smp { get; init; } = "4";

        public bool Uefi { get; init; }

        public Gpu Gpu { get; init; }

        /// <summary>The host-visible region of the Venus GPU.</summary>
        public string HostMem { get; init; } = "1G";

        /// <summary>The data disk (virtio-blk), or null.</summary>
        public string Disk { get; init; }

        /// <summary>Whether the guest's writes reach the disk image; otherwise QEMU keeps them in a snapshot.</summary>
        public bool KeepDiskWrites { get; init; } = true;

        /// <summary>The host's port on 127.0.0.1 forwarded to the guest's 8080, where `run httpd` listens; 0 for none.</summary>
        public int HttpPort { get; init; }

        /// <summary>The admin service's port in the guest (4-apps/web/Admin, Remote-Diagnostics-Plan.md A1).</summary>
        public const int GuestAdminPort = 8081;

        /// <summary>The host's port on 127.0.0.1 forwarded to the guest's <see cref="GuestAdminPort"/>; 0 for none.</summary>
        public int AdminPort { get; init; }

        /// <summary>The desktop's web mirror's port in the guest: the settings store's default <c>remote.mirror.port</c> (Desktop-Plan.md DT6, DT7).</summary>
        public const int GuestMirrorPort = 8082;

        /// <summary>The host's port on 127.0.0.1 forwarded to the guest's <see cref="GuestMirrorPort"/>; 0 for none.</summary>
        public int MirrorPort { get; init; }

        /// <summary>QEMU's user network with the forwards asked for: DHCP, the host as gateway 10.0.2.2.</summary>
        private string UserNetwork()
            => "user,id=net0" + (HttpPort != 0 ? $",hostfwd=tcp:127.0.0.1:{HttpPort}-:8080" : "")
                + (AdminPort != 0 ? $",hostfwd=tcp:127.0.0.1:{AdminPort}-:{GuestAdminPort}" : "")
                + (MirrorPort != 0 ? $",hostfwd=tcp:127.0.0.1:{MirrorPort}-:{GuestMirrorPort}" : "");

        /// <summary>
        /// The virtio keyboard; without it the guest's keys come from the PS/2 keyboard, since QEMU gives them to the last
        /// keyboard the guest enabled (Input-Plan.md I3).
        /// </summary>
        public bool VirtioKeyboard { get; init; } = true;

        /// <summary>
        /// Whether a reset reboots the guest (its firmware, then the same ISO) instead of ending QEMU: a reload's trial that
        /// expires must bring the ISO back (Remote-Diagnostics-Plan.md A4). Such a machine also has a hardware watchdog, an
        /// i6300esb that resets it, as the device has the FCH's (A7): resets that hang end there as on the device.
        /// </summary>
        public bool Reboots { get; init; }

        /// <summary>The i6300esb of a machine that <see cref="Reboots"/>, its expiry a reset (QEMU's default action, stated).</summary>
        private static readonly string[] HardwareWatchdog = ["-device", "i6300esb", "-action", "watchdog=reset"];

        /// <summary>QEMU's emulator even where KVM is available.</summary>
        public bool Tcg { get; init; }

        /// <summary>
        /// The device-like machine (Hardware-Plan.md §4), the rehearsal before a run on the Ryzen 7 255 mini PC: UEFI,
        /// no serial port, no i8042, no isa-debug-exit, no disk (the device images bring theirs as a RAM disk) or virtio input, a USB keyboard and mouse behind a hub on
        /// xHCI as the device's receivers are (for the firmware, Limine's menu and the host's xHCI driver,
        /// Hardware-Plan.md H2), the standard VGA at the device's 2560×1440, and virtio-net on QEMU's user network in
        /// place of the device's RTL8125, which QEMU does not model (H3), so the host's DHCP runs as it will there. <see cref="Memory"/> and <see cref="Smp"/> should be its 24 GiB and 16 CPUs.
        /// </summary>
        public bool Device { get; init; }

        public const string DeviceMemory = "24G";
        public const string DeviceSmp = "16";

        /// <summary>The UEFI firmware: $OVMF, else the first of <see cref="OvmfCandidates"/> that exists; null if none.</summary>
        public static string FindOvmf()
        {
            string firmware = Environment.GetEnvironmentVariable("OVMF");
            return string.IsNullOrEmpty(firmware) ? OvmfCandidates.FirstOrDefault(File.Exists) : firmware;
        }

        /// <summary>Whether this user may use KVM.</summary>
        public static bool KvmUsable()
        {
            try
            {
                using var kvm = new FileStream("/dev/kvm", FileMode.Open, FileAccess.ReadWrite);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>The arguments after the program's name; throws InvalidOperationException without UEFI firmware.</summary>
        public List<string> Arguments()
        {
            if (Device)
                return DeviceArguments();
            // x86-64-v2 is the kernel's ISA floor (1-boot/machine/boot/entry.S); TCG's default qemu64 model lacks it.
            // host-cache-info shows the host's caches in CPUID instead of QEMU's made-up ones (a 16 MiB L3): the GC caps gen0
            // at the L3 (Tech-Debt R40).
            var args = new List<string>
            {
                "-machine", Gpu == Gpu.Venus ? "q35,memory-backend=ram" : "q35", "-cpu", "max,host-cache-info=on", "-m", Memory, "-smp", Smp,
                "-cdrom", Image, "-boot", "order=d",            // the CD first: a data disk is not bootable
                "-device", "isa-debug-exit,iobase=0xf4,iosize=0x04",
                "-device", "virtio-net-pci,netdev=net0,disable-legacy=on",
            };
            if (!Reboots)
                args.Add("-no-reboot");
            else
                args.AddRange(HardwareWatchdog);
            foreach (string device in InputDevices.Where(d => VirtioKeyboard || !d.Contains("keyboard", StringComparison.Ordinal)))
                args.AddRange(["-device", device]);
            args.AddRange(["-netdev", UserNetwork()]);
            args.AddRange(["-accel", !Tcg && KvmUsable() ? "kvm" : "tcg"]);
            if (Disk != null)
            {
                args.AddRange(["-drive", $"file={Disk},if=none,id=disk0,format=raw{(KeepDiskWrites ? "" : ",snapshot=on")}",
                               "-device", "virtio-blk-pci,drive=disk0,disable-legacy=on"]);
            }
            if (Gpu == Gpu.TwoD)
                args.AddRange(["-vga", "none", "-device", $"virtio-vga,disable-legacy=on{DisplayOptions}"]);
            else if (Gpu == Gpu.Venus)
            {
                args.AddRange(["-object", $"memory-backend-memfd,id=ram,size={Memory}", "-vga", "none",
                               "-device", $"virtio-gpu-gl-pci,blob=true,venus=true,hostmem={HostMem}{DisplayOptions}"]);
            }
            if (Uefi)
                args.AddRange(["-bios", FindOvmf() ?? throw new InvalidOperationException("no OVMF firmware found; set OVMF=<path>")]);
            return args;
        }

        private List<string> DeviceArguments() =>
        [
            "-machine", "q35,i8042=off", "-cpu", "max,host-cache-info=on", "-m", Memory, "-smp", Smp,
            "-cdrom", Image, "-boot", "order=d", .. Reboots ? HardwareWatchdog : ["-no-reboot"],
            "-serial", "none", "-parallel", "none",
            "-device", "virtio-net-pci,netdev=net0,disable-legacy=on",
            "-netdev", UserNetwork(),
            "-vga", "none", "-device", "VGA,xres=2560,yres=1440",
            "-device", "qemu-xhci,id=xhci", "-device", "usb-hub,bus=xhci.0,port=1",
            "-device", "usb-kbd,bus=xhci.0,port=1.1", "-device", "usb-mouse,bus=xhci.0,port=1.2", "-device", "usb-tablet,bus=xhci.0,port=1.3",
            "-accel", !Tcg && KvmUsable() ? "kvm" : "tcg",
            "-bios", FindOvmf() ?? throw new InvalidOperationException("no OVMF firmware found; set OVMF=<path>"),
        ];
    }
}

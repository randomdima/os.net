using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Devices;
using OsNet.Drivers.Pci;
using OsNet.Drivers.Usb;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// Starts every input device the PCI scan found (they are services started on first use), so input works from boot:
    /// virtio-input devices and the USB controllers, whose keyboards and mice are found on their own threads. Shows the
    /// lock state on virtio and USB keyboards' LEDs. Its description for the shell includes the cursor's.
    /// </summary>
    internal sealed class InputDevices(IEnumerable<VirtioInput> devices, IServiceProvider services, InputService input, PointerCursorService cursor, ILogger<InputDevices> logger) : IHostedService
    {
        private VirtioInput[] _devices = [];
        private XhciController[] _controllers = [];

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _devices = devices.ToArray();
            foreach (VirtioInput device in _devices)
                logger.LogInformation("{Kind}: {Name}", device.Kind, device.Name);
            _controllers = StartUsb();
            input.LocksChanged += ShowLocks;
            return Task.CompletedTask;
        }

        private void ShowLocks(KeyModifiers modifiers)
        {
            bool caps = (modifiers & KeyModifiers.CapsLock) != 0, num = (modifiers & KeyModifiers.NumLock) != 0;
            foreach (VirtioInput device in _devices)
                device.SetLeds(caps, num);
            foreach (XhciController controller in _controllers)
                controller.SetLeds(num, caps);
        }

        /// <summary>Each controller on its own: one that cannot be driven is logged and left out.</summary>
        private XhciController[] StartUsb()
        {
            var started = new List<XhciController>();
            foreach (string name in services.GetRequiredService<PciDeviceList>().Devices.Where(d => d.Driver == "xhci").Select(d => d.Name))
            {
                try
                {
                    started.Add(services.GetRequiredKeyedService<XhciController>(name));
                }
                catch (Exception e)                                     // one controller's failure must not stop the host
                {
                    logger.LogWarning("{Name}: not started: {Type}: {Message}", name, e.GetType().Name, e.Message);
                }
            }
            return started.ToArray();
        }

        /// <summary>One line per device and one for the cursor, for the shell's <c>input</c>.</summary>
        /// <param name="usbDetails">Every USB device's interfaces and HID report descriptors (<c>input usb</c>), not only those of devices without a driver.</param>
        public string Describe(bool usbDetails = false)
        {
            var text = new StringBuilder();
            foreach (VirtioInput device in _devices)
            {
                device.ReclaimStatus();
                text.Append($"  {device.Kind}: {device.Name}, {device.Events} events, {device.LedReports} LED reports\n");
            }
            foreach (XhciController controller in _controllers)
            {
                text.Append($"  {controller.Name}: {controller.Ports} ports, {controller.Events} events\n");
                foreach (string device in controller.Describe(usbDetails))
                    text.Append($"    {device}\n");
            }
            text.Append($"  ps2 keyboard: {Nucleus.KeyboardLeds(-1)} LED reports\n");
            return text.Append(cursor.Describe()).ToString();
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            input.LocksChanged -= ShowLocks;
            return Task.CompletedTask;
        }
    }
}

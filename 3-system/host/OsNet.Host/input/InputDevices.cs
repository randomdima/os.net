using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Devices;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// Starts every input device the PCI scan found (they are services started on first use), so input works from boot,
    /// and shows the lock state on the keyboards' LEDs. Its description for the shell includes the cursor's.
    /// </summary>
    internal sealed class InputDevices(IEnumerable<VirtioInput> devices, InputService input, PointerCursorService cursor, ILogger<InputDevices> logger) : IHostedService
    {
        private VirtioInput[] _devices = [];

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _devices = devices.ToArray();
            foreach (VirtioInput device in _devices)
                logger.LogInformation("{Kind}: {Name}", device.Kind, device.Name);
            input.LocksChanged += ShowLocks;
            return Task.CompletedTask;
        }

        private void ShowLocks(KeyModifiers modifiers)
        {
            foreach (VirtioInput device in _devices)
                device.SetLeds((modifiers & KeyModifiers.CapsLock) != 0, (modifiers & KeyModifiers.NumLock) != 0);
        }

        /// <summary>One line per device and one for the cursor, for the shell's <c>input</c>.</summary>
        public string Describe()
        {
            var text = new StringBuilder();
            foreach (VirtioInput device in _devices)
            {
                device.ReclaimStatus();
                text.Append($"  {device.Kind}: {device.Name}, {device.Events} events, {device.LedReports} LED reports\n");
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

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>Starts every input device the PCI scan found (they are services started on first use), so input works from boot.</summary>
    internal sealed class InputDevices(IEnumerable<VirtioInput> devices, ILogger<InputDevices> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            foreach (VirtioInput device in devices)
                logger.LogInformation("{Kind}: {Name}", device.Kind, device.Name);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

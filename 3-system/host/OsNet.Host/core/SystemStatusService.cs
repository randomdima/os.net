using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using OsNet.Apps;
using OsNet.Network;

namespace OsNet.Host
{
    /// <summary>
    /// The host's <see cref="ISystemStatus"/>: the nucleus's CPU and memory counters, the managed heap's, the network stack's
    /// address, the image and its trial from the kernel command line and the nucleus; the boot ID, drawn as it is made.
    /// </summary>
    internal sealed class SystemStatusService(NetworkStack network, IConfiguration configuration) : ISystemStatus
    {
        private readonly string _bootId = Guid.NewGuid().ToString("N");

        public SystemStatus Sample()
        {
            Nucleus.CpuValues(out ulong up, out int processors, out ulong idle, out ulong switches);
            Nucleus.Memory(out ulong managed, out ulong free, out _);
            bool networkUp = network.HasInterface && network.Address != 0;
            return new SystemStatus
            {
                BootId = _bootId,
                UptimeNanoseconds = (long)up,
                Processors = processors,
                BusyNanoseconds = (long)Math.Max(0, (double)up * processors - idle),
                ContextSwitches = (long)switches,
                MemoryBytes = (long)managed,
                MemoryFreeBytes = (long)free,
                HeapBytes = GC.GetTotalMemory(forceFullCollection: false),
                Collections = GC.CollectionCount(0),
                NetworkUp = networkUp,
                NetworkAddress = networkUp ? IPv4.Format(network.Address) : null,
                ImageBuild = configuration["image:build"],
                ImageSource = configuration["image:source"],
                ReloadBoot = configuration.GetValue("reload:boot", 0),
                TrialSeconds = configuration.GetValue("reload:trial", 0),
                TrialSecondsLeft = Nucleus.ReloadTrial(),
            };
        }
    }

    /// <summary>Samples <see cref="ISystemStatus"/> into <see cref="StatusHistory"/> once a second from the host's start.</summary>
    internal sealed class StatusSampler(ISystemStatus status, StatusHistory history) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(ISystemStatusHistory.IntervalMilliseconds));
            do
                history.Add(status.Sample());
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
    }
}

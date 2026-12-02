using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OsNet.Devices;
using OsNet.Network;
using OsNet.Runtime;

namespace OsNet.Host
{
    /// <summary>The network's supervision (section <c>Recovery</c>, e.g. <c>Recovery.UnreachableSeconds=60</c>; Remote-Diagnostics-Plan.md A7).</summary>
    /// <remarks>
    /// The thresholds are measured against the device (§9, A7): after a reload its link and DHCP take about 7 s, and the
    /// network service waits at most 10 s for a link and 9 s for DHCP, so 30 s without proof is three unanswered probes past
    /// the slowest start. The machine's reset waits five minutes, beyond a router's restart, and gives the interface nine
    /// resets first.
    /// </remarks>
    public sealed class RecoveryOptions
    {
        public const string Section = "Recovery";

        /// <summary>Whether the network is supervised; by default on a guarded boot (<see cref="NucleusLifetime.Guarded"/>).</summary>
        public bool? Enabled { get; set; }

        /// <summary>How often the gateway is asked for, while nothing else proved the machine reachable.</summary>
        public int ProbeSeconds { get; set; } = 10;

        /// <summary>A silence this long resets the interface (its driver's <see cref="INetworkReset"/>); 0 never.</summary>
        public int InterfaceResetSeconds { get; set; } = 30;

        /// <summary>A silence this long resets the machine into its own image, the stick on the device; 0 never.</summary>
        public int UnreachableSeconds { get; set; } = 300;
    }

    /// <summary>
    /// Keeps a guarded boot reachable (Remote-Diagnostics-Plan.md A7): probes the gateway while nothing else proves the
    /// machine reachable (<see cref="NetworkStack.ReachableAt"/>), resets the interface when a silence lasts, and resets the
    /// machine, with the cause sealed in the boot record, when it lasts longer still (<see cref="ReachabilityWatch"/>).
    /// </summary>
    /// <remarks>
    /// The admin service is reached only through the network, and no one is at the device: a boot that has lost it can only
    /// end itself. A reset brings back the stick, whose own boot is supervised the same way.
    /// </remarks>
    internal sealed class NetworkSupervisor(IServiceProvider services, NetworkStack stack, IOptions<RecoveryOptions> options,
        IOptions<NetworkOptions> network, ILogger<NetworkSupervisor> logger) : IHostedService
    {
        private const int TickMilliseconds = 1000;

        private readonly ManualResetEventSlim _stopping = new ManualResetEventSlim();
        private Thread _thread;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            RecoveryOptions settings = options.Value;
            if (!(settings.Enabled ?? NucleusLifetime.Guarded) || !stack.HasInterface)
                return Task.CompletedTask;
            logger.LogInformation("Network supervision: the gateway probed every {Probe} s while silent; the interface reset after {Reset} s of silence, the machine after {Unreachable} s",
                settings.ProbeSeconds, settings.InterfaceResetSeconds, settings.UnreachableSeconds);
            _thread = new Thread(() => Supervise(settings)) { IsBackground = true, Name = "network supervision" };
            _thread.Start();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping.Set();
            return Task.CompletedTask;
        }

        private void Supervise(RecoveryOptions settings)
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            long probeMilliseconds = settings.ProbeSeconds * 1000L;
            var watch = new ReachabilityWatch(stack.NowMilliseconds, settings.InterfaceResetSeconds * 1000L, settings.UnreachableSeconds * 1000L);
            long nextProbe = 0, lastReset = -1;
            while (!_stopping.Wait(TickMilliseconds))
            {
                long now = stack.NowMilliseconds, reachableAt = stack.ReachableAt;
                if (now - reachableAt >= probeMilliseconds && now >= nextProbe && stack.ProbeGateway())
                    nextProbe = now + probeMilliseconds;
                if (lastReset >= 0 && reachableAt > lastReset)
                {
                    logger.LogInformation("{Interface}: reachable again {Seconds:F1} s after its reset", network.Value.Interface, (reachableAt - lastReset) / 1000.0);
                    lastReset = -1;
                }
                bool judged = stack.Address == 0 || stack.Gateway != 0;
                switch (watch.Decide(now, reachableAt, judged))
                {
                    case ReachabilityWatch.Action.ResetInterface:
                        logger.LogWarning("{Interface}: no proof of reachability for {Seconds} s ({State}); resetting the interface",
                            network.Value.Interface, watch.SilentMilliseconds / 1000, State());
                        if (!stack.ResetInterface())
                            logger.LogWarning("{Interface}: its driver has no reset", network.Value.Interface);
                        lastReset = stack.NowMilliseconds;
                        break;
                    case ReachabilityWatch.Action.ResetMachine:
                        string cause = $"network: no proof of reachability for {watch.SilentMilliseconds / 1000} s ({State()}); resetting the machine";
                        logger.LogCritical("{Cause}", cause);
                        Nucleus.RecoveryReset(cause);
                        return;
                }
            }
        }

        /// <summary>What the reset's line says of the network: the address, the gateway, the link, the probes, the resets.</summary>
        private string State()
        {
            string link = services.GetKeyedService<INetworkInterface>(network.Value.Interface) is INetworkLink l ? (l.LinkUp ? "link up" : "link down") : "no link state";
            return $"address {(stack.Address == 0 ? "none" : IPv4.Format(stack.Address))}, gateway {(stack.Gateway == 0 ? "none" : IPv4.Format(stack.Gateway))}, "
                + $"{link}, {stack.ProbesSent} probes, {stack.InterfaceResets} interface resets, last proof "
                + (stack.ReachableAt < 0 ? "never" : $"{(stack.NowMilliseconds - stack.ReachableAt) / 1000} s ago");
        }
    }
}

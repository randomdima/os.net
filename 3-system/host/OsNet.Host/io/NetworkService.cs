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
    /// <summary>The network's configuration (section <c>Network</c>, e.g. <c>Network.Dns.Server=10.0.2.2</c> on the kernel command line).</summary>
    public sealed class NetworkOptions
    {
        public const string Section = "Network";

        /// <summary>The interface the stack runs on.</summary>
        public string Interface { get; set; } = "net0";

        /// <summary>Whether starting waits for DHCP (the tests); otherwise it configures in the background.</summary>
        public bool WaitForAddress { get; set; }

        public int DhcpAttempts { get; set; } = 3;

        /// <summary>How long DHCP waits for an interface's link to come up (a cable, autonegotiation) before trying anyway.</summary>
        public int LinkWaitSeconds { get; set; } = 10;

        /// <summary>The address the previous nucleus held (a reload's hint, Remote-Diagnostics-Plan.md §3.5): DHCP asks for it first.</summary>
        public string PreviousAddress { get; set; }

        public DnsResolverOptions Dns { get; set; } = new DnsResolverOptions();
    }

    /// <summary>
    /// Attaches the configured interface to the system's network stack when the host starts and gets it an address by
    /// DHCP once its link is up, in the background unless asked to wait; detaches it when the host stops. An interface
    /// whose driver fails to start is logged, and the network is then loopback only.
    /// </summary>
    internal sealed class NetworkService(IServiceProvider services, NetworkStack stack, DnsResolver resolver, IOptions<NetworkOptions> options,
        ILogger<NetworkService> logger) : IHostedService
    {
        private const int DhcpTimeoutMilliseconds = 3000;

        private INetworkInterface _interface;
        private Thread _configuration;
        private volatile bool _stopping;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            NetworkOptions settings = options.Value;
            resolver.Options = settings.Dns;
            try
            {
                _interface = services.GetKeyedService<INetworkInterface>(settings.Interface);
            }
            catch (Exception e)                                 // a driver that refused its device must not stop the host
            {
                logger.LogWarning("{Interface}: not started: {Type}: {Message}; only loopback works", settings.Interface, e.GetType().Name, e.Message);
                return Task.CompletedTask;
            }
            if (_interface == null)
            {
                logger.LogWarning("No network interface {Interface}; only loopback works", settings.Interface);
                return Task.CompletedTask;
            }
            stack.Attach(_interface);
            _configuration = new Thread(() => Configure(settings)) { IsBackground = true, Name = "dhcp" };
            _configuration.Start();
            if (settings.WaitForAddress)
                _configuration.Join();
            return Task.CompletedTask;
        }

        private void Configure(NetworkOptions settings)
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            WaitForLink(settings);
            uint previous = IPv4.TryParse(settings.PreviousAddress, out uint address) ? address : 0;
            for (int attempt = 1; attempt <= settings.DhcpAttempts && !_stopping; attempt++)
            {
                if (stack.ConfigureByDhcp(DhcpTimeoutMilliseconds, previous, out bool acknowledged))
                {
                    if (previous != 0)
                    {
                        logger.LogInformation(acknowledged ? "{Interface}: the previous address {Address} acknowledged (DHCP INIT-REBOOT)"
                            : "{Interface}: the previous address {Address} refused; discovered a new one", settings.Interface, settings.PreviousAddress);
                    }
                    logger.LogInformation("{Interface}: {Address}/{Prefix} via DHCP, gateway {Gateway}, DNS {Dns}", settings.Interface,
                        IPv4.Format(stack.Address), System.Numerics.BitOperations.PopCount(stack.SubnetMask),
                        IPv4.Format(stack.Gateway), IPv4.Format(stack.DnsServer));
                    return;
                }
            }
            if (!_stopping)
                logger.LogWarning("{Interface}: no DHCP answer after {Attempts} attempts", settings.Interface, settings.DhcpAttempts);
        }

        private void WaitForLink(NetworkOptions settings)
        {
            if (_interface is not INetworkLink link || link.LinkUp)
                return;
            long deadline = Environment.TickCount64 + settings.LinkWaitSeconds * 1000L;
            while (!link.LinkUp && !_stopping && Environment.TickCount64 < deadline)
                Thread.Sleep(100);
            if (!link.LinkUp && !_stopping)
                logger.LogWarning("{Interface}: no link after {Seconds} s; trying DHCP anyway", settings.Interface, settings.LinkWaitSeconds);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            if (_interface != null)
                stack.Detach(_interface);           // a DHCP exchange still running fails, and its lease is not applied
            return Task.CompletedTask;
        }
    }
}

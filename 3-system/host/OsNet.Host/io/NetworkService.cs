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

        public DnsResolverOptions Dns { get; set; } = new DnsResolverOptions();
    }

    /// <summary>
    /// Attaches the configured interface to the system's network stack when the host starts and gets it an address by
    /// DHCP, in the background unless asked to wait; detaches it when the host stops.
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
            _interface = services.GetKeyedService<INetworkInterface>(settings.Interface);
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
            for (int attempt = 1; attempt <= settings.DhcpAttempts && !_stopping; attempt++)
            {
                if (stack.ConfigureByDhcp(DhcpTimeoutMilliseconds))
                {
                    logger.LogInformation("{Interface}: {Address}/{Prefix} via DHCP, gateway {Gateway}, DNS {Dns}", settings.Interface,
                        IPv4.Format(stack.Address), System.Numerics.BitOperations.PopCount(stack.SubnetMask),
                        IPv4.Format(stack.Gateway), IPv4.Format(stack.DnsServer));
                    return;
                }
            }
            if (!_stopping)
                logger.LogWarning("{Interface}: no DHCP answer after {Attempts} attempts", settings.Interface, settings.DhcpAttempts);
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

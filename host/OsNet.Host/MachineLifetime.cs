using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace OsNet.Host
{
    /// <summary>
    /// The host's lifetime is the machine's: no process signals reach init, unlike the console lifetime's SIGINT and
    /// SIGTERM. It stops through <see cref="IHostApplicationLifetime"/> (the shell, <c>IPowerControl</c>).
    /// </summary>
    internal sealed class MachineLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

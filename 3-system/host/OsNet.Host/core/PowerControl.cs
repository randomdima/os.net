using System.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Power;

namespace OsNet.Host
{
    /// <summary>
    /// <see cref="IPowerControl"/> over <see cref="IHostApplicationLifetime"/>: a request stops the host, and
    /// <see cref="Program"/> carries it out once every service has stopped.
    /// </summary>
    internal sealed class PowerControl(IHostApplicationLifetime lifetime, ILogger<PowerControl> logger) : IPowerControl
    {
        private const int None = -1;

        private int _requested = None;

        /// <remarks>The first request wins.</remarks>
        public void Request(PowerAction action)
        {
            if (Interlocked.CompareExchange(ref _requested, (int)action, None) != None)
                return;
            logger.LogInformation("{Action} requested: stopping the host", action);
            lifetime.StopApplication();
        }

        /// <summary>Powers off, reboots or reloads if that was requested; otherwise returns.</summary>
        public void Perform()
        {
            switch (Volatile.Read(ref _requested))
            {
                case (int)PowerAction.PowerOff:
                    Nucleus.PowerOff();
                    break;
                case (int)PowerAction.Reboot:
                    Nucleus.Reboot();
                    break;
                case (int)PowerAction.Reload:
                    Nucleus.Reload();
                    Nucleus.Reboot();           // nothing was prepared: the machine's own image instead
                    break;
            }
        }
    }
}

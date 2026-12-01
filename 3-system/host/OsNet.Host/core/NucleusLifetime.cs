using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using OsNet.Runtime;

namespace OsNet.Host
{
    /// <summary>
    /// The host's start and stop as the nucleus sees them: it tells the nucleus when every service has started, stops the
    /// host when the nucleus asks (its tests stop a host they started), and feeds the nucleus's watchdog while it is on.
    /// </summary>
    internal sealed class NucleusLifetime(IHostApplicationLifetime lifetime) : IHostedService
    {
        private const int PollMilliseconds = 1000;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            lifetime.ApplicationStarted.Register(Nucleus.Started);
            new Thread(WaitForStopRequest) { IsBackground = true, Name = "stop requests" }.Start();
            int feedMilliseconds = Nucleus.WatchdogFeed();
            if (feedMilliseconds > 0)
                new Thread(() => FeedWatchdog(feedMilliseconds)) { IsBackground = true, Name = "watchdog" }.Start();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <remarks>Polls, so the thread ends within a second of the host stopping by itself.</remarks>
        private void WaitForStopRequest()
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            while (!lifetime.ApplicationStopping.IsCancellationRequested)
            {
                if (Nucleus.WaitForStop(PollMilliseconds) != 0)
                {
                    lifetime.StopApplication();
                    return;
                }
            }
        }

        /// <remarks>
        /// A thread of its own that does nothing else: it proves that the host's threads are scheduled and its runtime
        /// answers, through the services' stop too, and ends once the host has stopped.
        /// </remarks>
        private void FeedWatchdog(int milliseconds)
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            while (!lifetime.ApplicationStopped.IsCancellationRequested)
            {
                Thread.Sleep(milliseconds);
                milliseconds = Nucleus.WatchdogFeed();
                if (milliseconds == 0)
                    return;
            }
        }
    }
}

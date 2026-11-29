using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OsNet.Apps;
using OsNet.Drivers.Pci;
using OsNet.Network;
using OsNet.Power;
using OsNet.Runtime;

namespace OsNet.Host
{
    /// <summary>
    /// Runs shell sessions one after another on a dedicated thread, as getty does: a session that ends is followed by a
    /// new one. A failed session is logged and restarted, until <see cref="ShellOptions.MaxFailures"/> failures within
    /// the window: then the host stops with exit code 1 and the nucleus's recovery shell takes over.
    /// </summary>
    internal sealed class ShellService(IAppManager apps, IPowerControl power, IConfiguration configuration,
        IHostApplicationLifetime lifetime, PciDeviceList devices, NetworkStack network, DnsResolver resolver, GpuCommands gpu, InputService input, InputDevices inputDevices,
        IOptions<ShellOptions> options, ILogger<ShellService> logger) : IHostedService
    {
        /// <summary>Apps run on the shell's thread, and RyuJIT compiles on the calling thread's stack (deeply, for Roslyn).</summary>
        private const int StackBytes = 1024 * 1024;

        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

        private readonly TaskCompletionSource _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!options.Value.Enabled)
            {
                _stopped.TrySetResult();
                return Task.CompletedTask;
            }
            new Thread(Supervise, StackBytes) { Name = "shell" }.Start();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (!options.Value.Enabled)
                return;
            Nucleus.ReturnConsole();
            try
            {
                await _stopped.Task.WaitAsync(StopTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("The shell is still busy; stopping without it");
            }
        }

        private void Supervise()
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            try
            {
                var policy = new RestartPolicy(options.Value.MaxFailures, options.Value.FailureWindowSeconds * 1000L);
                logger.LogInformation("Shell ready {Milliseconds} ms after boot", Environment.TickCount64);
                while (!lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    try
                    {
                        new ShellSession(apps, power, configuration, lifetime, devices, network, resolver, gpu, input, inputDevices).Run();
                    }
                    catch (Exception e)
                    {
                        if (!policy.RecordFailure(Environment.TickCount64))
                        {
                            logger.LogCritical(e, "The shell failed {Failures} times within {Seconds} s: stopping the host for the recovery shell",
                                options.Value.MaxFailures, options.Value.FailureWindowSeconds);
                            Environment.ExitCode = 1;
                            lifetime.StopApplication();
                            return;
                        }
                        logger.LogError(e, "The shell failed; restarting it");
                    }
                }
            }
            finally
            {
                _stopped.TrySetResult();
            }
        }
    }
}

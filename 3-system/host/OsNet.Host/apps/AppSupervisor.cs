using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Runtime;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// Keeps the apps <c>Apps:Supervise</c> names running (Remote-Diagnostics-Plan.md A7): one that ends, however it ended,
    /// is started again, and one whose health check (<c>NAME@PORT/PATH</c>) fails <see cref="SupervisedApp.FailuresToRestart"/>
    /// times in a row is stopped and started again. On the device the admin service is the only way in, so the host, which
    /// outlives its apps and starts them, watches it; the app cannot watch itself, and the client cannot restart what it
    /// reaches only through it.
    /// </summary>
    /// <remarks>
    /// <para>Only an app that ran under the supervisor is started again: <c>Apps:Start</c> starts it first, and a host whose
    /// configuration starts no apps (the suites' hosts) supervises nothing.</para>
    /// <para>Five ends within ten minutes stop the restarts (<see cref="RestartPolicy"/>): a crash loop is logged as such, and
    /// on a guarded boot the machine resets into its own image (<see cref="Nucleus.RecoveryReset"/>), whose service is known
    /// to work, since a boot without its way in is unreachable however its network fares.</para>
    /// </remarks>
    internal sealed class AppSupervisor(AppManager apps, IConfiguration configuration, ILogger<AppSupervisor> logger) : IHostedService
    {
        private const int TickMilliseconds = 1000;
        private const int CheckTimeoutMilliseconds = 5000;
        private const int MaxEnds = 5;
        private const long EndsWindowMilliseconds = 10 * 60 * 1000;
        /// <summary>How long a restart waits for the ended instance to unload: a private assembly loads in one live context at a time.</summary>
        private const long UnloadWaitMilliseconds = 10_000;

        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
        private Task _loop = Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            List<SupervisedApp> supervised = Parse(configuration["Apps:Supervise"]);
            if (supervised.Count == 0)
                return Task.CompletedTask;
            string[] started = (configuration["Apps:Start"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Replace('+', ' ').Split(' ')[0]).ToArray();
            foreach (SupervisedApp app in supervised)
                app.Seen = started.Contains(app.Name, StringComparer.Ordinal);
            logger.LogInformation("Apps:Supervise: {Apps} restarted when they end{Checks}", string.Join(", ", supervised),
                supervised.Any(app => app.Port != 0) ? $", or after {SupervisedApp.FailuresToRestart} failed health checks {SupervisedApp.ProbeSeconds} s apart" : "");
            _loop = Task.Run(() => SuperviseAsync(supervised, _stopping.Token));
            return Task.CompletedTask;
        }

        /// <summary>Before the app manager stops the apps (this service starts after it, so it stops before it): nothing is restarted.</summary>
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping.Cancel();
            try
            {
                await _loop.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private List<SupervisedApp> Parse(string list)
        {
            var supervised = new List<SupervisedApp>();
            foreach (string spec in (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (SupervisedApp.Parse(spec) is { } app)
                    supervised.Add(app);
                else
                    logger.LogWarning("Apps:Supervise: {Spec} is not NAME or NAME@PORT/PATH", spec);
            }
            return supervised;
        }

        private async Task SuperviseAsync(List<SupervisedApp> supervised, CancellationToken stopping)
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            var ends = supervised.ToDictionary(app => app, _ => new RestartPolicy(MaxEnds, EndsWindowMilliseconds));
            var endedAt = new Dictionary<SupervisedApp, long>();
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TickMilliseconds, stopping);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                long now = Environment.TickCount64;
                IReadOnlyList<IRunningApp> running = apps.Running;
                foreach (SupervisedApp app in supervised)
                {
                    IRunningApp instance = running.FirstOrDefault(r => r.Name == app.Name && r.State is AppState.Running);
                    if (instance != null)
                    {
                        app.Running(instance.Id, now);
                        endedAt.Remove(app);
                        if (app.ProbeDue(now) && app.Checked(await HealthyAsync(app, stopping)))
                        {
                            logger.LogWarning("App {Name} ({Id}): {Failures} health checks of http://127.0.0.1:{Port}{Path} failed in a row; restarting it",
                                app.Name, instance.Id, app.Failures, app.Port, app.Path);
                            await apps.StopAsync((RunningApp)instance);
                        }
                        continue;
                    }
                    if (!app.Seen || running.Any(r => r.Name == app.Name && r.State == AppState.Stopping) || stopping.IsCancellationRequested)
                        continue;
                    if (!endedAt.TryGetValue(app, out long ended))
                    {
                        endedAt[app] = ended = now;
                        if (!ends[app].RecordFailure(now))
                        {
                            GiveUp(app);
                            app.Seen = false;
                            continue;
                        }
                    }
                    if (running.Any(r => r.Name == app.Name && r.State == AppState.Unloading) && now - ended < UnloadWaitMilliseconds)
                        continue;
                    // Whatever the start did, the next time no instance runs is another end, counted: an instance that dies
                    // between two rounds is never seen running (the device's first A7 run restarted one 119 times uncounted).
                    Restart(app);
                    endedAt.Remove(app);
                }
            }
        }

        private void Restart(SupervisedApp app)
        {
            try
            {
                IRunningApp started = apps.Start(app.Name);
                if (started == null)
                    logger.LogError("App {Name} ended and cannot be started again: no app of that name", app.Name);
                else
                    logger.LogWarning("App {Name} ended; started again as {Id} (Apps:Supervise)", app.Name, started.Id);
            }
            catch (Exception e)
            {
                logger.LogError(e, "App {Name} ended and could not be started again", app.Name);
            }
        }


        private void GiveUp(SupervisedApp app)
        {
            string cause = $"apps: {app.Name} ended {MaxEnds} times within {EndsWindowMilliseconds / 60_000} minutes; not started again";
            if (!NucleusLifetime.Guarded)
            {
                logger.LogError("{Cause}", cause);
                return;
            }
            logger.LogCritical("{Cause}; resetting the machine", cause);
            Nucleus.RecoveryReset(cause + "; resetting the machine");
        }

        /// <summary>Whether <c>GET PATH</c> on the app's port answers within the timeout, over loopback (<see cref="SupervisedApp.Healthy"/>).</summary>
        private static async Task<bool> HealthyAsync(SupervisedApp app, CancellationToken stopping)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(CheckTimeoutMilliseconds);
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, app.Port, timeout.Token);
                NetworkStream stream = client.GetStream();
                byte[] request = Encoding.ASCII.GetBytes($"GET {app.Path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(request, timeout.Token);
                byte[] answer = new byte[64];
                int length = 0;
                while (length < 12)
                {
                    int read = await stream.ReadAsync(answer.AsMemory(length), timeout.Token);
                    if (read == 0)
                        break;
                    length += read;
                }
                return SupervisedApp.Healthy(Encoding.ASCII.GetString(answer, 0, length));
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or System.IO.IOException)
            {
                return false;
            }
        }
    }
}

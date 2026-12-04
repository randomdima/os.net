using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Network;
using OsNet.Power;
using OsNet.Runtime;

namespace OsNet.Host
{
    /// <summary>Makes shell sessions: the console's (<see cref="ShellService"/>), and apps' over their own reader and writer (<see cref="IShell"/>).</summary>
    internal sealed class ShellSessions(IAppManager apps, IPowerControl power, IConfiguration configuration, IHostApplicationLifetime lifetime,
        SystemInformationService information, IAppMetrics metrics, SettingsStore settings, NetworkStack network, DnsResolver resolver, GpuCommands gpu, InputService input,
        InputDevices inputDevices, VirtualHid virtualHid, ISystemStatus status, ReloadParticipants reload, ILogger<ShellSessions> logger) : IShell
    {
        /// <summary>Apps run on the session's thread, and RyuJIT compiles on the calling thread's stack (deeply, for Roslyn).</summary>
        public const int StackBytes = 1024 * 1024;

        /// <summary>A session over <paramref name="reader"/> and <paramref name="writer"/>; the console's when both are null.</summary>
        public ShellSession Create(TextReader reader = null, TextWriter writer = null)
            => new ShellSession(apps, power, configuration, lifetime, information, metrics, settings, network, resolver, gpu, input, inputDevices, virtualHid, status, reload, reader, writer);

        public Task RunSessionAsync(TextReader reader, TextWriter writer, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentNullException.ThrowIfNull(writer);
            ShellSession session = Create(reader, writer);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Not the caller's flow: what the session runs is no app's own, so App.Current stays unset on its thread.
            var thread = new Thread(() =>
            {
                ThreadRoles.Set(ThreadRoles.Role.Service);
                try
                {
                    session.Run(cancellationToken);
                    ended.TrySetResult();
                }
                catch (Exception e)
                {
                    logger.LogError(e, "A shell session failed");      // the caller may only print the message, and not to the log
                    ended.TrySetException(e);
                }
            }, StackBytes) { Name = "shell session", IsBackground = true };
            thread.UnsafeStart();
            return ended.Task;
        }
    }
}

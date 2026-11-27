using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Runtime;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// Answers the engine's questions for assemblies a load context cannot find (Tech-Debt S26): the nucleus does not read
    /// the disk, so a thread that meets an unknown name waits while this one reads it through the file system.
    /// </summary>
    internal sealed unsafe class AssemblyResolverService(AppManager apps, ILogger<AssemblyResolverService> logger) : IHostedService
    {
        private volatile bool _stopping;
        private Thread _thread;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _thread = new Thread(Serve) { Name = "assembly resolver", IsBackground = true };
            _thread.UnsafeStart();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            Nucleus.StopAssemblyRequests();
            return Task.CompletedTask;
        }

        private void Serve()
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            var buffer = new char[256];
            while (!_stopping)
            {
                int context;
                int length;
                fixed (char* chars = buffer)
                    length = Nucleus.WaitAssemblyRequest(&context, chars, buffer.Length, 1000);
                if (length < 0 || _stopping)
                    continue;
                string name = new string(buffer, 0, Math.Min(length, buffer.Length));
                bool found = false;
                try
                {
                    found = apps.Resolve(context, name);
                }
                catch (Exception e)
                {
                    logger.LogWarning("Cannot provide {Name} for app {Context}: {Message}", name, context, e.Message);
                }
                Nucleus.AnswerAssemblyRequest(found ? 1 : 0);
            }
        }
    }
}

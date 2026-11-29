using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Runtime;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// The trusted universe's side of copying calls (OS-Plan.md §3.11, D44): a thread takes the calls isolated apps send the
    /// host (imports and calls of exported services, exports, crash reports) and answers each on the thread pool, over the
    /// host's registry of exports.
    /// </summary>
    internal sealed class IsolationBroker(AppManager apps, ILogger<IsolationBroker> logger) : IHostedService, ICrossHost
    {
        private Thread _thread;
        private volatile bool _stopping;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            CrossBroker.Local.Host = this;
            _thread = new Thread(Receive) { IsBackground = true, Name = "isolation broker" };
            _thread.UnsafeStart();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            return Task.CompletedTask;
        }

        private unsafe void Receive()
        {
            ThreadRoles.Set(ThreadRoles.Role.Service);
            while (!_stopping)
            {
                byte* bytes = null;
                int length = 0, source = 0;
                long call = Nucleus.CrossReceive(&bytes, &length, &source, 1000);
                if (call <= 0)
                {
                    if (call < 0)
                        return;
                    continue;
                }
                byte[] request = CrossChannel.Take(bytes, length);
                ThreadPool.UnsafeQueueUserWorkItem(static state =>
                {
                    (long call, byte[] request, int source) = state;
                    var reply = new CrossWriter(source);
                    CrossBroker.Local.Dispatch(source, request, reply);
                    CrossChannel.Reply(call, reply.Written);
                }, (call, request, source), preferLocal: false);
            }
        }

        public IRevocable Import(int client, string name, Type contract) => apps.Exports.ImportRevocable(name, contract);

        public void Export(int owner, string name, Type contract, object service)
        {
            RunningApp app = apps.FindRunning(owner) ?? throw new InvalidOperationException("no running app " + owner);
            apps.Exports.AddRemote(app, name, contract, service);
            logger.LogInformation("Isolated app {Name} ({Id}) exports {Service} as {Contract}", app.Name, owner, name, contract.Name);
        }

        public void Crashed(int owner, string message) => apps.OnCrash(owner);
    }
}

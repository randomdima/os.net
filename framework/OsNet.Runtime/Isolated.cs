using System;
using System.Threading;
using OsNet.Apps;

namespace OsNet.Runtime
{
    /// <summary>
    /// The app side of an isolated universe (OS-Plan.md §3.11, P9): an untrusted app with its own copies of the framework,
    /// which reaches services of other apps and of the host through copying proxies (<see cref="CrossBroker"/>).
    /// </summary>
    public static class Isolated
    {
        /// <summary>
        /// Called by the engine on the isolated app's first thread, before its entry point: the universe's one app becomes
        /// <see cref="App.Current"/> for all its threads, and its broker starts taking the host's calls.
        /// </summary>
        public static void Enter(int id, string name, string baseDirectory)
        {
            var app = new IsolatedApp(id, name, baseDirectory);
            CrossBroker.Local.Universe = id;
            CrossBroker.Local.Stopping = app.RequestStop;
            App.SetUniverseApp(app);
            AppHost.OnCrash(_ => NotifyCrashed());
            var broker = new Thread(CrossBroker.Local.Serve) { IsBackground = true, Name = "isolation broker" };
            broker.UnsafeStart();
        }

        /// <summary>Tells the host that an exception nothing handled ended one of this app's threads: it stops the app.</summary>
        /// <remarks>A host that no longer listens (the app is being torn down) is not an error here.</remarks>
        private static void NotifyCrashed()
        {
            var request = new CrossWriter(0);
            request.WriteInt32(CrossBroker.CrashedRequest);
            request.WriteString(App.Current?.Name);
            try
            {
                CrossChannel.Call(0, request.Written, "host");
            }
            catch (Exception e) when (e is ServiceRevokedException or TimeoutException or InvalidOperationException)
            {
            }
        }
    }

    /// <summary>The one app of an isolated universe, as it sees its scope.</summary>
    internal sealed class IsolatedApp : IAppEnvironment, IServiceProvider
    {
        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
        private readonly CopyingServiceExports _exports;

        public IsolatedApp(int id, string name, string baseDirectory)
        {
            Id = id;
            Name = name;
            BaseDirectory = baseDirectory;
            _exports = new CopyingServiceExports(this);
        }

        public int Id { get; }
        public string Name { get; }
        public string BaseDirectory { get; }
        public CancellationToken Stopping => _stopping.Token;
        public IServiceProvider Services => this;

        public object GetService(Type serviceType)
            => serviceType == typeof(IServiceExports) ? _exports : serviceType == typeof(IAppEnvironment) ? this : null;

        public void RequestStop() => _stopping.Cancel();
    }

    /// <summary>
    /// <see cref="IServiceExports"/> in an isolated universe: imports are copying proxies of the host's registry, exports
    /// are offered to it by handle, and wrapped objects stay here, reached by handle from other universes.
    /// </summary>
    internal sealed class CopyingServiceExports(IAppEnvironment app) : IServiceExports
    {
        private const int Host = 0;

        public void Export<TContract>(string name, TContract service) where TContract : class
        {
            ArgumentNullException.ThrowIfNull(service);
            CopyingProxies.Find(typeof(TContract));
            int handle = CrossBroker.Local.Register(new Revocable<TContract>(service, app, name), typeof(TContract), Host);
            var request = new CrossWriter(Host);
            request.WriteInt32(CrossBroker.ExportRequest);
            request.WriteString(name);
            request.WriteString(CopyingProxies.NameOf(typeof(TContract)));
            request.WriteInt32(handle);
            CrossErrors.ThrowIfFailed(new CrossReader(CrossChannel.Call(Host, request.Written, name), Host), name);
        }

        public TContract Import<TContract>(string name) where TContract : class
        {
            var request = new CrossWriter(Host);
            request.WriteInt32(CrossBroker.ImportRequest);
            request.WriteString(name);
            request.WriteString(CopyingProxies.NameOf(typeof(TContract)));
            var reply = new CrossReader(CrossChannel.Call(Host, request.Written, name), Host);
            CrossErrors.ThrowIfFailed(reply, name);
            int handle = reply.ReadInt32();
            return handle < 0 ? null : CopyingProxies.Create<TContract>(new CrossRemote(Host, handle, name));
        }

        public TContract Wrap<TContract>(TContract target) where TContract : class
        {
            ArgumentNullException.ThrowIfNull(target);
            return (TContract)RevocableProxies.Create(typeof(TContract), new Revocable<TContract>(target, app, typeof(TContract).Name));
        }
    }
}

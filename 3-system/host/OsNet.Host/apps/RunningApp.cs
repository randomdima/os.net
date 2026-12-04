using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OsNet.Apps;
using OsNet.Platform;
using OsNet.Runtime;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// One started app and its scope (OS-Plan.md §3.7): its load context (whose id is the app's), a cancellation token, a
    /// service container, the descriptors it opens and the services it exports. The app's first thread runs its entry
    /// point, or a host-aware app's hosted services, with <see cref="App.Current"/> set to this.
    /// </summary>
    /// <remarks>
    /// An isolated app (§3.11) has no container here: its universe has its own scope, which it reaches the host's services
    /// from by copying proxies. Its id is its universe's; its first thread is the engine's, in that universe.
    /// </remarks>
    internal sealed class RunningApp : IRunningApp, IAppEnvironment
    {
        /// <summary>RyuJIT compiles on the calling thread's stack, deeply for Roslyn; committed as it grows.</summary>
        private const int StackBytes = 4 * 1024 * 1024;

        private readonly AppManager _manager;
        /// <summary>Dropped with the scope: registrations on it may be the app's delegates, which would keep its code.</summary>
        private CancellationTokenSource _stopping = new CancellationTokenSource();
        private readonly TaskCompletionSource<int> _completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly AppDescriptor _descriptor;
        private ServiceProvider _services;
        private int _state = (int)AppState.Running;
        private int _scopeDisposed;
        private Task<int> _stop;

        public RunningApp(AppManager manager, int id, AppDescriptor descriptor, string commandLine, bool isolated, AppStartOptions options = null)
        {
            _manager = manager;
            _descriptor = descriptor;
            Id = id;
            CommandLine = commandLine;
            Isolated = isolated;
            StartedAt = Environment.TickCount64;
            if (options is { CaptureOutput: true })
                _output = new AppOutput(options.OutputCapacity, options.ForwardOutput);
        }

        private readonly AppOutput _output;

        public IAppOutput Output => _output;

        public int Id { get; }
        public bool Isolated { get; }
        public string Name => _descriptor.Name;
        public string CommandLine { get; }
        public string BaseDirectory => _descriptor.BaseDirectory;

        /// <summary>Whether the app's <c>deps.json</c> lists Blazor Native's components: its unload empties Blazor's shared caches of it.</summary>
        public bool UsesBlazor => _descriptor.Assemblies.ContainsKey("BlazorNative.Components");
        public long StartedAt { get; }
        public CancellationToken Stopping => Volatile.Read(ref _stopping)?.Token ?? new CancellationToken(canceled: true);
        public Task<int> Completion => _completion.Task;
        public IServiceProvider Services => _services;
        public int OpenDescriptors => SystemAbi.Descriptors.CountOwnedBy(Id);
        public IReadOnlyDictionary<string, string> RuntimeProperties => _descriptor.RuntimeProperties;

        public AppState State
        {
            get
            {
                if ((AppState)Volatile.Read(ref _state) == AppState.Unloading && Nucleus.ContextState(Id) == 2)
                    Volatile.Write(ref _state, (int)AppState.Unloaded);
                return (AppState)Volatile.Read(ref _state);
            }
        }

        /// <summary>Builds the app's container and starts its first thread, outside the caller's execution context.</summary>
        public void Start(IServiceCollection hostFacades)
        {
            if (!Isolated)
                _services = hostFacades.BuildServiceProvider();
            if (_output != null)
            {
                var sink = new TextSinkDescriptor(_output);
                SystemAbi.Descriptors.SetStandard(Id, new EmptyInputDescriptor(), sink, sink);
            }
            var thread = new Thread(Main, StackBytes) { Name = Name, IsBackground = true };
            thread.UnsafeStart();
        }

        private void Main()
        {
            ThreadRoles.Set(ThreadRoles.Role.App);
            Nucleus.SetThreadOwner(Id);
            int exitCode;
            using (App.Enter(this))
            {
                try
                {
                    if (Isolated)
                        exitCode = Nucleus.RunIsolated(Id, CommandLine, BaseDirectory);
                    else
                    {
                        exitCode = Nucleus.RunContext(Id, CommandLine);
                        if (exitCode == -3)
                            exitCode = RunHostAware();
                    }
                }
                catch (Exception e)
                {
                    Console.WriteLine($"{Name}: {e.Message}");
                    exitCode = IAppManager.Crashed;
                }
            }
            Nucleus.SetThreadOwner(0);       // what ending the app costs is the host's, and nothing is charged to it after its unload
            _manager.Ended(this, exitCode);
        }

        /// <summary>
        /// A host-aware app (<see cref="IAppStartup"/>): its registrations join the host's facades in its own container, and
        /// its hosted services run until it is stopped.
        /// </summary>
        private int RunHostAware()
        {
            nint startupType = Nucleus.StartupType(Id, Name);
            if (startupType == 0)
            {
                Console.WriteLine($"{Name}: no entry point and no [assembly: AppStartup]");
                return IAppManager.Crashed;
            }
            var startup = (IAppStartup)Activator.CreateInstance(Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr(startupType)));
            IServiceCollection services = _manager.HostFacades(this);
            startup.ConfigureServices(services);
            ServiceProvider facades = _services;
            _services = services.BuildServiceProvider();
            facades.Dispose();
            var started = new List<IHostedService>();
            try
            {
                foreach (IHostedService service in _services.GetServices<IHostedService>())
                {
                    service.StartAsync(Stopping).GetAwaiter().GetResult();
                    started.Add(service);
                }
                Stopping.WaitHandle.WaitOne();
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
            {
            }
            finally
            {
                for (int i = started.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        started[i].StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(5));
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine($"{Name}: stopping {started[i].GetType().Name}: {e.Message}");
                    }
                }
            }
            return 0;
        }

        /// <summary>Asks the app to stop (its token), once.</summary>
        public bool Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, (int)AppState.Stopping, (int)AppState.Running) != (int)AppState.Running)
                return false;
            _manager.Changed();
            Volatile.Read(ref _stopping)?.Cancel();
            if (Isolated)
                _ = Task.Run(AskToStop);
            return true;
        }

        /// <summary>An isolated app's token is its universe's: its broker cancels it when asked.</summary>
        private void AskToStop()
        {
            try
            {
                var request = new CrossWriter(Id);
                request.WriteInt32(CrossBroker.StopRequest);
                CrossChannel.Call(Id, request.Written, Name);
            }
            catch (Exception e) when (e is ServiceRevokedException or TimeoutException or InvalidOperationException)
            {
            }
        }

        public Task<int> StopAsync()
        {
            lock (_completion)
                return _stop ??= _manager.StopAsync(this);
        }

        /// <summary>
        /// Ends the scope: revokes the app's exports, closes its descriptors (waking threads blocked on them), releases what
        /// host services keep for it (its Vulkan instances, with whatever GPU work they had in flight) and disposes its
        /// container; then its load context may be unloaded. Nothing the host keeps of the app references its objects
        /// after this.
        /// </summary>
        /// <returns>How many descriptors were closed.</returns>
        public int DisposeScope()
        {
            if (Interlocked.Exchange(ref _scopeDisposed, 1) != 0)
                return 0;
            _manager.Exports.RevokeOwnedBy(Id);
            int closed = SystemAbi.Descriptors.CloseOwnedBy(Id);
            if (_output != null)
                SystemAbi.Descriptors.ClearStandard(Id);
            _manager.ReleaseResources(this);
            if (Isolated)
            {
                CrossBroker.Local.Forget(Id);
                closed += SystemNativeSocketEvents.CloseOwnedBy(Id);
            }
            try
            {
                _services?.Dispose();
            }
            catch (Exception e)
            {
                Console.WriteLine($"{Name}: disposing its services: {e.Message}");
            }
            _services = null;
            Interlocked.Exchange(ref _stopping, null)?.Dispose();
            return closed;
        }

        public void Complete(int exitCode)
        {
            Interlocked.CompareExchange(ref _state, (int)AppState.Stopping, (int)AppState.Running);
            if (_completion.TrySetResult(exitCode))
                _manager.Changed();
        }

        public void MarkUnloading()
        {
            Volatile.Write(ref _state, (int)AppState.Unloading);
            _manager.Changed();
        }
    }
}

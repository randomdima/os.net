using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Devices;
using OsNet.Runtime;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// <see cref="IAppManager"/> over load contexts (OS-Plan.md §3.7). Starting an app gives it a load context, provides the
    /// assemblies it references from the disk (shared libraries to the shared context, its own to its context), and runs it
    /// on a thread of its own. Stopping it cancels its token, waits a while, closes its descriptors (which wakes threads
    /// blocked on them), disposes its scope and unloads its context. An app whose thread fails is stopped the same way.
    /// </summary>
    /// <remarks>
    /// An untrusted app (<c>-i</c> before its name, or listed in <c>Apps:Isolated</c>) runs isolated (§3.11, P9): in a type
    /// universe of its own, given every assembly it references, reaching services through copying proxies
    /// (<see cref="IsolationBroker"/>); its end tears the universe down, which ends whatever threads it left.
    /// </remarks>
    internal sealed class AppManager : IAppManager, IHostedService
    {
        /// <summary>How long a stopped app gets to return by itself, before and after its descriptors close.</summary>
        private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(3);

        private static AppManager s_instance;

        private readonly AppCatalog _catalog = new AppCatalog();
        private readonly List<RunningApp> _running = new List<RunningApp>();
        private readonly ILoggerFactory _loggers;
        private readonly IConfiguration _configuration;
        private readonly ILogger _logger;
        private readonly IAppResources[] _resources;
        private readonly ScreenService _screen;
        private readonly InputService _input;

        private readonly IServiceProvider _hostServices;

        public AppManager(ServiceExports exports, ILoggerFactory loggers, IConfiguration configuration, IEnumerable<IAppResources> resources, ScreenService screen,
            InputService input, IServiceProvider hostServices)
        {
            _hostServices = hostServices;
            _screen = screen;
            _input = input;
            Exports = exports;
            _resources = resources.ToArray();
            _loggers = loggers;
            _configuration = configuration;
            _logger = loggers.CreateLogger<AppManager>();
            s_instance = this;
            AppHost.OnCrash(OnCrash);
            OsNet.Platform.SystemNativeSocketEvents.IsIsolatedApp = id => FindRunning(id) is { Isolated: true };
        }

        public ServiceExports Exports { get; }

        public IReadOnlyList<string> List() => _catalog.List();

        public IReadOnlyList<IRunningApp> Running
        {
            get
            {
                lock (_running)
                {
                    _running.RemoveAll(Gone);
                    return _running.ToArray();
                }
            }
        }

        /// <summary>An unloaded app leaves the list, and the scheduler forgets what its threads were charged.</summary>
        private static bool Gone(RunningApp app)
        {
            if (app.State != AppState.Unloaded)
                return false;
            Nucleus.ForgetThreadOwner(app.Id);
            return true;
        }

        public IRunningApp Find(string id)
        {
            IReadOnlyList<IRunningApp> running = Running;
            return int.TryParse(id, out int number)
                ? running.FirstOrDefault(app => app.Id == number)
                : running.FirstOrDefault(app => app.Name == id && app.State == AppState.Running);
        }

        /// <summary>The flag before an app's name that runs it isolated.</summary>
        public const string IsolatedFlag = "-i";

        /// <summary><paramref name="commandLine"/> without a leading <see cref="IsolatedFlag"/>, and whether it had one.</summary>
        public static string WithoutFlags(string commandLine, out bool isolated)
        {
            string trimmed = commandLine.TrimStart();
            isolated = trimmed == IsolatedFlag || trimmed.StartsWith(IsolatedFlag + " ", StringComparison.Ordinal);
            return isolated ? trimmed.Substring(IsolatedFlag.Length).TrimStart() : commandLine;
        }

        private bool IsUntrusted(string name)
            => _configuration["Apps:Isolated"] is { } list
                && list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(name, StringComparer.OrdinalIgnoreCase);

        private long _version;
        private TaskCompletionSource _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Version => Interlocked.Read(ref _version);

        public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
        {
            Task changed = Volatile.Read(ref _changed).Task;
            return Version != version ? Task.CompletedTask : changed.WaitAsync(cancellationToken);
        }

        /// <summary>An app started, changed state or ended: <see cref="Version"/> moves on and waiters wake.</summary>
        public void Changed()
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource previous;
            lock (_running)
            {
                Interlocked.Increment(ref _version);
                previous = _changed;
                _changed = next;
            }
            previous.TrySetResult();
        }

        public IRunningApp Start(string commandLine) => Start(commandLine, null);

        public IRunningApp Start(string commandLine, AppStartOptions options)
        {
            commandLine = WithoutFlags(commandLine, out bool isolated);
            string name = commandLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) is [string first, ..] ? first : "";
            AppDescriptor descriptor = name.Length == 0 ? null : _catalog.Find(name);
            if (descriptor == null)
                return null;
            foreach (string framework in descriptor.Frameworks)
            {
                if (!_catalog.HasFramework(framework))
                    throw new InvalidOperationException($"{name} needs the shared framework {framework}, which is not in {AppCatalog.SharedDirectory}");
            }
            isolated |= IsUntrusted(name);
            int id = isolated ? Nucleus.CreateIsolated(name) : Nucleus.CreateContext(name);
            if (id < 0)
                throw new InvalidOperationException($"cannot create a universe for {name}");
            if (!descriptor.InRamdisk)
                ProvideReferences(descriptor, id, isolated);
            CodeCacheService.BeforeApp(CacheName(name, isolated), id);
            var app = new RunningApp(this, id, descriptor, commandLine, isolated, options);
            lock (_running)
                _running.Add(app);
            app.Start(HostFacades(app));
            Changed();
            return app;
        }

        public int Run(string commandLine)
        {
            IRunningApp app = Start(commandLine);
            return app == null ? IAppManager.NotFound : app.Completion.GetAwaiter().GetResult();
        }

        /// <summary>Into the calling app's context; from outside any app, into a context of its own that is unloaded after.</summary>
        public unsafe int RunImage(ReadOnlySpan<byte> image, string arguments = "")
        {
            int caller = App.CurrentId;
            int context = caller != 0 ? caller : Nucleus.CreateContext("image");
            try
            {
                fixed (byte* bytes = image)
                fixed (char* chars = arguments)
                    return Nucleus.RunContextImage(context, bytes, image.Length, chars, arguments.Length);
            }
            finally
            {
                if (caller == 0)
                    Nucleus.UnloadContext(context);
            }
        }

        /// <summary>An isolated app's code is cached apart: a unit is linked only into the universe kind it was made in (OS-Plan.md D43).</summary>
        private static string CacheName(string name, bool isolated) => isolated ? "isolated/" + name : name;

        public RunningApp FindRunning(int id)
        {
            lock (_running)
                return _running.FirstOrDefault(candidate => candidate.Id == id);
        }

        /// <summary>Releases what host services keep for the app beyond its descriptors (its Vulkan instances); returns how many.</summary>
        public int ReleaseResources(RunningApp app)
        {
            int released = 0;
            foreach (IAppResources resources in _resources)
            {
                try
                {
                    int count = resources.ReleaseOwnedBy(app.Id);
                    if (count != 0)
                        _logger.LogInformation("App {Name} ({Id}): released its {Count} {Kind}", app.Name, app.Id, count, resources.Kind);
                    released += count;
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "App {Name} ({Id}): releasing its {Kind} failed", app.Name, app.Id, resources.Kind);
                }
            }
            return released;
        }

        /// <summary>What every app's container starts with: the host's app-facing services, as facades bound to the app.</summary>
        public IServiceCollection HostFacades(RunningApp app)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IAppEnvironment>(app);
            services.AddSingleton<IAppManager>(this);
            services.AddSingleton<IServiceExports>(new AppServiceExports(Exports, app));
            services.AddSingleton(_configuration);
            services.AddSingleton(_loggers);
            services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
            services.AddSingleton<IScreen>(_ => new AppScreen(_screen));
            services.AddSingleton<IInput>(_ => new AppInput(_input));
            services.AddSingleton<IDisplaySettings>(_ => _hostServices.GetRequiredService<DisplaySettingsService>());
            services.AddSingleton<IScreenCapture>(_ => _hostServices.GetRequiredService<ScreenCapture>());
            services.AddSingleton<IShell>(_ => _hostServices.GetRequiredService<ShellSessions>());     // late: the shell needs the app manager
            services.AddSingleton(_ => _hostServices.GetRequiredService<ISystemStatus>());
            services.AddSingleton(_ => _hostServices.GetRequiredService<ILogHistory>());
            services.AddSingleton(_ => _hostServices.GetRequiredService<ISystemInformation>());
            services.AddSingleton(_ => _hostServices.GetRequiredService<ISystemStatusHistory>());
            services.AddSingleton(_ => _hostServices.GetRequiredService<IAppMetrics>());
            services.AddSingleton(_ => _hostServices.GetRequiredService<ISettingsStore>());
            return services;
        }

        /// <summary>
        /// Hands the engine the app's assemblies from the disk before it runs, following static references: shared ones to
        /// the shared context, private ones to the app's; an isolated app's universe gets both. Assemblies it loads by name
        /// alone are asked for later (<see cref="Resolve"/>).
        /// </summary>
        private void ProvideReferences(AppDescriptor descriptor, int context, bool isolated)
        {
            var pending = new Stack<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending.Push(descriptor.Name);
            while (pending.Count != 0)
            {
                string assembly = pending.Pop();
                if (!seen.Add(assembly) || File.Exists("/system/" + assembly + ".dll"))
                    continue;
                byte[] image = ReadAssembly(descriptor, assembly, out int target);
                if (image == null || !ProvideImage(target == 0 && !isolated ? 0 : context, assembly, image))
                    continue;                   // not on the disk, or provided before with its references
                foreach (string reference in AppCatalog.References(image))
                    pending.Push(reference);
            }
        }

        /// <summary>A shared library from <c>/disk/shared</c> (<paramref name="context"/> 0), else the app's own copy (1).</summary>
        private byte[] ReadAssembly(AppDescriptor descriptor, string name, out int context)
        {
            string path = _catalog.SharedAssembly(name);
            context = 0;
            if (path == null)
            {
                path = descriptor?.PrivateAssembly(name);
                context = 1;
            }
            return path == null ? null : File.ReadAllBytes(path);
        }

        private static bool ProvideImage(int context, string name, byte[] image) => Nucleus.ProvideImage(context, name, image);

        /// <summary>An assembly the engine could not find for context <paramref name="context"/> (S26); true if one was provided.</summary>
        public bool Resolve(int context, string name)
        {
            RunningApp app = FindRunning(context);
            AppDescriptor descriptor = app == null ? null : _catalog.Find(app.Name);
            byte[] image = ReadAssembly(descriptor, name, out int target);
            return image != null && ProvideImage(target == 0 && app is not { Isolated: true } ? 0 : context, name, image);
        }

        /// <summary>
        /// The app's first thread returned: its scope ends with it, whatever threads it left behind. Its context is to unload
        /// at once (its private assemblies are free for the next app), and its code is read for the cache meanwhile: the
        /// engine keeps a context it is reading.
        /// </summary>
        public void Ended(RunningApp app, int exitCode)
        {
            int closed = app.DisposeScope();
            if (closed != 0)
                _logger.LogInformation("App {Name} ({Id}) ended with {Count} descriptors open; closed them", app.Name, app.Id, closed);
            app.Complete(exitCode);
            if (app.Isolated)
                Nucleus.TeardownIsolated(app.Id);
            else
                Nucleus.UnloadContext(app.Id);
            CodeCacheService.AfterApp(CacheName(app.Name, app.Isolated), app.Id);
            Unload(app);
        }

        public async Task<int> StopAsync(RunningApp app)
        {
            if (!app.Cancel())
                return await app.Completion;
            if (await Finished(app))
                return await app.Completion;
            int closed = app.DisposeScope();
            _logger.LogInformation("App {Name} ({Id}) did not stop within {Seconds} s; closed its {Count} descriptors", app.Name, app.Id, GracePeriod.TotalSeconds, closed);
            if (await Finished(app))
                return await app.Completion;
            if (app.Isolated)
            {
                int alive = Nucleus.TeardownIsolated(app.Id);
                _logger.LogInformation("App {Name} ({Id}) did not stop: its universe is torn down ({Alive} threads ended as they wait)", app.Name, app.Id, alive);
                if (await Finished(app))
                    return await app.Completion;
            }
            _logger.LogWarning("App {Name} ({Id}) still runs: its code stays loaded until its threads end", app.Name, app.Id);
            app.Complete(IAppManager.StoppedExitCode);
            Unload(app);
            return IAppManager.StoppedExitCode;
        }

        private static async Task<bool> Finished(RunningApp app)
        {
            try
            {
                await app.Completion.WaitAsync(GracePeriod);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        /// <summary>
        /// Asks the engine to unload the app's context, then collects until it is reclaimed: the first collection that finds
        /// nothing outside the app referencing its types or code frees them (finalizers of its objects run in between).
        /// </summary>
        /// <remarks>
        /// The first collections follow each other at once: each finalizable object of the app's types (a weak reference,
        /// a conditional weak table's container) keeps the context for one collection while its finalizer runs. Roslyn's
        /// context needed four collections, which the delays spread over 1.1 s while the next app already needed its
        /// memory. Later attempts back off, for threads still ending.
        /// </remarks>
        private void Unload(RunningApp app)
        {
            if (!app.Isolated)
            {
                Nucleus.UnloadContext(app.Id);         // an isolated universe asks for it once its last thread ended
                ClearSharedCaches(app);
            }
            app.MarkUnloading();
            const int ImmediateAttempts = 3;
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < (app.Isolated ? 8 : 5) + ImmediateAttempts && Nucleus.ContextState(app.Id) != 2; attempt++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (Nucleus.ContextState(app.Id) == 2)
                        break;
                    if (attempt >= ImmediateAttempts)
                        await Task.Delay(100 << (attempt - ImmediateAttempts));
                }
                if (app.State != AppState.Unloaded)
                    _logger.LogWarning("App {Name} ({Id}) is not unloaded: something outside it still references its types or code", app.Name, app.Id);
                else
                    Changed();
            });
        }

        /// <summary>System.Text.Json's handler that empties every options instance's metadata cache, as hot reload calls it.</summary>
        private static readonly Lazy<Action> s_clearJsonCaches = new(() =>
        {
            System.Reflection.MethodInfo clear = typeof(System.Text.Json.JsonSerializerOptions).Assembly
                .GetType("System.Text.Json.JsonSerializerOptionsUpdateHandler")?.GetMethod("ClearCache", [typeof(Type[])]);
            return clear == null ? null : () => clear.Invoke(null, [null]);
        });

        /// <summary>
        /// What the shared context's libraries cache about types they were handed: System.Text.Json's default options keep
        /// the metadata of each type an app serialized, which would keep the app's context loaded (Tech-Debt R41). Emptied
        /// whenever a trusted app unloads; the next serialization rebuilds what it needs. And Blazor's, which keep a Blazor
        /// app's component types and reflection (<see cref="OsNet.Runtime.SharedCaches"/>, Desktop-Plan.md DT3).
        /// </summary>
        private void ClearSharedCaches(RunningApp app)
        {
            try
            {
                s_clearJsonCaches.Value?.Invoke();
            }
            catch (Exception e)
            {
                _logger.LogWarning("Cannot clear System.Text.Json's caches: {Message}", e.Message);
            }
            if (!app.UsesBlazor)
                return;
            try
            {
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                int removed = OsNet.Runtime.SharedCaches.ForgetBlazor(app.Id);
                _logger.LogInformation("App {Name} ({Id}): {Count} entries of Blazor's caches forgotten in {Milliseconds:F0} ms", app.Name, app.Id, removed,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            catch (Exception e)
            {
                _logger.LogWarning("Cannot clear Blazor's caches of {Name}: {Message}", app.Name, e.Message);
            }
        }

        public void OnCrash(int id)
        {
            RunningApp app = FindRunning(id);
            if (app != null)
                _ = Task.Run(() => app.StopAsync());
        }

        /// <summary>
        /// Starts the apps <c>Apps:Start</c> lists (on the kernel command line <c>Apps.Start=mandelbrot+0,greetserver</c>:
        /// command lines separated by commas, a plus for a space, since the command line splits at spaces).
        /// </summary>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (_configuration["Apps:Start"] is not { } list)
                return Task.CompletedTask;
            foreach (string commandLine in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    IRunningApp app = Start(commandLine.Replace('+', ' '));
                    if (app == null)
                        _logger.LogWarning("Apps:Start: no app {CommandLine}", commandLine);
                    else
                        _logger.LogInformation("Apps:Start: started {Name} as {Id}", app.Name, app.Id);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException)
                {
                    _logger.LogWarning("Apps:Start: {CommandLine}: {Message}", commandLine, e.Message);
                }
            }
            return Task.CompletedTask;
        }

        /// <summary>The host stops: so do its apps.</summary>
        public Task StopAsync(CancellationToken cancellationToken)
            => Task.WhenAll(Running.Where(app => app.State == AppState.Running).Select(app => app.StopAsync()));

        /// <summary>For the nucleus's tests: runs <paramref name="commandLine"/> through the running host's app manager.</summary>
        public static int RunForNucleus(string commandLine) => s_instance?.Run(commandLine) ?? IAppManager.NotFound;

        /// <summary>For the nucleus's tests: starts <paramref name="commandLine"/>; its id, or -1.</summary>
        public static int StartForNucleus(string commandLine) => s_instance?.Start(commandLine)?.Id ?? -1;

        /// <summary>For the nucleus's tests: stops app <paramref name="id"/>; its exit code.</summary>
        public static int StopForNucleus(int id)
            => s_instance?.Find(id.ToString()) is { } app ? app.StopAsync().GetAwaiter().GetResult() : IAppManager.NotFound;
    }
}

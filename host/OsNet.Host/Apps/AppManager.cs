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
using OsNet.Runtime;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// <see cref="IAppManager"/> over load contexts (OS-Plan.md §3.7). Starting an app gives it a load context, provides the
    /// assemblies it references from the disk (shared libraries to the shared context, its own to its context), and runs it
    /// on a thread of its own. Stopping it cancels its token, waits a while, closes its descriptors (which wakes threads
    /// blocked on them), disposes its scope and unloads its context. An app whose thread fails is stopped the same way.
    /// </summary>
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

        public AppManager(ServiceExports exports, ILoggerFactory loggers, IConfiguration configuration)
        {
            Exports = exports;
            _loggers = loggers;
            _configuration = configuration;
            _logger = loggers.CreateLogger<AppManager>();
            s_instance = this;
            AppHost.OnCrash(OnCrash);
        }

        public ServiceExports Exports { get; }

        public IReadOnlyList<string> List() => _catalog.List();

        public IReadOnlyList<IRunningApp> Running
        {
            get
            {
                lock (_running)
                {
                    _running.RemoveAll(app => app.State == AppState.Unloaded);
                    return _running.ToArray();
                }
            }
        }

        public IRunningApp Find(string id)
        {
            IReadOnlyList<IRunningApp> running = Running;
            return int.TryParse(id, out int number)
                ? running.FirstOrDefault(app => app.Id == number)
                : running.FirstOrDefault(app => app.Name == id && app.State == AppState.Running);
        }

        public IRunningApp Start(string commandLine)
        {
            string name = commandLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) is [string first, ..] ? first : "";
            AppDescriptor descriptor = name.Length == 0 ? null : _catalog.Find(name);
            if (descriptor == null)
                return null;
            foreach (string framework in descriptor.Frameworks)
            {
                if (!_catalog.HasFramework(framework))
                    throw new InvalidOperationException($"{name} needs the shared framework {framework}, which is not in {AppCatalog.SharedDirectory}");
            }
            int id = Nucleus.CreateContext(name);
            if (!descriptor.InRamdisk)
                ProvideReferences(descriptor, id);
            CodeCacheService.BeforeApp(name, id);
            var app = new RunningApp(this, id, descriptor, commandLine);
            lock (_running)
                _running.Add(app);
            app.Start(HostFacades(app));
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
            return services;
        }

        /// <summary>
        /// Hands the engine the app's assemblies from the disk before it runs, following static references: shared ones to
        /// the shared context, private ones to the app's. Assemblies it loads by name alone are asked for later
        /// (<see cref="Resolve"/>).
        /// </summary>
        private void ProvideReferences(AppDescriptor descriptor, int context)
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
                if (image == null || !ProvideImage(target == 0 ? 0 : context, assembly, image))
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
            RunningApp app;
            lock (_running)
                app = _running.FirstOrDefault(candidate => candidate.Id == context);
            AppDescriptor descriptor = app == null ? null : _catalog.Find(app.Name);
            byte[] image = ReadAssembly(descriptor, name, out int target);
            return image != null && ProvideImage(target == 0 ? 0 : context, name, image);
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
            Nucleus.UnloadContext(app.Id);
            CodeCacheService.AfterApp(app.Name, app.Id);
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
        private void Unload(RunningApp app)
        {
            Nucleus.UnloadContext(app.Id);
            app.MarkUnloading();
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 5 && Nucleus.ContextState(app.Id) != 2; attempt++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (Nucleus.ContextState(app.Id) == 2)
                        break;
                    await Task.Delay(100 << attempt);
                }
                if (app.State != AppState.Unloaded)
                    _logger.LogWarning("App {Name} ({Id}) is not unloaded: something outside it still references its types or code", app.Name, app.Id);
            });
        }

        private void OnCrash(int id)
        {
            RunningApp app;
            lock (_running)
                app = _running.FirstOrDefault(candidate => candidate.Id == id);
            if (app != null)
                _ = Task.Run(() => app.StopAsync());
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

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

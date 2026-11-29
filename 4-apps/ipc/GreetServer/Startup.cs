using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OsNet.Apps;
using OsNet.Samples.Greeting;

[assembly: AppStartup(typeof(OsNet.Apps.GreetServer.Startup))]

namespace OsNet.Apps.GreetServer
{
    /// <summary>Registers the greeter and the hosted service that exports it.</summary>
    public sealed class Startup : IAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<Greeter>();
            services.AddHostedService<Exporter>();
        }
    }

    /// <summary>Exports the greeter as "greeter" while the app runs; the app manager revokes it when the app stops.</summary>
    internal sealed class Exporter(IServiceExports exports, Greeter greeter) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            exports.Export<IGreeter>("greeter", greeter);
            Console.WriteLine("greetserver: exported greeter");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Console.WriteLine($"greetserver: stopping after {greeter.Count} greetings");
            return Task.CompletedTask;
        }
    }

    /// <summary>The implementation: a type private to this app, which other apps reach only through the proxy.</summary>
    internal sealed class Greeter : IGreeter
    {
        private readonly List<IGreetingListener> _listeners = new List<IGreetingListener>();
        private int _count;

        public IList<string> Guests { get; } = new List<string>();

        public int Count => Volatile.Read(ref _count);

        public string Greet(string name)
        {
            Interlocked.Increment(ref _count);
            lock (Guests)
                Guests.Add(name);
            return $"Hello, {name}, from greetserver";
        }

        public async Task<string> GreetAsync(string name, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return Greet(name);
        }

        public GreetingCard Card(string name)
        {
            var card = new GreetingCard(name, Greet(name), DateTime.UtcNow);
            IGreetingListener[] listeners;
            lock (_listeners)
                listeners = _listeners.ToArray();
            foreach (IGreetingListener listener in listeners)
                listener.Greeted(card);
            return card;
        }

        public void Subscribe(IGreetingListener listener)
        {
            lock (_listeners)
                _listeners.Add(listener);
        }
    }
}

using System;
using Microsoft.Extensions.DependencyInjection;

namespace OsNet.Apps
{
    /// <summary>
    /// The entry of a host-aware app (OS-Plan.md §3.7), named by <see cref="AppStartupAttribute"/>: the app manager creates
    /// it, lets it register its services in the app's own container, then starts its hosted services and runs them until
    /// the app is stopped. An app with an entry point (<c>Main</c>) runs that instead.
    /// </summary>
    public interface IAppStartup
    {
        void ConfigureServices(IServiceCollection services);
    }

    /// <summary>Names an app assembly's <see cref="IAppStartup"/>.</summary>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class AppStartupAttribute(Type startupType) : Attribute
    {
        public Type StartupType => startupType;
    }
}

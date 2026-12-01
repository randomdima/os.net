using Microsoft.Extensions.Logging;

namespace Admin;

/// <summary>
/// ASP.NET's own logging into the host's loggers, and so the nucleus log, from warnings up: Kestrel's report of an
/// exception a request let escape (<c>fail: Microsoft.AspNetCore.Server.Kestrel: … An unhandled exception was thrown by
/// the application.</c> and its stack) among them. Below warnings it would log every request, the page's polls included.
/// </summary>
internal static class HostLogging
{
    public static ILoggingBuilder AddHostLoggers(this ILoggingBuilder logging, ILoggerFactory host)
        => logging.SetMinimumLevel(LogLevel.Warning).AddProvider(new Provider(host));

    private sealed class Provider(ILoggerFactory host) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => host.CreateLogger(categoryName);

        public void Dispose()
        {
        }
    }
}

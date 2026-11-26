using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace OsNet.Host
{
    /// <summary>Logs to the nucleus log, one line per entry (plus the exception, if any): <c>info: Category: message</c>.</summary>
    [ProviderAlias("Nucleus")]
    internal sealed class NucleusLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new NucleusLogger(categoryName);

        public void Dispose()
        {
        }
    }

    internal sealed class NucleusLogger(string category) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            string message = formatter(state, exception);
            Nucleus.Log(exception == null
                ? $"{Label(logLevel)}: {category}: {message}\n"
                : $"{Label(logLevel)}: {category}: {message}\n{exception}\n");
        }

        private static string Label(LogLevel logLevel) => logLevel switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            _ => "crit",
        };
    }

    public static class NucleusLoggerExtensions
    {
        public static ILoggingBuilder AddNucleusLog(this ILoggingBuilder builder)
        {
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, NucleusLoggerProvider>());
            return builder;
        }
    }
}

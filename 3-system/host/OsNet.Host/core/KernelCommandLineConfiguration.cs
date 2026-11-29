using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace OsNet.Host
{
    /// <summary>The kernel command line as an <see cref="IConfiguration"/> source (<see cref="KernelCommandLine"/>).</summary>
    internal sealed class KernelCommandLineConfigurationSource : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new KernelCommandLineConfigurationProvider();
    }

    internal sealed class KernelCommandLineConfigurationProvider : ConfigurationProvider
    {
        public override void Load()
        {
            var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> option in KernelCommandLine.Parse(Nucleus.CommandLine()))
                data[option.Key] = option.Value;
            Data = data;
        }
    }

    public static class KernelCommandLineConfigurationExtensions
    {
        public static IConfigurationBuilder AddKernelCommandLine(this IConfigurationBuilder builder)
            => builder.Add(new KernelCommandLineConfigurationSource());
    }
}

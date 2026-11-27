using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Drivers.Pci;
using OsNet.Platform;
using OsNet.Power;
using OsNet.Runtime;

namespace OsNet.Host
{
    /// <summary>
    /// The system host, which the nucleus runs at boot (OS-Plan.md §3.2): composes os.net's services (the terminal, the
    /// drivers the PCI enumerator matched, the file systems on their disks, the network on its interface) and runs the
    /// shell as a hosted service. When it returns, the nucleus falls back to its recovery shell.
    /// </summary>
    public static class Program
    {
        /// <returns>0 when stopped on request; 1 when the shell kept failing.</returns>
        public static async Task<int> Main(string[] args)
        {
            HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
            {
                Args = args,
                ApplicationName = "OsNet.Host",
            });
            builder.Configuration.AddKernelCommandLine();
            builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
            builder.Logging.AddNucleusLog();
            builder.Services.AddSingleton<IHostLifetime, MachineLifetime>();
            builder.Services.AddSingleton<IAppManager, AppManager>();
            builder.Services.AddSingleton<PowerControl>();
            builder.Services.AddSingleton<IPowerControl>(services => services.GetRequiredService<PowerControl>());
            builder.Services.AddSingleton(SystemAbi.FileSystem);
            builder.Services.AddSingleton(SystemAbi.Terminal);
            builder.Services.AddSingleton(SystemNetwork.Stack);
            builder.Services.AddSingleton(SystemNetwork.Resolver);
            builder.Services.AddPciDevices(new VirtioBlockDriver(), new VirtioNetDriver());
            builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.Section));
            builder.Services.Configure<NetworkOptions>(builder.Configuration.GetSection(NetworkOptions.Section));
            builder.Services.Configure<ShellOptions>(builder.Configuration.GetSection(ShellOptions.Section));
            builder.Services.AddHostedService<NucleusLifetime>();
            builder.Services.AddHostedService<TerminalService>();
            builder.Services.AddHostedService<StorageService>();
            builder.Services.AddHostedService<NetworkService>();
            if (builder.Configuration.GetValue<bool>("test"))
                builder.Services.AddHostedService<SelfTestService>();
            builder.Services.AddHostedService<ShellService>();

            using IHost host = builder.Build();
            PowerControl power = host.Services.GetRequiredService<PowerControl>();
            await host.RunAsync();
            power.Perform();
            return Environment.ExitCode;
        }
    }
}

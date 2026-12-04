using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Pci;
using OsNet.Host.Apps;
using OsNet.Platform;
using OsNet.Power;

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
            builder.Services.AddSingleton<ServiceExports>();
            builder.Services.AddSingleton<AppManager>();
            builder.Services.AddSingleton<IAppManager>(services => services.GetRequiredService<AppManager>());
            builder.Services.AddSingleton<PowerControl>();
            builder.Services.AddSingleton<IPowerControl>(services => services.GetRequiredService<PowerControl>());
            builder.Services.AddSingleton(SystemAbi.FileSystem);
            builder.Services.AddSingleton(SystemAbi.Terminal);
            builder.Services.AddSingleton(SystemNetwork.Stack);
            builder.Services.AddSingleton(SystemNetwork.Resolver);
            builder.Services.AddSingleton<GpuCommands>();
            builder.Services.AddSingleton<ShellSessions>();
            builder.Services.AddSingleton<OsNet.Apps.ISystemStatus, SystemStatusService>();
            builder.Services.AddSingleton<OsNet.Apps.ILogHistory, LogHistoryService>();
            builder.Services.AddSingleton<SystemInformationService>();
            builder.Services.AddSingleton<OsNet.Apps.ISystemInformation>(services => services.GetRequiredService<SystemInformationService>());
            builder.Services.AddSingleton<StatusHistory>(_ => new StatusHistory());
            builder.Services.AddSingleton<OsNet.Apps.ISystemStatusHistory>(services => services.GetRequiredService<StatusHistory>());
            builder.Services.AddHostedService<StatusSampler>();
            builder.Services.AddSingleton<OsNet.Apps.IAppMetrics, AppMetricsService>();
            builder.Services.AddSingleton<OsNet.Apps.IShell>(services => services.GetRequiredService<ShellSessions>());
            builder.Services.AddPciDevices(new VirtioBlockDriver(), new VirtioNetDriver(), new Rtl8125Driver(), new VirtioGpuDriver(), new VirtioInputDriver(),
                new XhciDriver { HidBootProtocol = string.Equals(builder.Configuration["Usb:HidProtocol"], "boot", StringComparison.OrdinalIgnoreCase) });
            builder.Services.AddRamDisks();
            builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.Section));
            builder.Services.Configure<NetworkOptions>(builder.Configuration.GetSection(NetworkOptions.Section));
            builder.Services.Configure<RecoveryOptions>(builder.Configuration.GetSection(RecoveryOptions.Section));
            builder.Services.Configure<ShellOptions>(builder.Configuration.GetSection(ShellOptions.Section));
            builder.Services.AddHostedService<NucleusLifetime>();
            builder.Services.AddSingleton<TerminalService>();
            builder.Services.AddHostedService(services => services.GetRequiredService<TerminalService>());
            builder.Services.AddSingleton<ScreenService>();
            builder.Services.AddSingleton(services => new DisplaySettingsService(builder.Configuration["Display:Scale"], line => Nucleus.Log(line + "\n"),
                () => services.GetRequiredService<ScreenService>()));
            builder.Services.AddSingleton<ScreenCapture>();
            // A pointer spans the GPU's display, else the console's firmware framebuffer, which the device shows until the AMD driver runs.
            builder.Services.AddSingleton(services => new InputService(() => services.GetRequiredService<ScreenService>().IsLent,
                () => services.GetRequiredService<ScreenService>().Mode is { Width: > 0 } mode ? mode
                    : services.GetRequiredService<TerminalService>().Framebuffer is { } console ? (console.Width, console.Height) : (0, 0),
                Nucleus.ConsoleType)
            {
                InitialLayout = builder.Configuration["Input:Layout"],
                ScreenOwner = () => services.GetRequiredService<ScreenService>().Owner,
                CurrentApp = () => OsNet.Runtime.App.CurrentId,
                ReturnRequested = () => services.GetRequiredService<ScreenService>().Back(),
            });
            builder.Services.AddSingleton<OsNet.Drivers.Input.IInputSink>(services => services.GetRequiredService<InputService>());
            builder.Services.AddSingleton(services => new VirtualHid(services.GetRequiredService<InputService>(), line => Nucleus.Log(line + "\n")));
            builder.Services.AddSingleton<InputDevices>();
            builder.Services.AddHostedService(services => services.GetRequiredService<InputDevices>());
            builder.Services.AddSingleton<PointerCursorService>();
            builder.Services.AddHostedService(services => services.GetRequiredService<PointerCursorService>());
            builder.Services.AddHostedService<Ps2KeyboardService>();
            builder.Services.AddSingleton<VulkanService>();
            builder.Services.AddHostedService(services => services.GetRequiredService<VulkanService>());
            builder.Services.AddSingleton<IAppResources>(services => services.GetRequiredService<VulkanService>());
            builder.Services.AddSingleton<AmdGpuService>();
            builder.Services.AddHostedService(services => services.GetRequiredService<AmdGpuService>());
            builder.Services.AddSingleton<IReloadParticipant>(services => services.GetRequiredService<AmdGpuService>());
            builder.Services.AddSingleton<ReloadParticipants>();
            builder.Services.AddHostedService<StorageService>();
            builder.Services.AddSingleton(_ => new SettingsStore(SettingsStore.SystemRules(OsNet.Drivers.Input.KeyboardLayout.Available),
                key => builder.Configuration[key.Replace('.', ':')], SettingsStore.DefaultPath, line => Nucleus.Log(line + "\n")));
            builder.Services.AddSingleton<OsNet.Apps.ISettingsStore>(services => services.GetRequiredService<SettingsStore>());
            builder.Services.AddHostedService<SettingsService>();      // after the disk is mounted
            builder.Services.AddHostedService<CodeCacheService>();
            builder.Services.AddHostedService<NetworkService>();
            builder.Services.AddHostedService<NetworkSupervisor>();
            builder.Services.AddHostedService(services => services.GetRequiredService<AppManager>());
            builder.Services.AddHostedService<AppSupervisor>();
            builder.Services.AddHostedService<IsolationBroker>();
            builder.Services.AddHostedService<AssemblyResolverService>();
            if (builder.Configuration.GetValue<bool>("test") && builder.Configuration.GetValue("SelfTests", true))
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

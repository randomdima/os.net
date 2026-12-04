using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Devices;

namespace Desktop.Development;

/// <summary>An app the fake app manager started: it runs until stopped, its output not captured.</summary>
public sealed class FakeApp(int id, string commandLine, FakeApps manager) : IRunningApp
{
    public readonly TaskCompletionSource<int> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What it was started with.</summary>
    public AppStartOptions Options;

    public int Id => id;
    public string Name => commandLine.Split(' ')[0];
    public string CommandLine => commandLine;
    public bool Isolated => false;
    public AppState State { get; set; } = AppState.Running;
    public long StartedAt { get; init; } = Environment.TickCount64;
    public int OpenDescriptors { get; set; }
    public IAppOutput Output { get; init; }

    /// <summary>What <see cref="FakeMetrics"/> charges it, moved by hand.</summary>
    public long CpuNanoseconds, AllocatedBytes;
    public int Threads = 1;
    public Task<int> Completion => Ended.Task;

    public Task<int> StopAsync()
    {
        State = AppState.Unloaded;
        Ended.TrySetResult(IAppManager.StoppedExitCode);
        manager.Changed();
        return Ended.Task;
    }
}

/// <summary>The host's app manager on the development machine: the installed apps are names, and a start runs nothing.</summary>
public sealed class FakeApps(params string[] installed) : IAppManager
{
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public readonly List<FakeApp> Apps = new();

    public long Version { get; private set; }

    public IReadOnlyList<string> List() => installed;

    public IReadOnlyList<IRunningApp> Running => Apps.Where(app => app.State != AppState.Unloaded).ToList();

    public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
        => Version != version ? Task.CompletedTask : _changed.Task.WaitAsync(cancellationToken);

    public void Changed()
    {
        Version++;
        TaskCompletionSource previous = _changed;
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    public IRunningApp Start(string commandLine) => Start(commandLine, null);

    public IRunningApp Start(string commandLine, AppStartOptions options)
    {
        var app = new FakeApp(Apps.Count + 10, commandLine, this) { Options = options };
        Apps.Add(app);
        Changed();
        return app;
    }

    public int Run(string commandLine) => throw new NotSupportedException();

    public int RunImage(ReadOnlySpan<byte> image, string arguments = "") => throw new NotSupportedException();

    public IRunningApp Find(string id)
        => Running.FirstOrDefault(app => app.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == id) ?? Running.FirstOrDefault(app => app.Name == id);
}

/// <summary>Captured output kept whole, written by hand.</summary>
public sealed class FakeOutput : IAppOutput
{
    private readonly System.Text.StringBuilder _text = new();
    private TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Written { get { lock (_text) return _text.Length; } }

    public long Oldest => 0;

    public string Read(long position)
    {
        lock (_text)
            return _text.ToString((int)Math.Min(position, _text.Length), _text.Length - (int)Math.Min(position, _text.Length));
    }

    public void Write(string text)
    {
        TaskCompletionSource previous;
        lock (_text)
        {
            _text.Append(text);
            (previous, _written) = (_written, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        previous.TrySetResult();
    }

    public Task WaitForOutputAsync(long position, CancellationToken cancellationToken = default)
    {
        lock (_text)
            return _text.Length > position ? Task.CompletedTask : _written.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>The host's per-app metrics over <see cref="FakeApps"/>: each app's fields, and a system share moved by hand.</summary>
public sealed class FakeMetrics(FakeApps apps, ISystemStatus status) : IAppMetrics
{
    public long SystemCpuNanoseconds, SystemAllocatedBytes;

    public AppMetrics Sample()
    {
        SystemStatus now = status.Sample();
        return new AppMetrics
        {
            UptimeNanoseconds = now.UptimeNanoseconds,
            BusyNanoseconds = now.BusyNanoseconds,
            Apps = [.. apps.Running.OfType<FakeApp>().Select(app => new AppUsage
            {
                Id = app.Id, Name = app.Name, State = app.State, StartedAt = app.StartedAt, Threads = app.Threads,
                CpuNanoseconds = app.CpuNanoseconds, AllocatedBytes = app.AllocatedBytes, OpenDescriptors = app.OpenDescriptors,
            })],
            System = new AppUsage { Id = 0, Name = "system", Threads = 12, CpuNanoseconds = SystemCpuNanoseconds, AllocatedBytes = SystemAllocatedBytes },
        };
    }
}

/// <summary>
/// The host's status history: samples added by hand (<see cref="Add"/>), or with <see cref="StartSampling"/> one a second
/// of a status, as the host takes them.
/// </summary>
public sealed class FakeStatusHistory : ISystemStatusHistory, IDisposable
{
    private readonly List<SystemStatus> _samples = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Timer _timer;

    public long Version { get; private set; }

    public IReadOnlyList<SystemStatus> Read(long afterUptimeNanoseconds = 0)
    {
        lock (_samples)
            return [.. _samples.Where(sample => sample.UptimeNanoseconds > afterUptimeNanoseconds)];
    }

    public void Add(SystemStatus sample)
    {
        TaskCompletionSource previous;
        lock (_samples)
        {
            _samples.Add(sample);
            if (_samples.Count > ISystemStatusHistory.Capacity)
                _samples.RemoveAt(0);
            Version++;
            (previous, _changed) = (_changed, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        previous.TrySetResult();
    }

    public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
    {
        lock (_samples)
            return Version != version ? Task.CompletedTask : _changed.Task.WaitAsync(cancellationToken);
    }

    public void StartSampling(ISystemStatus status)
    {
        Add(status.Sample());
        _timer = new Timer(_ => Add(status.Sample()), null, ISystemStatusHistory.IntervalMilliseconds, ISystemStatusHistory.IntervalMilliseconds);
    }

    public void Dispose() => _timer?.Dispose();
}

/// <summary>The log's history: text appended by hand.</summary>
public sealed class FakeLog : ILogHistory
{
    private readonly System.Text.StringBuilder _text = new();

    public long End { get { lock (_text) return _text.Length; } }

    public void Append(string text)
    {
        lock (_text)
            _text.Append(text);
    }

    public LogText Read(long position, int maxCharacters)
    {
        lock (_text)
        {
            long start = position < 0 || position > _text.Length ? 0 : position;
            int length = (int)Math.Min(maxCharacters, _text.Length - start);
            return new LogText { Start = start, Text = _text.ToString((int)start, length) };
        }
    }
}

/// <summary>What the machine is: a small virtual one, or with <see cref="Live"/> some of the development machine's facts.</summary>
public sealed class FakeInformation : ISystemInformation
{
    public bool Live { get; init; }

    public SystemInformation Read() => new()
    {
        Processor = new ProcessorInformation
        {
            Vendor = "AuthenticAMD", Model = Live ? "the development machine's processor" : "QEMU Virtual CPU", Family = 25, ModelNumber = 116, Stepping = 1,
            Processors = Live ? Environment.ProcessorCount : 4, InstructionSet = "x86-64-v3",
        },
        MemoryBytes = 512L << 20,
        PciDevices =
        [
            new PciDeviceInformation { Address = "00:00.0", VendorId = 0x8086, DeviceId = 0x1237, ClassCode = 0x060000, Kind = "host bridge" },
            new PciDeviceInformation { Address = "00:02.0", VendorId = 0x1af4, DeviceId = 0x1050, ClassCode = 0x030000, Kind = "display controller", Driver = "virtio-gpu", Name = "gpu0" },
            new PciDeviceInformation { Address = "00:03.0", VendorId = 0x1af4, DeviceId = 0x1041, ClassCode = 0x020000, Kind = "network controller", Driver = "virtio-net", Name = "net0" },
        ],
        Gpus = [new GpuInformation { Address = "00:02.0", VendorId = 0x1af4, DeviceId = 0x1050, Driver = "virtio-gpu" }],
        VulkanBackend = "Venus",
        Display = new DisplayInformation
        {
            Identity = new DisplayIdentity("QEMU Monitor", 520, 290, 1280, 800, 60_000), Width = 1280, Height = 800, RefreshMillihertz = 60_000,
        },
        Network = new NetworkInformation
        {
            Driver = "virtio-net", MacAddress = "52:54:00:12:34:56", Address = "10.0.2.15", SubnetMask = "255.255.255.0", Gateway = "10.0.2.2", DnsServer = "10.0.2.3",
        },
        OperatingSystem = "os.net",
        RuntimeVersion = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        ImageBuild = "0123456789abcdef",
        ImageSource = "development",
        BootId = "00112233445566778899aabbccddeeff",
        UptimeNanoseconds = Environment.TickCount64 * 1_000_000,
    };
}

/// <summary>
/// The host's settings store: the documented keys with the host's rules and built-in defaults (Desktop-Plan DT6), other
/// keys as given; kept in memory, or in a file of <c>KEY=VALUE</c> lines when given one, as the host keeps them.
/// </summary>
public sealed class FakeSettings : ISettingsStore
{
    private static readonly Dictionary<string, (string Default, Func<string, string> Normalize)> Rules = new()
    {
        [SettingKeys.DisplayScale] = ("200", value => value == "auto" ? value
            : int.TryParse(value.TrimEnd('%', ' '), out int percent) && percent is >= 100 and <= 400 && percent % 25 == 0 ? percent.ToString(System.Globalization.CultureInfo.InvariantCulture) : null),
        [SettingKeys.InputLayout] = ("us", value => value is "us" or "de" ? value : null),
        [SettingKeys.DesktopTheme] = ("dark", value => value is "dark" or "light" ? value : null),
        [SettingKeys.DesktopAccent] = ("sky", value => value is "sky" or "indigo" or "violet" or "rose" or "amber" or "emerald" ? value : null),
        [SettingKeys.RemoteMode] = ("local", value => value is "local" or "mirror" or "web" or "mirror+web" ? value : null),
        [SettingKeys.RemoteMirrorAddress] = ("0.0.0.0", Address),
        [SettingKeys.RemoteMirrorPort] = ("8082", Port),
        [SettingKeys.RemoteWebAddress] = ("0.0.0.0", Address),
        [SettingKeys.RemoteWebPort] = ("8083", Port),
    };

    private readonly SortedDictionary<string, string> _set = new(StringComparer.Ordinal);
    private readonly string _file;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="file">Where values set are kept and read back from; null for memory only.</param>
    public FakeSettings(string file = null)
    {
        _file = file;
        if (file != null && File.Exists(file))
        {
            foreach (string line in File.ReadAllLines(file))
            {
                int equals = line.IndexOf('=');
                if (equals > 0 && Normalize(line[..equals], line[(equals + 1)..]) is { } value)
                    _set[line[..equals]] = value;
            }
        }
    }

    public long Version { get; private set; }

    public string Get(string key)
    {
        lock (_set)
            return _set.TryGetValue(key, out string value) ? value : Rules.TryGetValue(key, out var rule) ? rule.Default : null;
    }

    public IReadOnlyList<Setting> List()
    {
        lock (_set)
        {
            return [.. Rules.Keys.Union(_set.Keys).Order(StringComparer.Ordinal).Select(key => new Setting
            {
                Key = key, Value = Get(key), Default = Rules.TryGetValue(key, out var rule) ? rule.Default : null, IsSet = _set.ContainsKey(key),
            })];
        }
    }

    public bool Set(string key, string value)
    {
        if (string.IsNullOrEmpty(key) || Normalize(key, value) is not { } normalized)
            return false;
        lock (_set)
            _set[key] = normalized;
        Changed();
        return true;
    }

    public bool Reset(string key)
    {
        if (string.IsNullOrEmpty(key))
            return false;
        lock (_set)
            _set.Remove(key);
        Changed();
        return true;
    }

    public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
    {
        lock (_set)
            return Version != version ? Task.CompletedTask : _changed.Task.WaitAsync(cancellationToken);
    }

    private static string Normalize(string key, string value)
        => value == null ? null : Rules.TryGetValue(key, out var rule) ? rule.Normalize(value.Trim()) : value;

    private void Changed()
    {
        TaskCompletionSource previous;
        lock (_set)
        {
            if (_file != null)
                File.WriteAllLines(_file, _set.Select(pair => pair.Key + "=" + pair.Value));
            Version++;
            (previous, _changed) = (_changed, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        previous.TrySetResult();
    }

    private static string Port(string value) => int.TryParse(value, out int port) && port is >= 1 and <= 65535 ? port.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    private static string Address(string value) => System.Net.IPAddress.TryParse(value, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        && value.Count(c => c == '.') == 3 ? address.ToString() : null;
}

/// <summary>The host's input service for its layouts only: the development machine's own platform gives the keys.</summary>
public sealed class FakeInput(FakeSettings settings) : IInput
{
    public string Layout => settings.Get(SettingKeys.InputLayout);

    public IReadOnlyList<string> Layouts { get; } = ["de", "us"];

    public IInputQueue Open() => throw new NotSupportedException("the development host's keys come from its own platform");

    public bool SetLayout(string name) => settings.Set(SettingKeys.InputLayout, name);
}

/// <summary>
/// The os.net app the desktop runs as, for the development host and the tests: its services are the fakes, as the host's
/// facades are an app's. Entered as the calling flow's app (<c>OsNet.Runtime.App.Enter</c>), it is what the views' guests,
/// started from that flow, find as <c>OsNet.Runtime.App.Services</c>, as on os.net, where they run in the desktop's app
/// (Desktop-Plan §4.3).
/// </summary>
public sealed class FakeSystem : IAppEnvironment, IDisposable
{
    public readonly FakeApps Apps;
    public readonly FakeStatus Status;
    public readonly FakeStatusHistory History = new();
    public readonly FakeMetrics Metrics;
    public readonly FakeLog Log = new();
    public readonly FakeInformation Information;
    public readonly FakeSettings Settings;
    private readonly ServiceProvider _services;
    private readonly CancellationTokenSource _stopping = new();

    public FakeSystem(FakeApps apps, FakeStatus status, FakeSettings settings = null)
    {
        (Apps, Status, Settings) = (apps, status, settings ?? new FakeSettings());
        Metrics = new FakeMetrics(apps, status);
        Information = new FakeInformation { Live = status.Live };
        _services = new ServiceCollection()
            .AddSingleton<IAppEnvironment>(this).AddSingleton<IAppManager>(Apps).AddSingleton<ISystemStatus>(Status)
            .AddSingleton<ISystemStatusHistory>(History).AddSingleton<IAppMetrics>(Metrics).AddSingleton<ILogHistory>(Log)
            .AddSingleton<ISystemInformation>(Information).AddSingleton<ISettingsStore>(Settings).AddSingleton<IInput>(new FakeInput(Settings))
            .BuildServiceProvider();
    }

    public int Id => 1;

    public string Name => "desktop";

    public string BaseDirectory => AppContext.BaseDirectory;

    public CancellationToken Stopping => _stopping.Token;

    public IServiceProvider Services => _services;

    public void Dispose()
    {
        _stopping.Cancel();
        History.Dispose();
        _services.Dispose();
    }
}

/// <summary>The host's status: fixed values the tests move by hand, or <see cref="Live"/> the development machine's own.</summary>
public sealed class FakeStatus : ISystemStatus
{
    public long Uptime = 3_723_000_000_000, Busy;

    /// <summary>This machine's uptime and processors, this process's CPU time and the GC's memory, instead of the fields.</summary>
    public bool Live { get; init; }

    public SystemStatus Sample()
    {
        if (!Live)
        {
            return new SystemStatus
            {
                UptimeNanoseconds = Uptime, Processors = 4, BusyNanoseconds = Busy, MemoryBytes = 512L << 20, MemoryFreeBytes = 128L << 20,
                HeapBytes = 20L << 20, NetworkUp = true, NetworkAddress = "10.0.2.15",
            };
        }
        GCMemoryInfo memory = GC.GetGCMemoryInfo();
        return new SystemStatus
        {
            UptimeNanoseconds = Environment.TickCount64 * 1_000_000, Processors = Environment.ProcessorCount,
            BusyNanoseconds = (long)Process.GetCurrentProcess().TotalProcessorTime.TotalNanoseconds,
            MemoryBytes = memory.TotalAvailableMemoryBytes, MemoryFreeBytes = memory.TotalAvailableMemoryBytes - Environment.WorkingSet,
            HeapBytes = GC.GetTotalMemory(false), NetworkUp = true, NetworkAddress = "127.0.0.1",
        };
    }
}

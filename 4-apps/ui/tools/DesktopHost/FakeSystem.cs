using System.Diagnostics;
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
    public int OpenDescriptors => 0;
    public IAppOutput Output => null;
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

    public IRunningApp Find(string id) => Apps.FirstOrDefault(app => app.Name == id);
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

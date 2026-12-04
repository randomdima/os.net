using OsNet.Apps;
using OsNet.Devices;

namespace Desktop;

/// <summary>What the sidebar's widgets show, as of one tick.</summary>
/// <param name="Now">Wall time in <see cref="Zone"/>'s offset.</param>
/// <param name="Zone"><c>UTC</c>, or <c>UTC+01:00</c> and the like: the offset the clock shows.</param>
/// <param name="CpuPercent">Busy share of every processor since the tick before.</param>
/// <param name="Busiest">
/// At most three running apps, busiest first: by CPU share since the tick before with the host's per-app metrics
/// (<c>busy 48%</c>), newest first without them (names alone).
/// </param>
public sealed record WidgetReadings(DateTimeOffset Now, string Zone, double CpuPercent, long MemoryUsedBytes, long MemoryBytes,
    int AppsRunning, IReadOnlyList<string> Busiest, bool NetworkUp, string NetworkAddress)
{
    public string Clock => Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    public string ShortClock => Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public string Date => Now.ToString("ddd d MMM", System.Globalization.CultureInfo.InvariantCulture);

    public int MemoryPercent => MemoryBytes <= 0 ? 0 : (int)Math.Round(100.0 * MemoryUsedBytes / MemoryBytes);

    /// <summary>For the log, in ASCII: the serial console shows nothing else.</summary>
    public string Summary => $"{Clock} {Zone}, CPU {CpuPercent:F0}%, memory {MemoryUsedBytes >> 20} of {MemoryBytes >> 20} MiB, "
        + $"{AppsRunning} apps, {(NetworkUp ? NetworkAddress : "no network")}";
}

/// <summary>
/// The widgets' one merged tick (Desktop-Plan.md §4.3): the clock, the system's status and the running apps sampled together
/// once a second, so the desktop draws at most one status frame a second.
/// </summary>
/// <remarks>
/// Wall time is the host's (the CMOS clock read at boot as UTC, advanced by the TSC); the zone is the runtime's local one,
/// UTC on os.net until a setting gives another (Desktop-Plan §6, DT6).
/// </remarks>
public sealed class DesktopStatus : IDisposable
{
    private readonly ISystemStatus _status;
    private readonly IAppManager _apps;
    private readonly IAppMetrics _metrics;
    private readonly int _self;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
    private SystemStatus _previous;
    private Dictionary<int, long> _previousCpu = [];
    private bool _started;

    public DesktopStatus(ISystemStatus status, IAppManager apps, TimeProvider time, IAppEnvironment self = null, IAppMetrics metrics = null)
    {
        (_status, _apps, _time, _self, _metrics) = (status, apps, time, self?.Id ?? 0, metrics);
        Sample();
    }

    public WidgetReadings Current { get; private set; }

    /// <summary>Ticks so far; the first few are logged.</summary>
    public int Ticks { get; private set; }

    /// <summary>A tick's readings are in <see cref="Current"/>; raised on the timer's thread.</summary>
    public event Action Ticked;

    /// <summary>Starts the tick, once; the samples come from a thread of the pool.</summary>
    public void Start()
    {
        if (_started)
            return;
        _started = true;
        _ = TickAsync();
    }

    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token))
                Tick();
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One tick: a sample, then <see cref="Ticked"/>.</summary>
    public void Tick()
    {
        Sample();
        if (++Ticks <= 3)
            Console.WriteLine($"desktop: widgets: {Current.Summary}");
        Ticked?.Invoke();
    }

    private void Sample()
    {
        SystemStatus now = _status.Sample();
        long elapsed = _previous == null ? 0 : (now.UptimeNanoseconds - _previous.UptimeNanoseconds) * Math.Max(1, now.Processors);
        double cpu = elapsed <= 0 ? 0 : Math.Clamp(100.0 * (now.BusyNanoseconds - _previous.BusyNanoseconds) / elapsed, 0, 100);
        _previous = now;
        List<IRunningApp> running = [.. _apps.Running.Where(app => app.Id != _self && app.State == AppState.Running)];
        TimeZoneInfo zone = _time.LocalTimeZone;
        DateTimeOffset wall = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone);
        Current = new WidgetReadings(wall, ZoneName(wall.Offset), cpu, now.MemoryBytes - now.MemoryFreeBytes, now.MemoryBytes,
            running.Count, Busiest(running, elapsed), now.NetworkUp, now.NetworkAddress);
    }

    /// <summary>The three busiest apps by their own threads' CPU time since the sample before (Desktop-Plan DT5), or the newest.</summary>
    private IReadOnlyList<string> Busiest(List<IRunningApp> running, long elapsedNanoseconds)
    {
        if (_metrics == null)
            return [.. running.OrderByDescending(app => app.StartedAt).Take(3).Select(app => app.Name)];
        var cpu = new Dictionary<int, long>();
        var shares = new List<(AppUsage App, double Percent)>();
        foreach (AppUsage app in _metrics.Sample().Apps)
        {
            cpu[app.Id] = app.CpuNanoseconds;
            if (app.Id == _self || app.State != AppState.Running)
                continue;
            long used = _previousCpu.TryGetValue(app.Id, out long before) ? app.CpuNanoseconds - before : 0;
            shares.Add((app, elapsedNanoseconds <= 0 ? 0 : Math.Clamp(100.0 * used / elapsedNanoseconds, 0, 100)));
        }
        _previousCpu = cpu;
        return [.. shares.OrderByDescending(s => s.Percent).ThenByDescending(s => s.App.StartedAt).Take(3)
            .Select(s => FormattableString.Invariant($"{s.App.Name} {s.Percent:F0}%"))];
    }

    public static string ZoneName(TimeSpan offset)
        => offset == TimeSpan.Zero ? "UTC" : $"UTC{(offset < TimeSpan.Zero ? '-' : '+')}{offset.Duration():hh\\:mm}";

    public void Dispose() => _stopping.Cancel();
}

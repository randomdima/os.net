using OsNet.Apps;
using OsNet.Devices;

namespace Desktop;

/// <summary>What the sidebar's widgets show, as of one tick.</summary>
/// <param name="Now">Wall time in <see cref="Zone"/>'s offset.</param>
/// <param name="Zone"><c>UTC</c>, or <c>UTC+01:00</c> and the like: the offset the clock shows.</param>
/// <param name="CpuPercent">Busy share of every processor since the tick before.</param>
/// <param name="Newest">The newest running apps' names, at most three, newest first (per-app CPU comes with DT5).</param>
public sealed record WidgetReadings(DateTimeOffset Now, string Zone, double CpuPercent, long MemoryUsedBytes, long MemoryBytes,
    int AppsRunning, IReadOnlyList<string> Newest, bool NetworkUp, string NetworkAddress)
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
    private readonly int _self;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
    private SystemStatus _previous;
    private bool _started;

    public DesktopStatus(ISystemStatus status, IAppManager apps, TimeProvider time, IAppEnvironment self = null)
    {
        (_status, _apps, _time, _self) = (status, apps, time, self?.Id ?? 0);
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
            running.Count, [.. running.OrderByDescending(app => app.StartedAt).Take(3).Select(app => app.Name)], now.NetworkUp, now.NetworkAddress);
    }

    public static string ZoneName(TimeSpan offset)
        => offset == TimeSpan.Zero ? "UTC" : $"UTC{(offset < TimeSpan.Zero ? '-' : '+')}{offset.Duration():hh\\:mm}";

    public void Dispose() => _stopping.Cancel();
}

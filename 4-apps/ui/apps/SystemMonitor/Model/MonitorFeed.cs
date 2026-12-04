using OsNet.Apps;

namespace SystemMonitor;

/// <summary>
/// The monitor's one tick (Desktop-Plan.md §4.3): the host's status history, which takes a sample a second from boot, is
/// both the graphs' data and the clock every page samples on, so the view draws at most one frame a second.
/// </summary>
/// <remarks>Used on the UI thread, but for <see cref="Ticked"/>.</remarks>
public sealed class MonitorFeed : IDisposable
{
    private readonly ISystemStatusHistory _history;
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
    private readonly List<SystemStatus> _samples = new List<SystemStatus>(ISystemStatusHistory.Capacity);
    private bool _started;

    public MonitorFeed(ISystemStatusHistory history)
    {
        _history = history;
        Take();
    }

    /// <summary>The samples kept, oldest first, at most <see cref="ISystemStatusHistory.Capacity"/>, as of the last <see cref="Take"/>.</summary>
    public IReadOnlyList<SystemStatus> Samples => _samples;

    public SystemStatus Newest => _samples.Count > 0 ? _samples[^1] : null;

    /// <summary>The history has a new sample: <see cref="Take"/> it. Raised off the UI thread, once per sample.</summary>
    public event Action Ticked;

    /// <summary>Starts following the history, once.</summary>
    public void Start()
    {
        if (_started)
            return;
        _started = true;
        _ = FollowAsync();
    }

    private async Task FollowAsync()
    {
        long seen = _history.Version;
        try
        {
            while (true)
            {
                await _history.WaitForChangeAsync(seen, _stopping.Token);
                seen = _history.Version;
                Ticked?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Adds what the history took since the newest sample kept; another call before the next sample adds nothing.</summary>
    public void Take()
    {
        _samples.AddRange(_history.Read(Newest?.UptimeNanoseconds ?? 0));
        if (_samples.Count > ISystemStatusHistory.Capacity)
            _samples.RemoveRange(0, _samples.Count - ISystemStatusHistory.Capacity);
    }

    public void Dispose() => _stopping.Cancel();
}

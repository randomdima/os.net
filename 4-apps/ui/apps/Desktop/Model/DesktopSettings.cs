using OsNet.Apps;

namespace Desktop;

/// <summary>
/// The desktop's settings in the host's store (Desktop-Plan.md §3.4, DT6): the theme (<see cref="SettingKeys.DesktopTheme"/>)
/// and its accent (<see cref="SettingKeys.DesktopAccent"/>), which the desktop and its views follow whoever changes it, and the sidebar's state (<see cref="SidebarKey"/>, the
/// desktop's own key), kept across restarts. Changes are followed by the store's version and wait, without polling.
/// </summary>
public sealed class DesktopSettings : IDisposable
{
    /// <summary><c>collapsed</c>, or anything else (<c>expanded</c>) for the full sidebar, the default.</summary>
    public const string SidebarKey = "desktop.sidebar";

    private readonly ISettingsStore _store;
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
    private bool _started;

    public DesktopSettings(ISettingsStore store) => _store = store;

    /// <summary>The store's theme; dark for a value the desktop does not know.</summary>
    public DesktopTheme Theme => ThemeSheet.Parse(_store.Get(SettingKeys.DesktopTheme)) ?? DesktopTheme.Dark;

    /// <summary>The store's accent; sky for a value the desktop does not know.</summary>
    public DesktopAccent Accent => ThemeSheet.ParseAccent(_store.Get(SettingKeys.DesktopAccent)) ?? DesktopAccent.Sky;

    public bool SidebarCollapsed => _store.Get(SidebarKey) == "collapsed";

    /// <summary>Keeps the sidebar's state, set either way: an image's <c>config</c> may make collapsed the default.</summary>
    public void SetSidebarCollapsed(bool collapsed)
    {
        if (collapsed != SidebarCollapsed)
            _store.Set(SidebarKey, collapsed ? "collapsed" : "expanded");
    }

    /// <summary>A value in the store changed, the desktop's or any. Raised off the UI thread.</summary>
    public event Action Changed;

    public void Start()
    {
        if (_started)
            return;
        _started = true;
        _ = FollowAsync();
    }

    private async Task FollowAsync()
    {
        long seen = _store.Version;
        try
        {
            while (true)
            {
                await _store.WaitForChangeAsync(seen, _stopping.Token);
                seen = _store.Version;
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose() => _stopping.Cancel();
}

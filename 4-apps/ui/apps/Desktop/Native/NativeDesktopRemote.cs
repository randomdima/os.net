using System.Net;
using BlazorNative.WebMirror;
using OsNet.Apps;

namespace Desktop;

/// <summary>
/// The remote mode the desktop starts with (Desktop-Plan.md §4.6): from the settings store's <c>remote.*</c> keys, whose
/// defaults are the image's <c>config</c>, unless <c>--Mirror=</c> overrides the mirror for this run (the development host's).
/// </summary>
/// <param name="Address">Where the mirror listens: <see cref="IPAddress.Any"/> for every IPv4 interface, IPv6's any for dual mode.</param>
/// <param name="Port">The mirror's port; 0 for a free one.</param>
/// <param name="FromSettings">Whether the store chose it, so that a later change in the store is the next start's.</param>
public sealed record RemoteChoice(string Mode, IPAddress Address, int Port, bool FromSettings)
{
    public bool Mirrors => Mode is "mirror" or "mirror+web";

    public static string ModeOf(bool mirror, bool web) => mirror ? (web ? "mirror+web" : "mirror") : (web ? "web" : "local");

    public override string ToString()
        => (Mirrors ? $"{Mode} on {new IPEndPoint(Address, Port)}" : Mode) + (FromSettings ? " (the settings store's)" : " (--Mirror)");
}

/// <summary>
/// <see cref="IDesktopRemote"/> over Blazor Native's web mirror (its public state, <see cref="WebMirrorService.Changed"/>)
/// and os.net's settings store, whose <c>remote.mode</c> it follows only to say what the next start will do.
/// </summary>
public sealed class NativeDesktopRemote : IDesktopRemote, IDisposable
{
    private readonly RemoteChoice _choice;
    private readonly WebMirrorService _mirror;
    private readonly ISettingsStore _settings;
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();

    /// <param name="mirror">The mirror the startup registered; null in a mode without it.</param>
    /// <param name="settings">The settings store; null where there is none.</param>
    public NativeDesktopRemote(RemoteChoice choice, WebMirrorService mirror, ISettingsStore settings)
    {
        (_choice, _mirror, _settings) = (choice, mirror, settings);
        if (_mirror != null)
            _mirror.Changed += Raise;
        if (_settings != null && choice.FromSettings)
            _ = FollowSettingsAsync(_stopping.Token);
    }

    public event Action Changed;

    public RemoteStatus Status
    {
        get
        {
            string next = _choice.FromSettings && _settings?.Get(SettingKeys.RemoteMode) is { } stored && stored != _choice.Mode ? stored : null;
            IReadOnlyList<string> urls = _mirror?.Urls ?? [];
            string url = urls.FirstOrDefault(u => !u.Contains("://127.", StringComparison.Ordinal) && !u.Contains("://[::1]", StringComparison.Ordinal)) ?? urls.FirstOrDefault();
            return new RemoteStatus(_choice.Mode, url != null, _mirror?.Viewers ?? 0, url, next);
        }
    }

    private void Raise() => Changed?.Invoke();

    private async Task FollowSettingsAsync(CancellationToken stopping)
    {
        long version = _settings.Version;
        try
        {
            while (true)
            {
                await _settings.WaitForChangeAsync(version, stopping).ConfigureAwait(false);
                version = _settings.Version;
                Raise();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_mirror != null)
            _mirror.Changed -= Raise;
        _stopping.Cancel();
    }
}

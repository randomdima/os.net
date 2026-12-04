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
/// <remarks>
/// The mirror lists its URLs once, at its start, which on the device comes before DHCP's answer: a mirror on every
/// interface then lists the loopback's alone. The URL shown follows the network's address from the widgets' tick instead
/// (<see cref="ViewerUrl"/>).
/// </remarks>
public sealed class NativeDesktopRemote : IDesktopRemote, IDisposable
{
    private readonly RemoteChoice _choice;
    private readonly WebMirrorService _mirror;
    private readonly ISettingsStore _settings;
    private readonly DesktopStatus _status;
    private string _address;
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();

    /// <param name="mirror">The mirror the startup registered; null in a mode without it.</param>
    /// <param name="settings">The settings store; null where there is none.</param>
    /// <param name="status">The widgets' tick, for the network's address; null to show the mirror's own URLs alone.</param>
    public NativeDesktopRemote(RemoteChoice choice, WebMirrorService mirror, ISettingsStore settings, DesktopStatus status = null)
    {
        (_choice, _mirror, _settings, _status) = (choice, mirror, settings, status);
        if (_mirror != null)
            _mirror.Changed += Raise;
        if (_mirror != null && _status != null)
        {
            _address = _status.Current.NetworkAddress;
            _status.Ticked += OnTick;
        }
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
            WidgetReadings readings = _status?.Current;
            string url = ViewerUrl(urls, _choice.Address, readings?.NetworkUp == true ? readings.NetworkAddress : null);
            return new RemoteStatus(_choice.Mode, urls.Count > 0, _mirror?.Viewers ?? 0, url, next);
        }
    }

    /// <summary>
    /// The viewers' URL for another machine: the first of the mirror's <paramref name="urls"/> other than the loopback's;
    /// else, when it listens on every interface (<paramref name="listening"/> any) and the network has an address now,
    /// that address at the mirror's port; else the loopback's. Null while the mirror serves nothing.
    /// </summary>
    public static string ViewerUrl(IReadOnlyList<string> urls, IPAddress listening, string networkAddress)
    {
        if (urls.Count == 0)
            return null;
        string lan = urls.FirstOrDefault(u => !u.Contains("://127.", StringComparison.Ordinal) && !u.Contains("://[::1]", StringComparison.Ordinal));
        if (lan != null)
            return lan;
        bool everyInterface = IPAddress.Any.Equals(listening) || IPAddress.IPv6Any.Equals(listening);
        if (everyInterface && IPAddress.TryParse(networkAddress, out IPAddress address) && !IPAddress.IsLoopback(address)
            && Uri.TryCreate(urls[0], UriKind.Absolute, out Uri loopback))
            return $"http://{new IPEndPoint(address, loopback.Port)}/";
        return urls[0];
    }

    private void Raise() => Changed?.Invoke();

    /// <summary>The network's address changed (DHCP answered after the mirror started): the URL shown follows.</summary>
    private void OnTick()
    {
        string address = _status.Current.NetworkAddress;
        if (address == _address)
            return;
        _address = address;
        Raise();
    }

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
        if (_status != null)
            _status.Ticked -= OnTick;
        _stopping.Cancel();
    }
}

using OsNet.Apps;

namespace SystemSettings;

/// <summary>
/// The store's changes, whoever made them (this view, the shell's <c>settings set</c>, another view): the store's version
/// and wait, without polling (Desktop-Plan.md §3.4).
/// </summary>
public sealed class SettingsFollower(ISettingsStore store) : IDisposable
{
    private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
    private bool _started;

    /// <summary>A value changed. Raised off the UI thread.</summary>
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
        long seen = store.Version;
        try
        {
            while (true)
            {
                await store.WaitForChangeAsync(seen, _stopping.Token);
                seen = store.Version;
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose() => _stopping.Cancel();
}

/// <summary>The values the documented keys take (<see cref="SettingKeys"/>), as the page offers them.</summary>
public static class Choices
{
    public static readonly string[] Themes = ["dark", "light"];

    public static readonly string[] Accents = ["sky", "indigo", "violet", "rose", "amber", "emerald"];

    /// <summary>The accent's colour in the theme shown, from the desktop's theme sheet (<c>--os-swatch-NAME</c>).</summary>
    public static string Swatch(string accent) => $"var(--os-swatch-{accent}, var(--os-accent, #0369a1))";

    /// <summary><c>auto</c>, then 100 to 400 in steps of 25, as the store keeps them (without <c>%</c>).</summary>
    public static readonly string[] Scales = ["auto", .. Enumerable.Range(0, 13).Select(step => (100 + 25 * step).ToString(System.Globalization.CultureInfo.InvariantCulture))];

    public static readonly string[] RemoteModes = ["local", "mirror", "web", "mirror+web"];

    public static string ScaleLabel(string value) => value == "auto" ? "Auto" : value + " %";
}

/// <summary>The keyboard layouts there are, from the host's input service at startup (<c>IInput.Layouts</c>).</summary>
public sealed record KeyboardLayouts(IReadOnlyList<string> Names);

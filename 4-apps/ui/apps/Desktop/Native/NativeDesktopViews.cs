using System.Diagnostics.CodeAnalysis;
using BlazorNative.Components;
using BlazorNative.Mirror;

namespace Desktop;

/// <summary>
/// <see cref="IDesktopViews"/> over Blazor Native's <see cref="BlazorNativeViews"/>: each app with a view added by the path
/// of its main assembly (<see cref="DesktopStartup.AddViews"/>), so that each guest has a collectible load context and an
/// engine of its own and unloads after its view closes (Desktop-Plan §3.2 A). An app that may run in several tabs is added
/// again under each further name it is opened by, as the engine holds one view per name (§4.1).
/// </summary>
public sealed class NativeDesktopViews : IDesktopViews, IDisposable
{
    private readonly BlazorNativeViews _views;
    private readonly IReadOnlyDictionary<string, string> _paths;

    /// <summary>The names given to tabs, with the end of each view that ended; the desktop gives a name up by <see cref="Close"/>.</summary>
    private readonly Dictionary<string, string> _held = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <param name="paths">The apps with a view, by name, and the path of each one's main assembly.</param>
    public NativeDesktopViews(BlazorNativeViews views, ViewPaths paths)
    {
        _views = views;
        _paths = paths.ByApp;
        _views.Changed += OnChanged;
    }

    public event Action<string> Changed;

    public string Open(AppEntry app, string path = "")
    {
        if (!_paths.ContainsKey(app.Name))
            return null;
        string name = app.Name;
        for (int n = 2; _held.ContainsKey(name); n++)
        {
            if (!app.Multiple)
                return null;
            name = $"{app.Name}-{n}";
        }
        if (!_views.Apps.Contains(name))
            Add(name, _paths[app.Name]);
        _held[name] = null;
        _views.Open(name, string.IsNullOrEmpty(path) ? null : path);
        return name;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "the desktop is not trimmed; its apps are loaded by path as os.net loads apps")]
    private void Add(string name, string path) => _views.Add(name, path);

    public void Reopen(string view)
    {
        if (!_held.TryGetValue(view, out string ended) || ended == null)
            return;
        _held[view] = null;
        _views.Open(view);
    }

    public void Close(string view)
    {
        _held.Remove(view);
        _views[view]?.Close();
    }

    public DesktopView Find(string view)
    {
        if (!_held.TryGetValue(view, out string ended))
            return null;
        UiView open = _views[view];
        return new DesktopView(view, open?.Title, open?.Icon, ended);
    }

    /// <summary>The engine's change of a view: an end the desktop did not ask for is kept for the view's notice.</summary>
    private void OnChanged(UiView view)
    {
        if (!_held.ContainsKey(view.Name))
            return;
        if (view.State != MirrorState.Open && _views[view.Name] != view)
            _held[view.Name] = view.Applier.EndReason ?? (view.State == MirrorState.Ended ? "its app ended" : "it was closed");
        Changed?.Invoke(view.Name);
    }

    public void Dispose() => _views.Changed -= OnChanged;
}

/// <summary>The apps with a view, by name, and each one's main assembly (<see cref="DesktopStartup.AddViews"/>).</summary>
public sealed record ViewPaths(IReadOnlyDictionary<string, string> ByApp);

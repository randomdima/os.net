using OsNet.Apps;

namespace Desktop;

/// <summary>A tab: the home screen, or an app chosen there (Desktop-Plan.md §2).</summary>
public sealed class DesktopTab(int id)
{
    /// <summary>Unique for the desktop's run, from 1: the log's and the page's name for the tab.</summary>
    public int Id { get; } = id;

    /// <summary>The app the tab shows; null for the home screen.</summary>
    public AppEntry App { get; set; }

    /// <summary>The app's run when it has no view (DT1): started by the app manager, its output captured.</summary>
    public IRunningApp Running { get; set; }

    /// <summary>The name of the app's view the tab shows (<see cref="IDesktopViews.Open"/>); null for an app without one.</summary>
    public string View { get; set; }

    /// <summary>Where in the app the desktop last sent the view, relative to its root (<see cref="IDesktopViews.Open"/>); the frame's <c>src</c> ends with it.</summary>
    public string ViewPath { get; set; } = "";

    /// <summary>What the view last said of itself, or how it ended (<see cref="IDesktopViews.Find"/>).</summary>
    public DesktopView ViewState { get; set; }

    public bool IsHome => App == null;

    /// <summary>The view's own title, else the app's.</summary>
    public string Title => ViewState?.Title ?? App?.Title ?? "New tab";

    /// <summary>The view's own icon, else the manifest's (Desktop-Plan §8).</summary>
    public string Icon => ViewState?.Icon ?? App?.Icon;
}

/// <summary>
/// The tabs, in strip order, and the one shown: as a browser's, a new tab is added last and shown, closing the shown tab
/// shows its right neighbour (else its left), and closing the last tab leaves one blank tab.
/// </summary>
public sealed class DesktopTabs
{
    private readonly List<DesktopTab> _tabs = new List<DesktopTab>();
    private int _next = 1;

    public DesktopTabs() => Open();

    public IReadOnlyList<DesktopTab> All => _tabs;

    public DesktopTab Active { get; private set; }

    public int ActiveIndex => _tabs.IndexOf(Active);

    /// <summary>A new home tab, last, shown.</summary>
    public DesktopTab Open()
    {
        var tab = new DesktopTab(_next++);
        _tabs.Add(tab);
        Active = tab;
        return tab;
    }

    /// <summary>Takes the tab out; a blank one replaces the last. False for a tab not here.</summary>
    public bool Close(DesktopTab tab)
    {
        int at = _tabs.IndexOf(tab);
        if (at < 0)
            return false;
        _tabs.RemoveAt(at);
        if (_tabs.Count == 0)
            Open();
        else if (Active == tab)
            Active = _tabs[Math.Min(at, _tabs.Count - 1)];
        return true;
    }

    public void Activate(DesktopTab tab)
    {
        if (_tabs.Contains(tab))
            Active = tab;
    }

    /// <summary>The tab at <paramref name="index"/>, from 0; past the last, the last (Ctrl+9 in a browser).</summary>
    public void ActivateAt(int index) => Active = _tabs[Math.Clamp(index, 0, _tabs.Count - 1)];

    public void Next() => Active = _tabs[(ActiveIndex + 1) % _tabs.Count];

    public void Previous() => Active = _tabs[(ActiveIndex + _tabs.Count - 1) % _tabs.Count];

    /// <summary>Moves the tab to <paramref name="index"/> in the strip (clamped), the others closing up.</summary>
    public void Move(DesktopTab tab, int index)
    {
        if (!_tabs.Remove(tab))
            return;
        _tabs.Insert(Math.Clamp(index, 0, _tabs.Count), tab);
    }

    public DesktopTab Find(int id) => _tabs.Find(t => t.Id == id);
}

namespace Desktop;

/// <summary>
/// The apps' views the desktop's tabs show (Desktop-Plan.md §3.1 C, §4.1): a view is one running guest of an app with a
/// view, shown by an <c>iframe</c> whose <c>src</c> is <c>/apps/{view}/</c>, where <c>{view}</c> is the name
/// <see cref="Open"/> gave. Titles, icons and a view's end come from the app; the desktop only closes and reopens.
/// </summary>
/// <remarks>
/// Implemented at native startup (<c>NativeDesktopViews</c>, over the engine's views of other apps); the web build
/// (DT9) implements it over the browser's frames. Used on the UI thread.
/// </remarks>
public interface IDesktopViews
{
    /// <summary>
    /// Opens a view of <paramref name="app"/> and gives its name: the app's own, or for an app that may run in several
    /// tabs (<see cref="AppEntry.Multiple"/>) the first of <c>name</c>, <c>name-2</c>, <c>name-3</c>, … not held by a tab.
    /// Null when the app has no view, or has one tab only and it is held. <paramref name="path"/> is where in the app the
    /// view starts, relative to <c>/apps/{view}/</c> (a page of System Monitor's: <c>apps</c>); its frame's <c>src</c> says the same.
    /// </summary>
    string Open(AppEntry app, string path = "");

    /// <summary>Starts an ended view again under its name; its frame shows the new guest.</summary>
    void Reopen(string view);

    /// <summary>Closes the view, if open, and gives its name up: its guest ends and its context unloads.</summary>
    void Close(string view);

    /// <summary>What the view shows now, or how it ended; null for a name not held.</summary>
    DesktopView Find(string view);

    /// <summary>A view opened, changed its title or icon, or ended. Raised on the UI thread with the view's name.</summary>
    event Action<string> Changed;
}

/// <param name="Name">The view's name: its frame's <c>src</c> is <c>/apps/{Name}/</c>.</param>
/// <param name="Title">The app's title for the view (its <c>PageTitle</c>); null before it has one.</param>
/// <param name="Icon">The app's icon for the view (its <c>link rel="icon"</c>), a URL for an <c>img</c>; null for none.</param>
/// <param name="EndReason">Why the view ended without the desktop closing it (the app closed it, returned or threw); null while it runs.</param>
public sealed record DesktopView(string Name, string Title, string Icon, string EndReason)
{
    public bool Ended => EndReason != null;
}

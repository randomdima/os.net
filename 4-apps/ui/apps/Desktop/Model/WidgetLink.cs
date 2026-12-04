namespace Desktop;

/// <summary>
/// What a sidebar widget opens when activated (Desktop-Plan.md §2): an app's view at a page of it. An app not installed,
/// or without a view, makes the widget open nothing.
/// </summary>
/// <param name="App">The app's name, as installed.</param>
/// <param name="Path">The page, relative to the view's root.</param>
public readonly record struct WidgetLink(string App, string Path)
{
    public const string Monitor = "system-monitor";

    /// <summary>The widget named by its class (<c>cpu</c>, <c>memory</c>, <c>apps</c>, <c>network</c>), and what it opens; null for one that opens nothing (the clock).</summary>
    public static WidgetLink? Of(string widget) => widget switch
    {
        "cpu" or "memory" => new WidgetLink(Monitor, ""),
        "apps" => new WidgetLink(Monitor, "apps"),
        "network" => new WidgetLink(Monitor, "system"),
        _ => null,
    };
}

namespace Desktop;

/// <summary>The desktop's start: from its configuration (<c>--Theme=light</c>) until the settings store holds them (Desktop-Plan DT6).</summary>
public sealed class DesktopOptions
{
    public DesktopTheme Theme { get; init; }

    public bool SidebarCollapsed { get; init; }
}

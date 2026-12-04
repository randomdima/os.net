namespace Desktop;

public enum DesktopTheme
{
    Dark,
    Light,
}

/// <summary>
/// The theme's tokens as CSS custom properties on <c>:root</c> (Desktop-Plan.md §3.4): a small, documented contract that the
/// desktop's page and its views style with <c>var(--os-…)</c>, their own rules winning.
/// </summary>
/// <remarks>
/// Tokens: <c>--os-background</c> (the page), <c>--os-surface</c> (panels, the sidebar), <c>--os-raised</c> (the active tab,
/// tiles), <c>--os-border</c>, <c>--os-text</c>, <c>--os-muted</c> (secondary text), <c>--os-accent</c> and
/// <c>--os-accent-text</c> (what is chosen or focused, and text on it).
/// </remarks>
public static class ThemeSheet
{
    /// <summary>Where the desktop's site serves the sheet, for views to link.</summary>
    public const string Url = "/theme.css";

    public static string Css(DesktopTheme theme) => theme == DesktopTheme.Light ? Light : Dark;

    private const string Dark = ":root { --os-background: #0f172a; --os-surface: #1e293b; --os-raised: #334155; --os-border: #475569; "
        + "--os-text: #e2e8f0; --os-muted: #94a3b8; --os-accent: #38bdf8; --os-accent-text: #0f172a; }";

    private const string Light = ":root { --os-background: #f1f5f9; --os-surface: #e2e8f0; --os-raised: #ffffff; --os-border: #cbd5e1; "
        + "--os-text: #0f172a; --os-muted: #475569; --os-accent: #0369a1; --os-accent-text: #ffffff; }";

    /// <summary><c>dark</c> or <c>light</c>, as <c>--Theme=</c> names it; null for anything else.</summary>
    public static DesktopTheme? Parse(string name) => name?.Trim().ToLowerInvariant() switch
    {
        "dark" => DesktopTheme.Dark,
        "light" => DesktopTheme.Light,
        _ => null,
    };
}

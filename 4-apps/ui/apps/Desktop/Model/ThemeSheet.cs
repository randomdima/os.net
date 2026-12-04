using System.Globalization;

namespace Desktop;

public enum DesktopTheme
{
    Dark,
    Light,
}

/// <summary>The accent colour (<c>desktop.accent</c>): what is chosen, focused or filled, in either theme.</summary>
public enum DesktopAccent
{
    Sky,
    Indigo,
    Violet,
    Rose,
    Amber,
    Emerald,
}

/// <summary>
/// The theme's tokens as CSS custom properties on <c>:root</c> (Desktop-Plan.md §3.4): a small, documented contract that the
/// desktop's page and its views style with <c>var(--os-…)</c>, their own rules winning.
/// </summary>
/// <remarks>
/// Tokens: <c>--os-background</c> (the page), <c>--os-surface</c> (panels, the sidebar), <c>--os-raised</c> (fields, controls,
/// what is hovered on a surface), <c>--os-border</c>, <c>--os-text</c>, <c>--os-muted</c> (secondary text), <c>--os-accent</c> and
/// <c>--os-accent-text</c> (what is chosen or focused, and text on it), <c>--os-accent-soft</c> (a translucent accent for
/// selected or hovered backgrounds), <c>--os-shadow</c> (a <c>box-shadow</c> colour), and <c>--os-swatch-NAME</c>, each
/// accent's colour in this theme, for a palette to show. The system tests read both themes' background and surface
/// colours as pixels (Interaction.cs, DriveDesktop; Desktop.cs).
/// </remarks>
public static class ThemeSheet
{
    /// <summary>Where the desktop's site serves the sheet, for views to link.</summary>
    public const string Url = "/theme.css";

    /// <param name="Dark">The accent on the dark theme's surfaces.</param>
    /// <param name="Light">The accent on the light theme's surfaces, darker for contrast with them and with white text.</param>
    private readonly record struct AccentColours(string Dark, string DarkText, string Light, string LightText);

    private static readonly Dictionary<DesktopAccent, AccentColours> Accents = new()
    {
        [DesktopAccent.Sky] = new("#38bdf8", "#0f172a", "#0369a1", "#ffffff"),
        [DesktopAccent.Indigo] = new("#818cf8", "#0f172a", "#4f46e5", "#ffffff"),
        [DesktopAccent.Violet] = new("#a78bfa", "#0f172a", "#7c3aed", "#ffffff"),
        [DesktopAccent.Rose] = new("#fb7185", "#0f172a", "#e11d48", "#ffffff"),
        [DesktopAccent.Amber] = new("#fbbf24", "#0f172a", "#b45309", "#ffffff"),
        [DesktopAccent.Emerald] = new("#34d399", "#0f172a", "#047857", "#ffffff"),
    };

    private const string Dark = "--os-background: #121517; --os-surface: #1b1f22; --os-raised: #282d31; --os-border: #363c41; "
        + "--os-text: #e9edef; --os-muted: #959ea5; --os-shadow: rgba(0, 0, 0, 0.5); ";

    private const string Light = "--os-background: #fafbfa; --os-surface: #eceeed; --os-raised: #ffffff; --os-border: #d5dad8; "
        + "--os-text: #1a1e1d; --os-muted: #5d6664; --os-shadow: rgba(18, 24, 22, 0.12); ";

    public static string Css(DesktopTheme theme, DesktopAccent accent)
    {
        bool light = theme == DesktopTheme.Light;
        AccentColours chosen = Accents[accent];
        (string colour, string text) = light ? (chosen.Light, chosen.LightText) : (chosen.Dark, chosen.DarkText);
        var css = new System.Text.StringBuilder(":root { ").Append(light ? Light : Dark)
            .Append("--os-accent: ").Append(colour).Append("; --os-accent-text: ").Append(text)
            .Append("; --os-accent-soft: ").Append(Translucent(colour, light ? 0.14 : 0.22)).Append("; ");
        foreach ((DesktopAccent each, AccentColours colours) in Accents)
            css.Append("--os-swatch-").Append(Name(each)).Append(": ").Append(light ? colours.Light : colours.Dark).Append("; ");
        return css.Append('}').ToString();
    }

    /// <summary><c>dark</c> or <c>light</c>, as <c>desktop.theme</c> names it; null for anything else.</summary>
    public static DesktopTheme? Parse(string name) => name?.Trim().ToLowerInvariant() switch
    {
        "dark" => DesktopTheme.Dark,
        "light" => DesktopTheme.Light,
        _ => null,
    };

    /// <summary>An accent as <c>desktop.accent</c> names it (<c>sky</c>, <c>indigo</c>, …); null for anything else.</summary>
    public static DesktopAccent? ParseAccent(string name)
    {
        string wanted = name?.Trim().ToLowerInvariant();
        foreach (DesktopAccent accent in Accents.Keys)
            if (Name(accent) == wanted)
                return accent;
        return null;
    }

    public static string Name(DesktopAccent accent) => accent.ToString().ToLowerInvariant();

    /// <summary><c>#rrggbb</c> as <c>rgba()</c>: the engine has no <c>color-mix()</c>.</summary>
    private static string Translucent(string hex, double alpha)
    {
        int rgb = int.Parse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"rgba({rgb >> 16}, {(rgb >> 8) & 0xFF}, {rgb & 0xFF}, {alpha})");
    }
}

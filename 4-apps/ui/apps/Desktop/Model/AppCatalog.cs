using System.Text.Json;

namespace Desktop;

/// <summary>An installed app as the home screen shows it: its name, and what its manifest says (Desktop-Plan.md §4.1).</summary>
/// <param name="Name">What the app manager starts it by.</param>
/// <param name="Title">The manifest's title; the name for an app without a manifest.</param>
/// <param name="Icon">A URL for an <c>img</c> (the build writes a <c>data:</c> URL); null for none.</param>
/// <param name="HasView">Whether it is shown in a tab's view; else it is started as an os.net app (Desktop-Plan DT1).</param>
/// <param name="HasWebBuild">Whether it has a WebAssembly build for the web desktop (DT9).</param>
/// <param name="Multiple">Whether several tabs may show it at once, each a guest of its own.</param>
/// <param name="Listed">Whether it has a manifest: only those are tiles on the home screen; the rest are found by typing their name.</param>
public sealed record AppEntry(string Name, string Title, string Icon = null, bool HasView = false, bool HasWebBuild = false, bool Multiple = false, bool Listed = false)
{
    public bool Matches(string filter)
        => string.IsNullOrWhiteSpace(filter) || Name.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) || Title.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>How well <paramref name="word"/> names the app, best first: 0 its name or title, 1 their start, 2 within them.</summary>
    public int Rank(string word)
        => Name.Equals(word, StringComparison.OrdinalIgnoreCase) || Title.Equals(word, StringComparison.OrdinalIgnoreCase) ? 0
            : Name.StartsWith(word, StringComparison.OrdinalIgnoreCase) || Title.StartsWith(word, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
}

/// <summary>The installed apps: the app manager's catalogue joined with the manifests the build wrote beside them.</summary>
public interface IAppCatalog
{
    /// <summary>Every installed app, those with a manifest first, each group by title.</summary>
    IReadOnlyList<AppEntry> Apps { get; }

    AppEntry Find(string name);
}

/// <summary>
/// An app's manifest, <c>{name}.app.json</c> beside its assembly (Desktop-Plan.md §8, decided in DT1): written by the build
/// from the project's <c>OsNetApp*</c> properties, the icon inlined as a <c>data:</c> URL so that it needs no route of its own.
/// <code>{ "title": "UI demo", "icon": "data:image/svg+xml;base64,…", "view": false, "web": false, "multiple": false }</code>
/// </summary>
public static class AppManifest
{
    public const string Suffix = ".app.json";

    /// <summary>The entry the manifest describes; null when it is not a JSON object with a title.</summary>
    public static AppEntry Parse(string name, string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("title", out JsonElement title) || title.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(title.GetString()))
                return null;
            return new AppEntry(name, title.GetString(), String(root, "icon"), Flag(root, "view"), Flag(root, "web"), Flag(root, "multiple"), Listed: true);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string String(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement root, string name) => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The catalogue's order: listed apps first, then by title.</summary>
    public static IReadOnlyList<AppEntry> Ordered(IEnumerable<AppEntry> entries)
        => [.. entries.OrderBy(e => e.Listed ? 0 : 1).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)];
}

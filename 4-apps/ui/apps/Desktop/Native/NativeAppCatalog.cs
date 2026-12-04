using OsNet.Apps;

namespace Desktop;

/// <summary>
/// <see cref="IAppCatalog"/> on the machine: the app manager's installed apps, each with the manifest the build wrote beside
/// it (<c>{name}.app.json</c> in <paramref name="manifests"/>, <c>/disk/apps/</c> on os.net). Read once, at the desktop's start.
/// </summary>
public sealed class NativeAppCatalog : IAppCatalog
{
    private readonly Dictionary<string, AppEntry> _byName;

    public NativeAppCatalog(IAppManager apps, string manifests)
    {
        var entries = new List<AppEntry>();
        foreach (string name in apps.List())
            entries.Add(Read(manifests, name) ?? new AppEntry(name, name));
        Apps = AppManifest.Ordered(entries);
        _byName = Apps.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<AppEntry> Apps { get; }

    public AppEntry Find(string name) => _byName.GetValueOrDefault(name);

    private static AppEntry Read(string directory, string name)
    {
        string path = Path.Combine(directory, name + AppManifest.Suffix);
        try
        {
            if (!File.Exists(path))
                return null;
            AppEntry entry = AppManifest.Parse(name, File.ReadAllText(path));
            if (entry == null)
                Console.WriteLine($"desktop: {path} is not an app manifest (a JSON object with a title): {name} is shown by its name");
            return entry;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"desktop: {path} not read: {e.Message}");
            return null;
        }
    }
}

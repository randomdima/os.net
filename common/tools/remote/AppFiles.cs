using System.Text.Json;

namespace OsNet.Remote
{
    /// <summary>
    /// What of an app built on this machine goes to the machine's <c>/disk/apps</c>: its main assembly, its
    /// <c>runtimeconfig.json</c> and <c>deps.json</c>, and the private assemblies its <c>deps.json</c> lists beside it.
    /// Framework assemblies are the machine's own (<c>/system</c>, <c>/disk/shared</c>) and are never sent.
    /// </summary>
    internal static class AppFiles
    {
        /// <summary>Where the host's app manager finds the data disk's apps (3-system's <c>AppCatalog.DiskAppDirectory</c>).</summary>
        public const string DiskAppDirectory = "/disk/apps/";

        /// <summary>
        /// The app at <paramref name="path"/>, its main assembly or its build's folder (the assembly beside the only
        /// <c>runtimeconfig.json</c>): its name, which <c>run</c> takes, and its files; null and why when it is not one.
        /// </summary>
        public static (string Name, List<string> Files) Find(string path, out string error)
        {
            string main = path;
            if (Directory.Exists(path))
            {
                string[] configs = Directory.GetFiles(path, "*.runtimeconfig.json");
                if (configs.Length != 1)
                {
                    error = $"{path}: {configs.Length} *.runtimeconfig.json files; name the app's assembly";
                    return default;
                }
                main = configs[0][..^".runtimeconfig.json".Length] + ".dll";
            }
            if (!File.Exists(main) || !main.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                error = $"{main}: no such assembly";
                return default;
            }
            string directory = Path.GetDirectoryName(Path.GetFullPath(main));
            string name = Path.GetFileNameWithoutExtension(main);
            var files = new List<string> { main };
            foreach (string manifest in new[] { ".runtimeconfig.json", ".deps.json" }.Select(suffix => Path.Combine(directory, name + suffix)))
            {
                if (File.Exists(manifest))
                    files.Add(manifest);
            }
            string deps = Path.Combine(directory, name + ".deps.json");
            if (File.Exists(deps))
            {
                foreach (string assembly in RuntimeAssemblies(deps))
                {
                    string beside = Path.Combine(directory, assembly);
                    if (File.Exists(beside) && !files.Any(file => Path.GetFileName(file).Equals(assembly, StringComparison.OrdinalIgnoreCase)))
                        files.Add(beside);
                }
            }
            error = null;
            return (name, files);
        }

        /// <summary>The file names of the runtime assemblies <c>deps.json</c> lists for every target, without RID-specific ones.</summary>
        private static IEnumerable<string> RuntimeAssemblies(string deps)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(deps));
            if (!document.RootElement.TryGetProperty("targets", out JsonElement targets))
                return [];
            var names = new List<string>();
            foreach (JsonProperty target in targets.EnumerateObject())
            {
                foreach (JsonProperty library in target.Value.EnumerateObject())
                {
                    if (library.Value.TryGetProperty("runtime", out JsonElement runtime))
                        names.AddRange(runtime.EnumerateObject().Select(asset => Path.GetFileName(asset.Name)));
                }
            }
            return names;
        }
    }
}

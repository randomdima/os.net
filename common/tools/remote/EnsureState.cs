using System.Text.Json;

namespace OsNet.Remote
{
    /// <summary>
    /// <c>ensure</c>'s record of failed attempts (Remote-Diagnostics-Plan.md A8): per device (a hash of its address) and
    /// build, the failures since that build last succeeded there. A JSON file on the development machine, by default
    /// <c>.tmp/osnet-remote-ensure.json</c> in the main checkout, so every worktree's agents share one count; never committed.
    /// </summary>
    internal sealed class EnsureState
    {
        public const string FileName = "osnet-remote-ensure.json";

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        private string _path;

        /// <summary>Device key, then build ID, then its failures in a row, oldest first. A build that succeeds is dropped.</summary>
        public Dictionary<string, Dictionary<string, List<Attempt>>> Devices { get; set; } = [];

        public sealed record Attempt(DateTimeOffset At, string Reason, string[] Evidence);

        /// <param name="path">The file; null for the default, in the main checkout's .tmp.</param>
        public static EnsureState Load(string path)
        {
            path ??= DefaultPath() ?? throw new RemoteFailure(ExitCodes.Usage, "no checkout above this client for the attempts' record: give --state=FILE");
            EnsureState state = File.Exists(path) ? JsonSerializer.Deserialize<EnsureState>(File.ReadAllText(path), Json) ?? new EnsureState() : new EnsureState();
            state._path = path;
            return state;
        }

        public IReadOnlyList<Attempt> Failures(string device, string build)
            => Devices.GetValueOrDefault(device)?.GetValueOrDefault(build) ?? [];

        /// <returns>The build's failures in a row on the device, this one included.</returns>
        public int Failed(string device, string build, Attempt attempt)
        {
            Dictionary<string, List<Attempt>> builds = Devices.TryGetValue(device, out var found) ? found : Devices[device] = [];
            List<Attempt> failures = builds.TryGetValue(build, out var list) ? list : builds[build] = [];
            failures.Add(attempt);
            return failures.Count;
        }

        public void Succeeded(string device, string build)
        {
            if (Devices.TryGetValue(device, out var builds))
                builds.Remove(build);
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path)));
            File.WriteAllText(_path + ".part", JsonSerializer.Serialize(this, Json));
            File.Move(_path + ".part", _path, overwrite: true);
        }

        /// <summary>
        /// .tmp/ of the main checkout above this client (build/host/OsNet.Remote/…): a worktree's <c>.git</c> file names
        /// the main repository's <c>.git/worktrees/NAME</c>.
        /// </summary>
        private static string DefaultPath()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                string git = Path.Combine(directory.FullName, ".git");
                if (Directory.Exists(git))
                    return Path.Combine(directory.FullName, ".tmp", FileName);
                if (File.Exists(git))
                {
                    string line = File.ReadLines(git).FirstOrDefault() ?? "";
                    if (!line.StartsWith("gitdir: ", StringComparison.Ordinal))
                        return null;
                    // MAIN/.git/worktrees/NAME
                    string main = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(line["gitdir: ".Length..].Trim(), directory.FullName))));
                    return Path.Combine(main, ".tmp", FileName);
                }
            }
            return null;
        }
    }
}

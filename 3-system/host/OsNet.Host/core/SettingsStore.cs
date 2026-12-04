using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Apps;

namespace OsNet.Host
{
    /// <summary>
    /// A documented key's rule (<see cref="SettingKeys"/>): its built-in default, and the form a value is stored in, null
    /// for a value it does not take.
    /// </summary>
    internal sealed record SettingRule(string BuiltInDefault, Func<string, string> Normalize);

    /// <summary>
    /// <see cref="ISettingsStore"/>: the values set, over defaults from configuration and the rules, persisted as
    /// <c>KEY=VALUE</c> lines to one file, written whole on each change (to a <c>.new</c> file, then renamed over it).
    /// </summary>
    internal sealed class SettingsStore : ISettingsStore
    {
        public const string DefaultPath = "/disk/config/settings.conf";

        private const string Header = "# os.net's settings (ISettingsStore, Desktop-Plan.md DT6): KEY=VALUE per line, written by the host";

        private readonly Lock _lock = new Lock();
        private readonly Lock _fileLock = new Lock();
        private readonly SortedDictionary<string, string> _set = new SortedDictionary<string, string>(StringComparer.Ordinal);
        private readonly IReadOnlyDictionary<string, SettingRule> _rules;
        private readonly Func<string, string> _configured;
        private readonly Action<string> _log;
        private long _version;
        private TaskCompletionSource _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <param name="rules">The documented keys.</param>
        /// <param name="configured">A key's value in the host's configuration (the image's <c>config</c>), the default over the built-in one; null for none.</param>
        /// <param name="path">The file values are persisted to; null keeps them for the boot only.</param>
        /// <param name="log">A line to the nucleus log, in the host.</param>
        public SettingsStore(IReadOnlyDictionary<string, SettingRule> rules, Func<string, string> configured, string path, Action<string> log)
        {
            _rules = rules;
            _configured = configured;
            Path = path;
            _log = log;
        }

        public string Path { get; }

        /// <summary>The host's: called after each change, outside the store's locks, with the key and its new value.</summary>
        public Action<string, string> Changed { get; set; }

        public long Version => Interlocked.Read(ref _version);

        public static bool IsKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > ISettingsStore.MaximumKeyLength || key[0] == '.' || key[^1] == '.')
                return false;
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' || (c == '.' && key[i - 1] != '.')))
                    return false;
            }
            return true;
        }

        /// <summary>The value as stored; null when <paramref name="key"/> does not take it.</summary>
        public string Normalize(string key, string value)
        {
            if (value == null || value.Length > ISettingsStore.MaximumValueLength || value.Any(char.IsControl))
                return null;
            return _rules.TryGetValue(key, out SettingRule rule) ? rule.Normalize(value) : value;
        }

        /// <summary>The image's value when the key's rule takes it, else the built-in one.</summary>
        public string DefaultOf(string key)
        {
            string configured = _configured(key);
            if (configured != null)
            {
                string normalized = Normalize(key, configured);
                if (normalized != null)
                    return normalized;
                _log($"settings: the configured {key}={configured} is not a value it takes: its built-in default instead");
            }
            return _rules.TryGetValue(key, out SettingRule rule) ? rule.BuiltInDefault : null;
        }

        public string Get(string key)
        {
            if (!IsKey(key))
                return null;
            lock (_lock)
            {
                if (_set.TryGetValue(key, out string value))
                    return value;
            }
            return DefaultOf(key);
        }

        public IReadOnlyList<Setting> List()
        {
            Dictionary<string, string> set;
            lock (_lock)
                set = new Dictionary<string, string>(_set, StringComparer.Ordinal);
            return _rules.Keys.Union(set.Keys).OrderBy(key => key, StringComparer.Ordinal).Select(key =>
            {
                string fallback = DefaultOf(key);
                bool isSet = set.TryGetValue(key, out string value);
                return new Setting { Key = key, Value = isSet ? value : fallback, Default = fallback, IsSet = isSet };
            }).ToArray();
        }

        public bool Set(string key, string value)
        {
            if (!IsKey(key) || Normalize(key, value) is not { } normalized)
                return false;
            string before = Get(key);
            lock (_lock)
            {
                if (_set.TryGetValue(key, out string current) && current == normalized)
                    return true;
                _set[key] = normalized;
            }
            Announce(key, before, normalized);
            return true;
        }

        public bool Reset(string key)
        {
            if (!IsKey(key))
                return false;
            string before;
            lock (_lock)
            {
                if (!_set.Remove(key, out before))
                    return true;
            }
            Announce(key, before, DefaultOf(key));
            return true;
        }

        public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
        {
            Task changed;
            lock (_lock)
                changed = _changed.Task;
            return Version != version ? Task.CompletedTask : changed.WaitAsync(cancellationToken);
        }

        /// <summary>
        /// Reads the persisted values, replacing those set this boot (the host's, once the disk is mounted). A line that is
        /// not <c>KEY=VALUE</c> with a value its key takes is skipped and logged; a missing file is no values.
        /// </summary>
        /// <returns>The keys whose value changed.</returns>
        public IReadOnlyList<string> Load()
        {
            if (Path == null || !File.Exists(Path))
                return [];
            string[] lines;
            try
            {
                lines = File.ReadAllLines(Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log($"settings: {Path} not read: {e.Message}");
                return [];
            }
            var loaded = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                if (line.Length == 0 || line[0] == '#')
                    continue;
                int equals = line.IndexOf('=');
                string key = equals > 0 ? line.Substring(0, equals) : null;
                string value = equals > 0 && IsKey(key) ? Normalize(key, line.Substring(equals + 1)) : null;
                if (value == null)
                    _log($"settings: {Path}: skipped a line that is not a setting: {line}");
                else
                    loaded[key] = value;
            }
            var changed = new List<string>();
            var before = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string key in loaded.Keys.Union(_rules.Keys))
                before[key] = Get(key);
            lock (_lock)
            {
                _set.Clear();
                foreach ((string key, string value) in loaded)
                    _set[key] = value;
            }
            foreach ((string key, string value) in before)
            {
                if (Get(key) != value)
                    changed.Add(key);
            }
            _log($"settings: {loaded.Count} read from {Path}" + (loaded.Count != 0 ? ": " + string.Join(", ", loaded.Select(pair => $"{pair.Key}={pair.Value}")) : ""));
            if (changed.Count != 0)
                Bump();
            foreach (string key in changed)
                Changed?.Invoke(key, Get(key));
            return changed;
        }

        private void Announce(string key, string before, string after)
        {
            Persist();
            Bump();
            _log($"settings: {key}={after}");
            if (before != after)
                Changed?.Invoke(key, after);
        }

        private void Bump()
        {
            TaskCompletionSource previous;
            lock (_lock)
            {
                Interlocked.Increment(ref _version);
                previous = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            previous.TrySetResult();
        }

        /// <summary>Writes the values set; a failure leaves them set for the boot, and says so.</summary>
        private void Persist()
        {
            if (Path == null)
                return;
            lock (_fileLock)
            {
                var text = new StringBuilder(Header).Append('\n');
                lock (_lock)
                {
                    foreach ((string key, string value) in _set)
                        text.Append(key).Append('=').Append(value).Append('\n');
                }
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                    File.WriteAllText(Path + ".new", text.ToString());
                    File.Move(Path + ".new", Path, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log($"settings: not persisted to {Path}: {e.Message}");
                }
            }
        }

        /// <summary>The documented keys' rules; <paramref name="layouts"/> are the keyboard layouts there are.</summary>
        public static Dictionary<string, SettingRule> SystemRules(IReadOnlyList<string> layouts) => new Dictionary<string, SettingRule>(StringComparer.Ordinal)
        {
            [SettingKeys.DisplayScale] = new SettingRule("200", ScaleValue),
            [SettingKeys.InputLayout] = new SettingRule("us", value => layouts.Contains(value) ? value : null),
            [SettingKeys.DesktopTheme] = new SettingRule("dark", value => value is "dark" or "light" ? value : null),
            [SettingKeys.DesktopAccent] = new SettingRule("sky", value => value is "sky" or "indigo" or "violet" or "rose" or "amber" or "emerald" ? value : null),
            [SettingKeys.RemoteMode] = new SettingRule("local", value => value is "local" or "mirror" or "web" or "mirror+web" ? value : null),
            [SettingKeys.RemoteMirrorAddress] = new SettingRule("0.0.0.0", AddressValue),
            [SettingKeys.RemoteMirrorPort] = new SettingRule("8082", PortValue),
            [SettingKeys.RemoteWebAddress] = new SettingRule("0.0.0.0", AddressValue),
            [SettingKeys.RemoteWebPort] = new SettingRule("8083", PortValue),
        };

        /// <summary><c>auto</c>, or the percentage without its sign, as <see cref="DisplaySettingsService.TryParse"/> takes it.</summary>
        private static string ScaleValue(string value)
            => !DisplaySettingsService.TryParse(value, out int percent) ? null
               : percent == OsNet.Devices.IDisplaySettings.Auto ? "auto" : percent.ToString(CultureInfo.InvariantCulture);

        private static string PortValue(string value)
            => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535
                ? port.ToString(CultureInfo.InvariantCulture) : null;

        /// <summary>A dotted IPv4 address, four numbers 0–255.</summary>
        private static string AddressValue(string value)
        {
            string[] parts = value.Split('.');
            return parts.Length == 4 && parts.All(part => part.Length is >= 1 and <= 3 && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int b) && b <= 255)
                ? string.Join('.', parts.Select(part => int.Parse(part, CultureInfo.InvariantCulture))) : null;
        }
    }
}

using OsNet.Apps;
using OsNet.Host;

namespace OsNet.Kernel.HostTests;

/// <summary>The settings store (ISettingsStore, Desktop-Plan.md DT6): keys and values it takes, defaults, persistence, and the waits that follow it.</summary>
public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("osnet-settings-").FullName;
    private readonly List<string> _log = new List<string>();
    private readonly Dictionary<string, string> _configuration = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string File => Path.Combine(_directory, "config", "settings.conf");

    private SettingsStore Store()
        => new SettingsStore(SettingsStore.SystemRules(["us", "de"]), key => _configuration.GetValueOrDefault(key.Replace('.', ':')), File, _log.Add);

    [Theory]
    [InlineData("display.scale", true)]
    [InlineData("calculator.mode", true)]
    [InlineData("a-b.c1", true)]
    [InlineData("x", true)]
    [InlineData("", false)]
    [InlineData("Display.Scale", false)]
    [InlineData(".scale", false)]
    [InlineData("display.", false)]
    [InlineData("display..scale", false)]
    [InlineData("display scale", false)]
    [InlineData("display=scale", false)]
    public void KeysAreLowercaseWordsJoinedByDots(string key, bool valid) => Assert.Equal(valid, SettingsStore.IsKey(key));

    [Fact]
    public void LongKeysAndBadValuesAreRefused()
    {
        SettingsStore store = Store();
        Assert.False(store.Set(new string('a', ISettingsStore.MaximumKeyLength + 1), "1"));
        Assert.True(store.Set(new string('a', ISettingsStore.MaximumKeyLength), "1"));
        Assert.False(store.Set("app.note", new string('x', ISettingsStore.MaximumValueLength + 1)));
        Assert.False(store.Set("app.note", "two\nlines"));
        Assert.False(store.Set("app.note", null));
        Assert.True(store.Set("app.note", "a value = with an equals sign"));
        Assert.Equal("a value = with an equals sign", store.Get("app.note"));
    }

    [Theory]
    [InlineData("display.scale", "150%", "150")]
    [InlineData("display.scale", "AUTO", "auto")]
    [InlineData("display.scale", "110", null)]
    [InlineData("input.layout", "de", "de")]
    [InlineData("input.layout", "fr", null)]
    [InlineData("desktop.theme", "light", "light")]
    [InlineData("desktop.theme", "blue", null)]
    [InlineData("remote.mode", "mirror+web", "mirror+web")]
    [InlineData("remote.mode", "vnc", null)]
    [InlineData("remote.mirror.port", "9000", "9000")]
    [InlineData("remote.mirror.port", "0", null)]
    [InlineData("remote.web.port", "65536", null)]
    [InlineData("remote.web.address", "192.168.001.20", "192.168.1.20")]
    [InlineData("remote.web.address", "256.1.1.1", null)]
    [InlineData("remote.mirror.address", "localhost", null)]
    public void DocumentedKeysTakeTheirValuesInTheirForm(string key, string value, string stored)
    {
        SettingsStore store = Store();
        Assert.Equal(stored != null, store.Set(key, value));
        Assert.Equal(stored ?? store.DefaultOf(key), store.Get(key));
    }

    [Fact]
    public void DefaultsAreTheImagesThenTheBuiltInOnes()
    {
        _configuration["display:scale"] = "100";
        _configuration["remote:mode"] = "teleport";
        SettingsStore store = Store();
        Assert.Equal("100", store.Get(SettingKeys.DisplayScale));
        Assert.Equal("local", store.Get(SettingKeys.RemoteMode));
        Assert.Contains(_log, line => line.Contains("remote.mode=teleport"));
        Assert.Equal("dark", store.Get(SettingKeys.DesktopTheme));
        Assert.Equal("8082", store.Get(SettingKeys.RemoteMirrorPort));
        Assert.Null(store.Get("calculator.mode"));
        Setting[] all = store.List().ToArray();
        Assert.Equal(all.Select(setting => setting.Key).Order(StringComparer.Ordinal), all.Select(setting => setting.Key));
        Assert.All(all, setting => Assert.False(setting.IsSet));
        Assert.Contains(all, setting => setting is { Key: "input.layout", Value: "us", Default: "us" });
    }

    [Fact]
    public async Task SetPersistsAndWakesAWaiterAndResetForgets()
    {
        SettingsStore store = Store();
        var changes = new List<string>();
        store.Changed = (key, value) => changes.Add($"{key}={value}");
        long version = store.Version;
        Task next = store.WaitForChangeAsync(version);
        Assert.False(next.IsCompleted);
        Assert.True(store.Set(SettingKeys.DesktopTheme, "light"));
        await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(version + 1, store.Version);
        Assert.Contains("desktop.theme=light", System.IO.File.ReadAllLines(File));
        Assert.True(store.Set(SettingKeys.DesktopTheme, "light"));
        Assert.Equal(version + 1, store.Version);                 // the same value is no change
        Assert.Contains(store.List(), setting => setting is { Key: "desktop.theme", Value: "light", Default: "dark", IsSet: true });

        Assert.True(store.Reset(SettingKeys.DesktopTheme));
        Assert.Equal("dark", store.Get(SettingKeys.DesktopTheme));
        Assert.DoesNotContain(System.IO.File.ReadAllLines(File), line => line.StartsWith("desktop.theme", StringComparison.Ordinal));
        Assert.Equal(["desktop.theme=light", "desktop.theme=dark"], changes);
        Assert.False(System.IO.File.Exists(File + ".new"));

        using var cancel = new CancellationTokenSource();
        Task waiting = store.WaitForChangeAsync(store.Version, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public void AValueSetToTheDefaultStaysSetAndAnnouncesNoValueChange()
    {
        SettingsStore store = Store();
        var changes = new List<string>();
        store.Changed = (key, value) => changes.Add(key);
        long version = store.Version;
        Assert.True(store.Set(SettingKeys.InputLayout, "us"));
        Assert.True(store.List().Single(setting => setting.Key == "input.layout").IsSet);
        Assert.Equal(version + 1, store.Version);
        Assert.Empty(changes);
    }

    [Fact]
    public void LoadReadsWhatAnotherBootWroteAndSkipsWhatIsNotASetting()
    {
        SettingsStore first = Store();
        Assert.True(first.Set(SettingKeys.DisplayScale, "150"));
        Assert.True(first.Set("calculator.mode", "scientific"));
        System.IO.File.AppendAllLines(File, ["desktop.theme=blue", "no equals sign", "Bad.Key=1", "", "# a comment"]);

        SettingsStore second = Store();
        var changes = new List<string>();
        second.Changed = (key, value) => changes.Add($"{key}={value}");
        long version = second.Version;
        IReadOnlyList<string> changed = second.Load();
        Assert.Equal("150", second.Get(SettingKeys.DisplayScale));
        Assert.Equal("scientific", second.Get("calculator.mode"));
        Assert.Equal("dark", second.Get(SettingKeys.DesktopTheme));
        Assert.Equal(["calculator.mode", "display.scale"], changed.Order(StringComparer.Ordinal));
        Assert.Contains("display.scale=150", changes);
        Assert.Equal(version + 1, second.Version);
        Assert.Equal(3, _log.Count(line => line.Contains("skipped a line")));
    }

    [Fact]
    public void WithoutItsFileTheStoreHasNoValuesAndKeepsWhatIsSetForTheBoot()
    {
        SettingsStore store = Store();
        Assert.Empty(store.Load());
        var inMemory = new SettingsStore(SettingsStore.SystemRules(["us"]), _ => null, path: null, _log.Add);
        Assert.True(inMemory.Set(SettingKeys.RemoteMode, "mirror"));
        Assert.Equal("mirror", inMemory.Get(SettingKeys.RemoteMode));
        string blocked = Path.Combine(_directory, "a-file");
        System.IO.File.WriteAllText(blocked, "");
        var unwritable = new SettingsStore(SettingsStore.SystemRules(["us"]), _ => null, Path.Combine(blocked, "settings.conf"), _log.Add);
        Assert.True(unwritable.Set(SettingKeys.RemoteMode, "web"));
        Assert.Equal("web", unwritable.Get(SettingKeys.RemoteMode));
        Assert.Contains(_log, line => line.Contains("not persisted"));
    }
}

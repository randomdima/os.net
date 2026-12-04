using System.Text;
using BlazorNative;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Text;
using Desktop;
using OsNet.Apps;
using OsNet.Devices;

namespace OsNet.Apps.Tests;

/// <summary>
/// The desktop (Desktop-Plan.md DT1) off screen over fake system services, through its own native startup: the home
/// screen from the catalogue and manifests, tabs by shortcuts and by the page's controls, the sidebar's widgets on their
/// tick and its rail, the theme sheet.
/// </summary>
public class DesktopTests
{
    private const int Width = 1280, Height = 800;

    /// <summary>The fonts Blazor Native's package puts beside the tests; loaded once, used by one test at a time (the class's tests run in sequence).</summary>
    private static readonly TextPort Fonts = TextPort.Load(Path.Combine(AppContext.BaseDirectory, "fonts"));

    private const string SquareIcon = "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAxIDEiPjxyZWN0IHdpZHRoPSIxIiBoZWlnaHQ9IjEiLz48L3N2Zz4=";

    private sealed class FakeApp(int id, string commandLine, FakeApps manager) : IRunningApp
    {
        public readonly TaskCompletionSource<int> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AppStartOptions Options;
        public int Id => id;
        public string Name => commandLine.Split(' ')[0];
        public string CommandLine => commandLine;
        public bool Isolated => false;
        public AppState State { get; set; } = AppState.Running;
        public long StartedAt { get; init; } = Environment.TickCount64;
        public int OpenDescriptors => 0;
        public IAppOutput Output => null;
        public Task<int> Completion => Ended.Task;

        public Task<int> StopAsync()
        {
            State = AppState.Unloaded;
            Ended.TrySetResult(IAppManager.StoppedExitCode);
            manager.Changed();
            return Ended.Task;
        }
    }

    private sealed class FakeApps : IAppManager
    {
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<FakeApp> Apps = new();
        public long Version { get; private set; }
        public IReadOnlyList<string> List() => ["broken", "diskhello", "greetserver", "hello", "triangle"];
        public IReadOnlyList<IRunningApp> Running => Apps.Where(app => app.State != AppState.Unloaded).ToList();

        public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
            => Version != version ? Task.CompletedTask : _changed.Task.WaitAsync(cancellationToken);

        public void Changed()
        {
            Version++;
            TaskCompletionSource previous = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }

        public IRunningApp Start(string commandLine) => Start(commandLine, null);

        public IRunningApp Start(string commandLine, AppStartOptions options)
        {
            var app = new FakeApp(Apps.Count + 10, commandLine, this) { Options = options };
            Apps.Add(app);
            Changed();
            return app;
        }

        public int Run(string commandLine) => throw new NotSupportedException();
        public int RunImage(ReadOnlySpan<byte> image, string arguments = "") => throw new NotSupportedException();
        public IRunningApp Find(string id) => Apps.FirstOrDefault(app => app.Name == id);
    }

    private sealed class FakeStatus : ISystemStatus
    {
        public long Uptime = 3_723_000_000_000, Busy;

        public SystemStatus Sample() => new SystemStatus
        {
            UptimeNanoseconds = Uptime, Processors = 4, BusyNanoseconds = Busy, MemoryBytes = 512L << 20, MemoryFreeBytes = 128L << 20,
            HeapBytes = 20L << 20, NetworkUp = true, NetworkAddress = "10.0.2.15",
        };
    }

    /// <summary>A clock that moves only when told, in UTC, whose timers never fire: the tests tick by hand.</summary>
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = new DateTimeOffset(2026, 12, 4, 12, 34, 56, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period) => new Idle();

        private sealed class Idle : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>The desktop started off screen as its startup configures it, over the fakes and a folder of manifests.</summary>
    private sealed class Desk : IDisposable
    {
        public readonly FakeApps Apps = new();
        public readonly FakeStatus Status = new();
        public readonly ManualTime Time = new();
        public readonly BlazorNativeHost Host;
        private readonly string _manifests = Directory.CreateTempSubdirectory("desktop-tests-").FullName;

        public Desk(params string[] configuration)
        {
            File.WriteAllText(Path.Combine(_manifests, "hello.app.json"), "{ \"title\": \"Hello\" }");
            File.WriteAllText(Path.Combine(_manifests, "triangle.app.json"), $"{{ \"title\": \"Triangle\", \"icon\": \"{SquareIcon}\", \"view\": false }}");
            File.WriteAllText(Path.Combine(_manifests, "broken.app.json"), "{ \"name\": ");
            Apps.Apps.Add(new FakeApp(2, "admin", Apps) { StartedAt = 1 });
            BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(["--Manifests=" + _manifests, .. configuration]);
            DesktopStartup.Configure(builder, Apps, Status, time: Time);
            Host = builder.Build();
            Host.Start(Fonts, new GlyphCache(Fonts));
            Frames(3);
        }

        public UiPage Page => Host.Page;

        public Document Document => Host.Page.Document;

        public Interaction Interaction => Host.Page.Interaction;

        public DesktopStatus Widgets => (DesktopStatus)Host.Services.GetService(typeof(DesktopStatus));

        /// <summary>Frames of the host's loop off screen: its pump, then the page brought up to date.</summary>
        public void Frames(int count = 1)
        {
            for (int i = 0; i < count; i++)
            {
                Host.Pump();
                Page.Refresh();
                Page.View.Update(Width, Height);
            }
        }

        public void Key(UiKey key, UiModifiers modifiers = UiModifiers.None, int text = 0)
        {
            Interaction.KeyDown(key, modifiers, text);
            Interaction.KeyUp(key, modifiers);
            Frames();
        }

        public void Ctrl(char c, UiModifiers more = UiModifiers.None) => Key(UiKey.Other, UiModifiers.Control | more, c);

        public void Type(string text)
        {
            foreach (char c in text)
                Interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
            Frames();
        }

        public void Click(Element element)
        {
            Frames();
            var box = Page.View.Layout.BoxOf(element);
            int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
            Interaction.PointerMove(x, y);
            Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            Interaction.PointerUp(Interaction.PrimaryButton, x, y);
            Frames();
        }

        public IEnumerable<Element> Elements()
        {
            var pending = new Stack<Element>([Document.DocumentElement]);
            while (pending.TryPop(out Element element))
            {
                yield return element;
                var children = new List<Element>();
                for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                    children.Add(child);
                for (int i = children.Count - 1; i >= 0; i--)
                    pending.Push(children[i]);
            }
        }

        public IEnumerable<Element> Class(string name) => Elements().Where(e => e.HasClass(name));

        /// <summary>The page of the tab shown: its home screen or its app.</summary>
        public Element ShownPage => Class("page").Single(e => !e.HasClass("hidden"));

        public IEnumerable<Element> Within(Element root, string name)
            => Elements().Where(e => e.HasClass(name) && Ancestors(e).Contains(root));

        private static IEnumerable<Element> Ancestors(Element element)
        {
            for (Node node = element.Parent; node != null; node = node.Parent)
            {
                if (node is Element parent)
                    yield return parent;
            }
        }

        public string[] TabTitles => [.. Class("tab").Select(tab => Within(tab, "title").Single().TextContent)];

        public string ActiveTitle => Within(Class("tab").Single(t => t.HasClass("active")), "title").Single().TextContent;

        public string[] Tiles => [.. Within(ShownPage, "tile").Select(tile => Within(tile, "name").Single().TextContent)];

        public string Text(string name) => Class(name).Single().TextContent;

        public void Dispose()
        {
            Host.Dispose();
            Directory.Delete(_manifests, recursive: true);
        }
    }

    private static string Attribute(Element element, string name) => element.GetAttribute(element.Document.Atoms.Intern(name));

    [Fact]
    public void ItStartsWithOneHomeTabWhoseGridIsTheAppsWithManifestsAndTypingFiltersEveryInstalledApp()
    {
        using var desk = new Desk();
        Assert.Equal(["New tab"], desk.TabTitles);
        Assert.Equal(["Hello", "Triangle"], desk.Tiles);                            // broken's manifest is not one: no tile
        Element triangle = desk.Within(desk.ShownPage, "tile").Single(t => Attribute(t, "data-app") == "triangle");
        Assert.Equal(SquareIcon, Attribute(triangle.FirstElementChild, "src"));
        Assert.True(desk.Within(desk.ShownPage, "tile").First().FirstElementChild.HasClass("monogram"));

        Element filter = desk.Within(desk.ShownPage, "filter").Single();
        Assert.Same(filter, desk.Interaction.Focused);                             // a home screen shown takes the focus
        desk.Type("gre");
        Assert.Equal(["greetserver"], desk.Tiles);                                 // found by name, without a manifest
        desk.Key(UiKey.Enter);
        FakeApp started = desk.Apps.Apps.Last();
        Assert.Equal("greetserver", started.CommandLine);
        Assert.True(started.Options.CaptureOutput);
        Assert.Equal(["greetserver"], desk.TabTitles);                             // the app opened into the home tab
        Assert.Contains("greetserver (11), running", desk.Within(desk.ShownPage, "app-state").Single().TextContent);
    }

    [Fact]
    public void ArrowKeysMoveBetweenTilesAndACommandLineStartsWithItsArguments()
    {
        using var desk = new Desk();
        desk.Key(UiKey.ArrowDown);
        Element[] tiles = [.. desk.Within(desk.ShownPage, "tile")];
        Assert.Same(tiles[0], desk.Interaction.Focused);
        desk.Key(UiKey.ArrowRight);
        Assert.Same(tiles[1], desk.Interaction.Focused);
        desk.Key(UiKey.ArrowUp);                                                   // one row: up from it is the filter
        Assert.True(desk.Interaction.Focused.HasClass("filter"));
        desk.Key(UiKey.ArrowDown);
        desk.Key(UiKey.ArrowRight);
        desk.Key(UiKey.Enter);
        Assert.Equal("triangle", desk.Apps.Apps.Last().CommandLine);
        Assert.Equal(["Triangle"], desk.TabTitles);

        desk.Ctrl('t');
        desk.Type("triangle 3");
        desk.Key(UiKey.Enter);
        Assert.Equal("triangle 3", desk.Apps.Apps.Last().CommandLine);
        Assert.Equal(["Triangle", "Triangle"], desk.TabTitles);
    }

    [Fact]
    public void TabsOpenSwitchMoveAndCloseByShortcutsWhereverTheFocusIs()
    {
        using var desk = new Desk();
        desk.Ctrl('t');
        desk.Ctrl('t');
        Assert.Equal(3, desk.TabTitles.Length);
        Element third = desk.ShownPage;
        Assert.Equal("3", Attribute(third, "data-tab"));
        Assert.Equal("", desk.Within(third, "filter").Single().Control.Value);    // the key was the desktop's: nothing typed
        Assert.Same(desk.Within(third, "filter").Single(), desk.Interaction.Focused);

        string Shown() => Attribute(desk.ShownPage, "data-tab");
        desk.Key(UiKey.Tab, UiModifiers.Control);
        Assert.Equal("1", Shown());
        desk.Key(UiKey.Tab, UiModifiers.Control | UiModifiers.Shift);
        Assert.Equal("3", Shown());
        desk.Ctrl('2');
        Assert.Equal("2", Shown());
        desk.Ctrl('9');
        Assert.Equal("3", Shown());
        desk.Key(UiKey.PageUp, UiModifiers.Control);
        Assert.Equal("2", Shown());

        desk.Key(UiKey.PageUp, UiModifiers.Control | UiModifiers.Shift);         // tab 2 moves before tab 1
        Assert.Equal(["2", "1", "3"], desk.Class("tab").Select(t => Attribute(t, "data-tab")));
        desk.Ctrl('w');
        Assert.Equal(["1", "3"], desk.Class("tab").Select(t => Attribute(t, "data-tab")));
        Assert.Equal("1", Shown());                                                // its right neighbour
        desk.Ctrl('w');
        desk.Ctrl('w');
        Assert.Equal(["New tab"], desk.TabTitles);                                 // the last tab closed: a blank one
        Assert.Equal("4", Attribute(desk.ShownPage, "data-tab"));
    }

    [Fact]
    public void ThePagesControlsDoWhatTheShortcutsDo()
    {
        using var desk = new Desk();
        desk.Click(desk.Class("new-tab").Single());
        desk.Click(desk.Class("new-tab").Single());
        Assert.Equal(3, desk.TabTitles.Length);
        Element[] tabs = [.. desk.Class("tab")];
        desk.Click(tabs[0]);
        Assert.Equal("1", Attribute(desk.ShownPage, "data-tab"));

        // Pressed on the first tab and released over the third: the first takes the third's place.
        desk.Frames();
        var from = desk.Page.View.Layout.BoxOf(tabs[0]);
        var to = desk.Page.View.Layout.BoxOf(tabs[2]);
        desk.Interaction.PointerMove(from.X / 64 + 20, from.Y / 64 + 10);
        desk.Interaction.PointerDown(Interaction.PrimaryButton, from.X / 64 + 20, from.Y / 64 + 10);
        desk.Interaction.PointerMove(to.X / 64 + 20, to.Y / 64 + 10);
        desk.Interaction.PointerUp(Interaction.PrimaryButton, to.X / 64 + 20, to.Y / 64 + 10);
        desk.Frames();
        Assert.Equal(["2", "3", "1"], desk.Class("tab").Select(t => Attribute(t, "data-tab")));

        desk.Click(desk.Within(desk.Class("tab").First(), "close").Single());
        Assert.Equal(["3", "1"], desk.Class("tab").Select(t => Attribute(t, "data-tab")));
        Assert.Equal("1", Attribute(desk.ShownPage, "data-tab"));                  // the shown tab stays shown
    }

    [Fact]
    public void ClosingATabStopsTheAppItStarted()
    {
        using var desk = new Desk();
        desk.Type("hello");
        Assert.Equal(["Hello", "diskhello"], desk.Tiles);                          // the app it names first
        desk.Key(UiKey.Enter);
        FakeApp hello = desk.Apps.Apps.Last();
        Assert.Equal("hello", hello.CommandLine);
        Assert.Equal(["Hello"], desk.TabTitles);
        desk.Click(desk.Within(desk.ShownPage, "stop").Single());
        Assert.Equal(AppState.Unloaded, hello.State);
        Assert.Contains("exited with 143", desk.Within(desk.ShownPage, "app-state").Single().TextContent);

        desk.Ctrl('t');
        desk.Type("hello");
        desk.Key(UiKey.Enter);
        FakeApp second = desk.Apps.Apps.Last();
        desk.Ctrl('w');
        Assert.Equal(AppState.Unloaded, second.State);
    }

    [Fact]
    public void TheSidebarsWidgetsTickTogetherAndItCollapsesToARailOfTheTabs()
    {
        using var desk = new Desk();
        Assert.Equal("12:34:56", desk.Within(desk.Class("clock").Single(), "value").Single().TextContent);
        Assert.Equal("Fri 4 Dec · UTC", desk.Within(desk.Class("clock").Single(), "detail").Single().TextContent);
        Assert.Equal("384 of 512 MiB", desk.Within(desk.Class("memory").Single(), "value").Single().TextContent);
        Assert.Equal("1", desk.Within(desk.Class("apps").Single(), "value").Single().TextContent);       // admin; not the desktop
        Assert.Equal("10.0.2.15", desk.Within(desk.Class("network").Single(), "value").Single().TextContent);

        // A second later the processors were busy half the time: every widget follows on the one tick.
        desk.Status.Uptime += 1_000_000_000;
        desk.Status.Busy += 2_000_000_000;
        desk.Time.Now += TimeSpan.FromSeconds(1);
        desk.Type("hello");
        desk.Key(UiKey.Enter);
        desk.Widgets.Tick();
        desk.Frames();
        Assert.Equal("12:34:57", desk.Within(desk.Class("clock").Single(), "value").Single().TextContent);
        Assert.Equal("50%", desk.Within(desk.Class("cpu").Single(), "value").Single().TextContent);
        Assert.Contains("scaleX(0.5)", Attribute(desk.Within(desk.Class("cpu").Single(), "fill").Single(), "style"));
        Assert.Equal("hello, admin", desk.Within(desk.Class("apps").Single(), "detail").Single().TextContent);

        desk.Ctrl('t');
        desk.Ctrl('b');
        Assert.True(desk.Class("sidebar").Single().HasClass("rail"));
        Assert.Equal(["Hello", "New tab"], desk.Class("rail-tab").Select(t => Attribute(t, "title")));
        Assert.Equal(["12:34", "CPU 50%", "mem 75%"], desk.Elements().Where(e => e.Parent is Element p && p.HasClass("readouts")).Select(e => e.TextContent));
        desk.Click(desk.Class("rail-tab").First());
        Assert.Equal("Hello", desk.ActiveTitle);
        desk.Click(desk.Class("toggle").Single());
        Assert.False(desk.Class("sidebar").Single().HasClass("rail"));
    }

    [Fact]
    public void TheThemeIsTheSheetTheSiteServesAndThePagesOwn()
    {
        foreach ((string theme, uint background, string token) in new[] { ("dark", 0x0F172AFFu, "#0f172a"), ("light", 0xF1F5F9FFu, "#f1f5f9") })
        {
            using var desk = new Desk("--Theme=" + theme);
            Element body = desk.Elements().Single(e => e.Tag == KnownAtoms.Body);
            Assert.Equal(background, body.Style.BackgroundColor.Rgba);
            string served = Encoding.UTF8.GetString(desk.Page.Hosted.Load(ThemeSheet.Url, desk.Page.BaseLocation));
            Assert.Contains("--os-background: " + token, served);
        }
    }

    [Fact]
    public void ManifestsAreReadForTheirTitleIconAndFlags()
    {
        AppEntry entry = AppManifest.Parse("uidemo", "{ \"title\": \"UI demo\", \"icon\": \"data:x\", \"view\": true, \"web\": true, \"multiple\": false }");
        Assert.Equal(new AppEntry("uidemo", "UI demo", "data:x", HasView: true, HasWebBuild: true, Multiple: false, Listed: true), entry);
        Assert.Null(AppManifest.Parse("a", "[]"));
        Assert.Null(AppManifest.Parse("a", "{ \"title\": \"\" }"));
        Assert.Null(AppManifest.Parse("a", "{ \"title\": "));
    }

    /// <summary>The hosting model's contract (Desktop-Plan.md §4.1): the components and their model name nothing of the engine's API or os.net's runtime.</summary>
    [Fact]
    public void TheComponentsUseBlazorAndTheDesktopsOwnInterfacesOnly()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "OsNet.proj")))
            root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar)) ?? throw new DirectoryNotFoundException("the repository's root");
        string desktop = Path.Combine(root, "4-apps", "ui", "apps", "Desktop");
        string[] sources = [.. Directory.GetFiles(Path.Combine(desktop, "Components")), .. Directory.GetFiles(Path.Combine(desktop, "Model"))];
        Assert.NotEmpty(sources);
        foreach (string source in sources)
        {
            string text = File.ReadAllText(source);
            Assert.False(text.Contains("BlazorNative", StringComparison.Ordinal) || text.Contains("OsNet.Runtime", StringComparison.Ordinal),
                $"{Path.GetFileName(source)} names Blazor Native's or os.net's runtime API: that belongs in Native/");
        }
    }

    [Fact]
    public void TheShortcutsAreAShortSetAndEveryOtherKeyReachesThePage()
    {
        Assert.Equal(new DesktopShortcut(DesktopAction.NewTab), NativeDesktopHost.ShortcutOf(UiKey.Other, UiModifiers.Control, 't'));
        Assert.Equal(new DesktopShortcut(DesktopAction.CloseTab), NativeDesktopHost.ShortcutOf(UiKey.Other, UiModifiers.Control, 'W'));
        Assert.Equal(new DesktopShortcut(DesktopAction.SelectTab, 0), NativeDesktopHost.ShortcutOf(UiKey.Other, UiModifiers.Control, '1'));
        Assert.Equal(new DesktopShortcut(DesktopAction.SelectTab, int.MaxValue), NativeDesktopHost.ShortcutOf(UiKey.Other, UiModifiers.Control, '9'));
        Assert.Equal(new DesktopShortcut(DesktopAction.NextTab), NativeDesktopHost.ShortcutOf(UiKey.PageDown, UiModifiers.Control, 0));
        Assert.Equal(new DesktopShortcut(DesktopAction.MoveTabRight), NativeDesktopHost.ShortcutOf(UiKey.PageDown, UiModifiers.Control | UiModifiers.Shift, 0));
        Assert.Null(NativeDesktopHost.ShortcutOf(UiKey.Other, UiModifiers.None, 't'));
        Assert.Null(NativeDesktopHost.ShortcutOf(UiKey.Other, UiModifiers.Control, 'a'));          // the fields' select-all
        Assert.Null(NativeDesktopHost.ShortcutOf(UiKey.Other, UiModifiers.Control | UiModifiers.Alt, 't'));
        Assert.Null(NativeDesktopHost.ShortcutOf(UiKey.Tab, UiModifiers.None, 0));
    }
}

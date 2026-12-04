using System.Text;
using BlazorNative;
using BlazorNative.App;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Text;
using BlazorNative.Mirror;
using Desktop;
using Desktop.Development;
using OsNet.Apps;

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

    /// <summary>Calculator's build beside the tests' (build/bin/Calculator/{Configuration}/{TargetFramework}), built with the development host.</summary>
    private static string Calculator()
    {
        string here = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string framework = Path.GetFileName(here), configuration = Path.GetFileName(Path.GetDirectoryName(here));
        string path = Path.GetFullPath(Path.Combine(here, "..", "..", "..", "..", "bin", "Calculator", configuration, framework, "calculator.dll"));
        Assert.True(File.Exists(path), $"{path} is not built");
        return path;
    }

    /// <summary>
    /// The desktop started off screen as its startup configures it, over the development host's fakes and a folder of
    /// manifests. With <paramref name="views"/>, apps with a view too: Calculator (<c>calculator</c>), Calculator again as
    /// an app that may run in several tabs (<c>calc</c>), and a view whose assembly is missing, so that it ends as it
    /// starts (<c>crash</c>).
    /// </summary>
    private sealed class Desk : IDisposable
    {
        public readonly FakeApps Apps;
        public readonly FakeStatus Status = new();
        public readonly ManualTime Time = new();
        public readonly BlazorNativeHost Host;
        private readonly string _manifests = Directory.CreateTempSubdirectory("desktop-tests-").FullName;

        public Desk(params string[] configuration) : this(false, configuration)
        {
        }

        public Desk(bool views, params string[] configuration)
        {
            File.WriteAllText(Path.Combine(_manifests, "hello.app.json"), "{ \"title\": \"Hello\" }");
            File.WriteAllText(Path.Combine(_manifests, "triangle.app.json"), $"{{ \"title\": \"Triangle\", \"icon\": \"{SquareIcon}\", \"view\": false }}");
            File.WriteAllText(Path.Combine(_manifests, "broken.app.json"), "{ \"name\": ");
            string[] installed = ["broken", "diskhello", "greetserver", "hello", "triangle"];
            if (views)
            {
                File.WriteAllText(Path.Combine(_manifests, "calculator.app.json"), $"{{ \"title\": \"Calculator\", \"icon\": \"{SquareIcon}\", \"view\": true }}");
                File.WriteAllText(Path.Combine(_manifests, "calc.app.json"), "{ \"title\": \"Calc\", \"view\": true, \"multiple\": true }");
                File.WriteAllText(Path.Combine(_manifests, "crash.app.json"), "{ \"title\": \"Crash\", \"view\": true }");
                string calculator = Calculator();
                installed = [.. installed, "calc", "calculator", "crash"];
                configuration = ["--Apps:calculator=" + calculator, "--Apps:calc=" + calculator, .. configuration];
            }
            Apps = new FakeApps(installed);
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

        public BlazorNativeViews Views => (BlazorNativeViews)Host.Services.GetService(typeof(BlazorNativeViews));

        /// <summary>Frames of the host's loop off screen: its pump, the views applied, the page brought up to date, the views told.</summary>
        public void Frames(int count = 1)
        {
            for (int i = 0; i < count; i++)
            {
                Host.Pump();
                Page.BeforeUpdate?.Invoke();
                Page.Refresh();
                Page.View.Update(Width, Height);
                Page.AfterUpdate?.Invoke();
            }
        }

        /// <summary>Frames until <paramref name="done"/>, the views' guests running on their threads meanwhile.</summary>
        public void Until(Func<bool> done, string what)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                Frames();
                if (done())
                    return;
                Assert.True(clock.ElapsedMilliseconds < 30_000, $"timed out waiting for {what}");
                Thread.Sleep(5);
            }
        }

        /// <summary>A click on an element of a view's document, through the desktop's interaction at the point its frame shows it.</summary>
        public void Click(UiView view, Element element)
        {
            var frame = Page.View.Layout.BoxOf(view.Applier.Frame);
            var box = view.Applier.View.Layout.BoxOf(element);
            int x = (frame.X + box.X + box.Width / 2) / 64, y = (frame.Y + box.Y + box.Height / 2) / 64;
            Interaction.PointerMove(x, y);
            Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            Interaction.PointerUp(Interaction.PrimaryButton, x, y);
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

        public IEnumerable<Element> Elements() => Tree(Document);

        public static IEnumerable<Element> Tree(Document document)
        {
            var pending = new Stack<Element>([document.DocumentElement]);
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

    private static Element Key(UiView view, string key) => Desk.Tree(view.Applier.Document).Single(e => Attribute(e, "data-key") == key);

    private static string Display(UiView view) => Desk.Tree(view.Applier.Document).Single(e => e.HasClass("display")).TextContent;

    /// <summary>Whether <paramref name="task"/> ends within 20 s: a guest's thread, its context's unloading.</summary>
    private static bool Ended(Task task) => ((IAsyncResult)task).AsyncWaitHandle.WaitOne(20_000);

    /// <summary>
    /// Desktop-Plan DT2: an app with a view opens in its tab as a guest (Calculator, by path, in a load context of its own);
    /// the tab shows the view's title and icon; clicks and keys reach it and its answers come back; closing the tab closes
    /// the view and unloads its context.
    /// </summary>
    [Fact]
    public void AnAppWithAViewOpensInItsTabTitledByItAndClosingTheTabUnloadsIt()
    {
        using var desk = new Desk(views: true);
        Assert.Equal(["Calc", "Calculator", "Crash", "Hello", "Triangle"], desk.Tiles);
        desk.Click(desk.Within(desk.ShownPage, "tile").Single(t => Attribute(t, "data-app") == "calculator"));
        Element frame = desk.Within(desk.ShownPage, "view").Single();
        Assert.Equal(KnownAtoms.Iframe, frame.Tag);
        Assert.Equal("/apps/calculator/", Attribute(frame, "src"));
        Assert.Empty(desk.Apps.Apps.Skip(1));                                     // a view, not an os.net app

        desk.Until(() => desk.Views["calculator"]?.Title == "Calculator", "the view's title");
        UiView calculator = desk.Views["calculator"];
        Assert.Equal(desk.Views["calculator"].Applier.Frame, frame);
        // The view's own icon (its link rel="icon", through its static web assets) wins over the manifest's.
        desk.Until(() => desk.Class("tab").Single().FirstElementChild is { } icon && Attribute(icon, "src") == "/apps/calculator/calculator.svg", "the view's icon in its tab");
        Assert.Equal(["Calculator"], desk.TabTitles);
        Assert.True(calculator.Visible);

        // 7 × 6 = by clicks in the view, then + 3 = by keys: each event crosses to the guest and its display comes back.
        desk.Until(() => calculator.Applier.View?.Layout != null && Desk.Tree(calculator.Applier.Document).Any(e => e.HasClass("display")), "the calculator's keys laid out");
        foreach (string key in new[] { "7", "*", "6", "=" })
        {
            desk.Click(calculator, Key(calculator, key));
            desk.Frames();
        }
        desk.Until(() => Display(calculator) == "42", "7 × 6 computed in the view");
        foreach (char key in "+3=")
            desk.Interaction.KeyDown(UiKey.Other, UiModifiers.None, key);
        desk.Until(() => Display(calculator) == "45", "+ 3 = typed into the view");

        // A second tab: the view's frame is hidden (display: none) and its guest told so; Ctrl+Tab shows it again.
        desk.Ctrl('t');
        desk.Until(() => !calculator.Visible, "the view hidden behind the new tab");
        desk.Key(UiKey.Tab, UiModifiers.Control);
        desk.Until(() => calculator.Visible, "the view shown again");

        // Ctrl+W: the view closes from the desktop's side, its guest ends and its load context unloads.
        desk.Ctrl('w');
        Assert.Null(desk.Views["calculator"]);
        Assert.Equal(MirrorState.Closed, calculator.State);
        Assert.True(Ended(calculator.Unloaded), "the guest's thread did not end, or its context did not unload");
        Assert.Equal(["New tab"], desk.TabTitles);
    }

    /// <summary>
    /// Desktop-Plan §4.2: a view whose app ends (here its startup throws, its assembly missing) is replaced in its tab by a
    /// notice with Reopen, and nothing else on the desktop changes; a one-tab app chosen again shows its tab; an app that
    /// may run in several tabs runs as a guest per tab, each under a name of its own.
    /// </summary>
    [Fact]
    public void AViewThatEndsBecomesItsNoticeAndAnAppInSeveralTabsRunsAGuestPerTab()
    {
        using var desk = new Desk(views: true);
        desk.Type("crash");
        desk.Key(UiKey.Enter);
        desk.Until(() => desk.Within(desk.ShownPage, "notice").Any(), "the ended view's notice");
        Assert.Empty(desk.Within(desk.ShownPage, "view"));
        Assert.NotEmpty(desk.Within(desk.ShownPage, "notice").Single().TextContent);
        Assert.Equal("Crash", desk.Within(desk.ShownPage, "app-title").Single().TextContent);
        Assert.Equal(["Crash"], desk.TabTitles);
        Assert.Null(desk.Views["crash"]);
        desk.Click(desk.Within(desk.ShownPage, "reopen").Single());
        desk.Until(() => desk.Within(desk.ShownPage, "notice").Any(), "the notice again after Reopen");
        Assert.Single(desk.Class("sidebar"));

        // Calc may run in several tabs: two tabs, two guests, calc and calc-2, independent.
        desk.Ctrl('t');
        desk.Type("calc");
        desk.Key(UiKey.Enter);
        desk.Ctrl('t');
        desk.Type("calc");
        desk.Key(UiKey.Enter);
        Assert.Equal(["/apps/calc/", "/apps/calc-2/"], desk.Class("view").Select(f => Attribute(f, "src")));
        desk.Until(() => desk.Views["calc"]?.Applier.View?.Layout != null && desk.Views["calc-2"]?.Applier.View?.Layout != null
            && Desk.Tree(desk.Views["calc-2"].Applier.Document).Any(e => e.HasClass("display")), "both guests laid out");
        UiView first = desk.Views["calc"], second = desk.Views["calc-2"];
        Assert.False(first.Visible);
        desk.Click(second, Key(second, "9"));
        desk.Until(() => Display(second) == "9", "the shown guest's display");
        Assert.Equal("0", Display(first));

        // Calculator has one tab: chosen again from a new tab, its tab is shown and the new one stays home.
        desk.Ctrl('t');
        desk.Type("calculator");
        desk.Key(UiKey.Enter);
        desk.Ctrl('t');
        desk.Type("calculator");
        desk.Key(UiKey.Enter);
        Assert.Equal(5, desk.TabTitles.Length);
        Assert.Equal("/apps/calculator/", Attribute(desk.Within(desk.ShownPage, "view").Single(), "src"));
        Assert.Single(desk.Class("view"), f => Attribute(f, "src") == "/apps/calculator/");
        Assert.Equal("New tab", desk.TabTitles[^1]);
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

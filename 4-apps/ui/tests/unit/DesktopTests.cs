using Microsoft.Extensions.DependencyInjection;
using BlazorNative;
using BlazorNative.Components;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Parsing;
using BlazorNative.Style;
using BlazorNative.Text;
using OsNet.Apps;
using OsNet.Devices;

namespace OsNet.Apps.Tests;

/// <summary>The system UI's page (System-UI-Plan.md U5.2) over a fake app manager: launching by the filter, the list following changes, Stop.</summary>
public class DesktopTests
{
    /// <summary>The fonts Blazor Native's package puts beside the tests; loaded once, used by one test at a time (the class's tests run in sequence).</summary>
    private static readonly ITextPort Fonts = TextPort.Load(Path.Combine(AppContext.BaseDirectory, "fonts"));

    /// <summary>A document from markup, styled with its &lt;style&gt; elements, laid out at 400×300 and painted.</summary>
    private static (Document Document, DocumentView View) Page(string markup)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(markup, "test.html", atoms, diagnostics);
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement.FirstElementChild.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild).Data, "test.html", CssOrigin.Author, atoms, diagnostics));
        }
        Assert.True(diagnostics.Errors == 0, string.Join("\n", diagnostics));
        var view = new DocumentView(document, new StyleEngine(atoms, sheets, 400, 300, diagnostics), new LayoutEngine(Fonts, diagnostics));
        view.Update(400, 300);
        return (document, view);
    }

    /// <summary>The document's elements in document order.</summary>
    private static IEnumerable<Element> Elements(Document document)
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

    private const string Shell = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; } .launch { display: block; }</style></head><body><div id="app"></div></body></html>
        """;

    private sealed class FakeApp(int id, string name) : IRunningApp
    {
        public readonly TaskCompletionSource<int> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FakeApps Manager;
        public int Id => id;
        public string Name => name;
        public string CommandLine => name;
        public bool Isolated => false;
        public AppState State { get; set; } = AppState.Running;
        public long StartedAt { get; } = Environment.TickCount64;
        public int OpenDescriptors => 0;
        public IAppOutput Output => null;
        public Task<int> Completion => Ended.Task;

        public Task<int> StopAsync()
        {
            State = AppState.Unloaded;
            Ended.TrySetResult(IAppManager.StoppedExitCode);
            Manager.Changed();
            return Ended.Task;
        }
    }

    private sealed class FakeApps : IAppManager
    {
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<FakeApp> Apps = new();
        public long Version { get; private set; }
        public IReadOnlyList<string> List() => ["greetserver", "hello", "primes"];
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
            var app = new FakeApp(Apps.Count + 1, commandLine) { Manager = this };
            Apps.Add(app);
            Changed();
            return app;
        }

        public int Run(string commandLine) => throw new NotSupportedException();
        public int RunImage(ReadOnlySpan<byte> image, string arguments = "") => throw new NotSupportedException();
        public IRunningApp Find(string id) => Apps.FirstOrDefault(app => app.Name == id);
    }

    /// <summary>A shell that prompts and answers each line, on a thread of its own as the host's does.</summary>
    private sealed class FakeShell : IShell
    {
        public Task RunSessionAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default) => Task.Run(() =>
        {
            output.Write("os.net> ");
            while (input.ReadLine() is { } line)
            {
                output.WriteLine("you said " + line);
                output.Write("os.net> ");
            }
        });
    }

    private sealed class FakeInput : IInput
    {
        public IInputQueue Open() => throw new NotSupportedException();
        public string Layout { get; private set; } = "us";
        public IReadOnlyList<string> Layouts => ["de", "us"];

        public bool SetLayout(string name)
        {
            if (!Layouts.Contains(name))
                return false;
            Layout = name;
            return true;
        }
    }

    private sealed class FakeStatus : ISystemStatus
    {
        public SystemStatus Sample() => new SystemStatus
        {
            UptimeNanoseconds = 3_723_000_000_000, Processors = 4, MemoryBytes = 512L << 20, MemoryFreeBytes = 128L << 20,
            HeapBytes = 20L << 20, NetworkUp = true, NetworkAddress = "10.0.2.15",
        };
    }

    private sealed class FakeDisplay : IDisplaySettings
    {
        private TaskCompletionSource _changed = new TaskCompletionSource();

        public int ScalePercent { get; private set; }
        public long Version { get; private set; }
        public float Ratio => ScalePercent > 0 ? ScalePercent / 100f : 1;

        public bool SetScale(int percent)
        {
            if (percent != IDisplaySettings.Auto && percent is < 100 or > 400)
                return false;
            ScalePercent = percent;
            Version++;
            TaskCompletionSource changed = _changed;
            _changed = new TaskCompletionSource();
            changed.SetResult();
            return true;
        }

        public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
            => version != Version ? Task.CompletedTask : _changed.Task.WaitAsync(cancellationToken);
    }

    private static (DomRenderer, IServiceProvider) Desktop(Document document, FakeApps apps, FakeInput input = null, FakeDisplay display = null)
    {
        var services = new ServiceCollection().AddUiComponents().AddSingleton<IAppManager>(apps).AddSingleton<IShell>(new FakeShell())
            .AddSingleton<IInput>(input ?? new FakeInput()).AddSingleton<IDisplaySettings>(display ?? new FakeDisplay())
            .AddSingleton<ISystemStatus>(new FakeStatus()).BuildServiceProvider();
        return (new DomRenderer(document, services), services);
    }

    [Fact]
    public async Task TheStatusShowsASampleAndSettingsChangeTheLayoutThemeAndScale()
    {
        (Document document, DocumentView view) = Page(Shell);
        var input = new FakeInput();
        var display = new FakeDisplay();
        (DomRenderer renderer, _) = Desktop(document, new FakeApps(), input, display);
        using (renderer)
        {
            await renderer.AddComponentAsync<global::Desktop.DesktopRoot>(document.GetElementById("app"));
            Assert.Equal("up 1:02:03 · CPU 0% · memory 384 of 512 MiB · heap 20 MiB · 10.0.2.15", document.GetElementById("status").TextContent);
            view.Update(1280, 800);
            var interaction = new Interaction(view, view.Style);
            Element de = Elements(document).First(e => e.HasClass("layout") && e.TextContent == "de");
            interaction.Focus(de, visible: true);
            interaction.KeyDown(UiKey.Enter, UiModifiers.None);
            Assert.Equal("de", input.Layout);
            Assert.True(de.HasClass("chosen"));
            interaction.Focus(document.GetElementById("light"), visible: true);
            interaction.KeyDown(UiKey.Space, UiModifiers.None, ' ');
            interaction.KeyUp(UiKey.Space, UiModifiers.None);
            Assert.True(document.GetElementById("app").FirstElementChild.HasClass("light"));

            Assert.True(Elements(document).First(e => e.HasClass("scale") && e.TextContent == "auto").HasClass("chosen"));
            Element scale = Elements(document).First(e => e.HasClass("scale") && e.TextContent == "150%");
            interaction.Focus(scale, visible: true);
            interaction.KeyDown(UiKey.Enter, UiModifiers.None);
            Assert.Equal(150, display.ScalePercent);
            Assert.True(scale.HasClass("chosen"));
            display.SetScale(IDisplaySettings.Auto);                            // the shell's display scale auto
            renderer.Pump();
            Assert.True(Elements(document).First(e => e.HasClass("scale") && e.TextContent == "auto").HasClass("chosen"));
        }
    }

    private static List<string> Lines(Document document)
        => Elements(document).Where(e => e.HasClass("line")).Select(e => e.TextContent).ToList();

    /// <summary>Pumps until <paramref name="done"/> holds: the shell answers from its own thread.</summary>
    private static bool PumpUntil(DomRenderer renderer, Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++)
        {
            Thread.Sleep(10);
            renderer.Pump();
        }
        return done();
    }

    [Fact]
    public async Task TheTerminalRunsASessionTypedIntoAndShowsItsAnswers()
    {
        (Document document, DocumentView view) = Page(Shell);
        (DomRenderer renderer, _) = Desktop(document, new FakeApps());
        using (renderer)
        {
            await renderer.AddComponentAsync<global::Desktop.DesktopRoot>(document.GetElementById("app"));
            Assert.True(PumpUntil(renderer, () => Lines(document).LastOrDefault() == "os.net> "));
            view.Update(1280, 800);
            var interaction = new Interaction(view, view.Style);
            interaction.KeyDown(UiKey.Tab, UiModifiers.None);
            interaction.KeyDown(UiKey.Tab, UiModifiers.None);           // tabindex 1 is the filter, 2 the command field
            Assert.Equal("command", interaction.Focused?.GetAttribute(document.Atoms.Intern("id")));
            foreach (char c in "echo hi")
                interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
            interaction.KeyDown(UiKey.Enter, UiModifiers.None);
            Assert.True(PumpUntil(renderer, () => Lines(document).Contains("you said echo hi")));
            Assert.Equal(["os.net> echo hi", "you said echo hi", "os.net> "], Lines(document));
            Assert.Equal("", document.GetElementById("command").Control.Value);
        }
    }

    private static List<string> Rows(Document document)
        => Elements(document).Where(e => e.HasClass("row")).Select(e => e.TextContent).ToList();

    [Fact]
    public async Task TheFilterLaunchesTheListFollowsAndStopEndsTheApp()
    {
        (Document document, DocumentView view) = Page(Shell);
        var apps = new FakeApps();
        (DomRenderer created, _) = Desktop(document, apps);
        using DomRenderer renderer = created;
        await renderer.AddComponentAsync<global::Desktop.DesktopRoot>(document.GetElementById("app"));
        Assert.Equal(3, Elements(document).Count(e => e.HasClass("launch")));
        view.Update(1280, 800);
        var interaction = new Interaction(view, view.Style);

        interaction.Focus(document.GetElementById("filter"), visible: true);
        foreach (char c in "gre")
            interaction.KeyDown(UiKey.Other, UiModifiers.None, c);
        Assert.Single(Elements(document), e => e.HasClass("launch"));
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Equal("greetserver", Assert.Single(apps.Apps).Name);
        renderer.Pump();                                                            // the change the start announced
        Assert.Contains("greetserver", Assert.Single(Rows(document)));
        Assert.Equal("1 running", document.GetElementById("summary").TextContent);

        view.Update(1280, 800);
        Element stop = Elements(document).First(e => e.HasClass("stop"));
        LayoutRect box = view.Layout.BoxOf(stop);
        interaction.PointerDown(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        interaction.PointerUp(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        renderer.Pump();
        renderer.Pump();
        Assert.Contains("exited with 143", Assert.Single(Rows(document)));
        Assert.Equal("0 running", document.GetElementById("summary").TextContent);
        Assert.DoesNotContain(Elements(document), e => e.HasClass("stop"));
    }
}

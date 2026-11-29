using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Ui.Components;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Tests;

/// <summary>The system UI's page (System-UI-Plan.md U5.2) over a fake app manager: launching by the filter, the list following changes, Stop.</summary>
[Collection(TextPorts.Collection)]
public class DesktopTests
{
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

    private static (DomRenderer, IServiceProvider) Desktop(Document document, FakeApps apps)
    {
        var services = new ServiceCollection().AddUiComponents().AddSingleton<IAppManager>(apps).AddSingleton<IShell>(new FakeShell()).BuildServiceProvider();
        return (new DomRenderer(document, services), services);
    }

    private static List<string> Lines(Document document)
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass("line")).Select(e => e.TextContent).ToList();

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
        (Document document, DocumentView view) = HitTestTests.Page(Shell);
        (DomRenderer renderer, _) = Desktop(document, new FakeApps());
        using (renderer)
        {
            await renderer.AddComponentAsync<Desktop.DesktopRoot>(document.GetElementById("app"));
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
        => StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass("row")).Select(e => e.TextContent).ToList();

    [Fact]
    public async Task TheFilterLaunchesTheListFollowsAndStopEndsTheApp()
    {
        (Document document, DocumentView view) = HitTestTests.Page(Shell);
        var apps = new FakeApps();
        (DomRenderer created, _) = Desktop(document, apps);
        using DomRenderer renderer = created;
        await renderer.AddComponentAsync<Desktop.DesktopRoot>(document.GetElementById("app"));
        Assert.Equal(3, StyleTests.Elements(document.DocumentElement!, "html:0").Count(e => e.Element.HasClass("launch")));
        view.Update(1280, 800);
        var interaction = new Interaction(view, view.Style);

        interaction.Focus(document.GetElementById("filter"), visible: true);
        foreach (char c in "gre")
            interaction.KeyDown(UiKey.Other, UiModifiers.None, c);
        Assert.Single(StyleTests.Elements(document.DocumentElement!, "html:0"), e => e.Element.HasClass("launch"));
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Equal("greetserver", Assert.Single(apps.Apps).Name);
        renderer.Pump();                                                            // the change the start announced
        Assert.Contains("greetserver", Assert.Single(Rows(document)));
        Assert.Equal("1 running", document.GetElementById("summary").TextContent);

        view.Update(1280, 800);
        Element stop = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.HasClass("stop"));
        Layout.LayoutRect box = view.Layout.BoxOf(stop);
        interaction.PointerDown(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        interaction.PointerUp(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        renderer.Pump();
        renderer.Pump();
        Assert.Contains("exited with 143", Assert.Single(Rows(document)));
        Assert.Equal("0 running", document.GetElementById("summary").TextContent);
        Assert.DoesNotContain(StyleTests.Elements(document.DocumentElement!, "html:0"), e => e.Element.HasClass("stop"));
    }
}

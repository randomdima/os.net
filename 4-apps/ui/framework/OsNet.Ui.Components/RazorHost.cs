using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Ui.App;

namespace OsNet.Ui.Components;

/// <summary>A Razor app's full-screen run (Components-Plan.md §4.1): a shell page, a root component rendered into it, and <see cref="UiHost"/>'s loop.</summary>
public static class RazorHost
{
    /// <summary>
    /// Renders <typeparamref name="T"/> into the element <paramref name="containerId"/> of the <paramref name="shell"/>
    /// markup and runs it full screen for <paramref name="seconds"/> (0: until stopped). It prints, as <paramref name="app"/>, what
    /// the first render cost, and at the end what the last event cost; returns the host's exit code.
    /// <paramref name="configureServices"/> adds what the components inject (the host's services they use);
    /// <paramref name="started"/> sees the page once the components rendered into it (to watch its frames).
    /// </summary>
    public static int Run<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(string app, string shell, int seconds, string containerId = "app", Action<IServiceCollection> configureServices = null,
        Action<UiPage> started = null) where T : IComponent
    {
        (var text, var glyphs) = UiHost.LoadText();
        var page = new UiPage(Path.Combine(UiHost.AppDirectory, app + ".html"), shell, text, glyphs);
        foreach (OsNet.Ui.Diagnostic diagnostic in page.Diagnostics)
            Console.WriteLine($"{app}: {diagnostic}");
        long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
        // Disposed at the end: the renderer is referenced from Components' statics until then, which would keep the app loaded.
        var services = new ServiceCollection().AddUiComponents();
        configureServices?.Invoke(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        using var renderer = new DomRenderer(page.Document, provider);
        Task rendered = renderer.AddComponentAsync<T>(page.Document.GetElementById(containerId));
        // Not waited for: a component that awaits as it initialises finishes through the pump, between frames.
        Console.WriteLine($"{app}: first render {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1024} KiB allocated");
        if (rendered.IsFaulted)
        {
            Console.WriteLine($"{app}: the first render failed: {rendered.Exception.InnerException}");
            return 1;
        }
        page.BeforeFrame = renderer.Pump;
        started?.Invoke(page);
        int code = UiHost.Run(app, page, seconds);
        Console.WriteLine($"{app}: last event {renderer.LastEventMilliseconds:F3} ms, {renderer.LastEventAllocated} B allocated (handler, re-render, diff, DOM edits)");
        return code;
    }
}

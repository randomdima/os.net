using System.Diagnostics;
using OsNet.Ui.Text;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.App;

/// <summary>
/// An app's UI, full screen (Components-Plan.md §4.1, U4.1): the loop that takes input, applies it to the page, brings the
/// page up to date, and presents a frame only when something changed, or every frame while something moves, until the
/// time is up or the app is asked to stop. Links load other documents through a <see cref="UiSession"/>.
/// </summary>
public static class UiHost
{
    /// <summary>The fonts directory beside the app, else the disk's.</summary>
    public static string DefaultFonts => Directory.Exists(Path.Combine(AppContext.BaseDirectory, "fonts")) ? Path.Combine(AppContext.BaseDirectory, "fonts") : "/disk/fonts";

    /// <summary>The text port and glyph cache every page of a process shares.</summary>
    public static (TextPort Text, GlyphCache Glyphs) LoadText(string fonts = null)
    {
        var text = TextPort.Load(fonts ?? DefaultFonts);
        return (text, new GlyphCache(text));
    }

    /// <summary>
    /// Shows <paramref name="page"/> full screen for <paramref name="seconds"/> (0: until the app is asked to stop), with
    /// a new device; a device lost once is made anew. Returns the exit code: 0, or 3 when there is no screen or Vulkan failed.
    /// </summary>
    public static int Run(string app, UiPage page, int seconds = 0, string device = null, bool mailbox = false)
    {
        CancellationToken stopping = UiStop.Get();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using UiDevice gpu = UiDevice.Create(app, screen: true, device);
                using var renderer = new UiRenderer(gpu, page.Glyphs, page.Images);
                using UiScreen screen = UiScreen.TryCreate(gpu, renderer, mailbox, out string reason);
                if (screen == null)
                {
                    Console.WriteLine($"{app}: no screen ({reason})");
                    return 3;
                }
                Show(app, gpu, renderer, screen, page, seconds, stopping);
                return 0;
            }
            catch (VulkanException e) when (e.DeviceLost && attempt == 0)
            {
                Console.WriteLine($"{app}: the GPU device was lost: starting again");
            }
            catch (VulkanException e)
            {
                Console.WriteLine($"{app}: {e.Message}");
                return 3;
            }
        }
    }

    /// <summary>
    /// The loop on a screen already made: the first frame, then <paramref name="afterFirstFrame"/> (htmlview's
    /// measurements), then frames on change until the time is up or <paramref name="stopping"/>. Reports frames, allocation
    /// per frame past the first second, and frame and input timings.
    /// </summary>
    public static void Show(string app, UiDevice device, UiRenderer renderer, UiScreen screen, UiPage page, int seconds, CancellationToken stopping,
        Action<UiPage> afterFirstFrame = null, bool readBack = false)
    {
        using UiInput pointer = UiInput.Open(page, app);         // before "on the screen": a test clicks once it reads that
        Console.WriteLine($"{app}: {screen.Width}x{screen.Height} on {device.Name}, on the screen");
        page.Render(renderer, screen.Width, screen.Height, app);
        pointer.Settle();
        double cost = screen.Present(readBack);
        Console.WriteLine($"{app}: first frame presented, {cost:F2} ms on the app thread, {Environment.TickCount64} ms after boot");
        afterFirstFrame?.Invoke(page);
        var clock = Stopwatch.StartNew();
        int frames = 1;
        var session = new UiSession(page, app);
        var timings = new FrameTimings();
        // Allocation per frame is counted after the first second, past first-use costs (JIT, caches filling).
        long loopAllocated = -1;
        int warmFrames = 0;
        // A frame is drawn only when the page changed (Interaction-Plan.md §4.1): input, or the screen's size, which is polled.
        try
        {
            while (!stopping.IsCancellationRequested && (seconds == 0 || clock.Elapsed.TotalSeconds < seconds))
            {
                int blink = pointer.Tick();
                // While something animates, frames follow one another, paced by presentation; otherwise wait for input or the caret.
                int wait = page.View.NeedsFrames ? 0 : blink >= 0 ? Math.Min(250, blink) : 250;
                if (!pointer.Process(wait))
                    stopping.WaitHandle.WaitOne(wait);
                pointer.Tick();
                page.BeforeFrame?.Invoke();
                if (pointer.TakeNavigation() is { } navigation && (navigation.Href != null ? session.Follow(navigation.Href) : session.Go(navigation.Steps)) is { } next)
                {
                    page = next;
                    renderer.SetImages(page.Images);
                    pointer.SetPage(page);
                }
                bool resized = screen.CheckResized();
                if (resized)
                    Console.WriteLine($"{app}: the screen is now {screen.Width}x{screen.Height}: laid out again");
                long frameStart = Stopwatch.GetTimestamp();
                if (!page.Render(renderer, screen.Width, screen.Height, resized ? app : null))
                {
                    pointer.OldestInput = 0;                            // input that changed nothing is shown by no frame
                    continue;
                }
                screen.Present();
                long presented = Stopwatch.GetTimestamp();
                page.OnPresented(Stopwatch.GetElapsedTime(frameStart, presented).TotalMilliseconds);
                frames++;
                timings.Frame(frameStart, presented, pointer.OldestInput);
                pointer.OldestInput = 0;
                pointer.Settle();
                if (loopAllocated < 0 && clock.ElapsedMilliseconds >= 1000)
                    (loopAllocated, warmFrames) = (GC.GetAllocatedBytesForCurrentThread(), frames);
            }
        }
        finally
        {
            Report(app, clock, frames, loopAllocated, warmFrames, timings);
        }
    }

    /// <summary>The loop's frames, allocation per frame past the first second, and frame and input timings; however it ended (a lost screen too).</summary>
    private static void Report(string app, Stopwatch clock, int frames, long loopAllocated, int warmFrames, FrameTimings timings)
    {
        string allocation = loopAllocated >= 0 && frames > warmFrames
            ? $", {(GC.GetAllocatedBytesForCurrentThread() - loopAllocated) / (frames - warmFrames)} B allocated per frame after the first second" : "";
        Console.WriteLine($"{app}: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s{allocation}");
        timings.Report(app);
    }
}

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using OsNet.Ui.Platform;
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
    /// <summary>The AppContext data a host whose app's files are not beside it (an Android APK's) sets to their directory.</summary>
    public const string AppDirectoryData = "OsNet.Ui.AppDirectory";

    /// <summary>The directory the app's files are in: its fonts, its documents' base.</summary>
    public static string AppDirectory => AppContext.GetData(AppDirectoryData) as string ?? AppContext.BaseDirectory;

    /// <summary>The fonts directory beside the app, else the disk's.</summary>
    public static string DefaultFonts => Directory.Exists(Path.Combine(AppDirectory, "fonts")) ? Path.Combine(AppDirectory, "fonts") : "/disk/fonts";

    /// <summary>The text port and glyph cache every page of a process shares.</summary>
    public static (TextPort Text, GlyphCache Glyphs) LoadText(string fonts = null)
    {
        var text = TextPort.Load(fonts ?? DefaultFonts);
        return (text, new GlyphCache(text));
    }

    /// <summary>
    /// The platform this process runs on (Cross-Platform-Plan.md §4), with its window open: os.net where its kernel says so
    /// (<see cref="UiPlatform.OsNetSystemData"/>; its framework is otherwise linux-x64's), else Windows, else a Wayland
    /// session. Null with the reason when there is none (no display).
    /// </summary>
    /// <remarks>
    /// os.net's is made directly: its reflection finds types but has no metadata to construct them. The desktop ones are
    /// found by name, so an image without them (os.net's disk) is fine.
    /// </remarks>
    public static UiPlatform OpenPlatform(string app, int width, int height, out string reason)
    {
        UiPlatform platform = CreatePlatform(out reason);
        if (platform == null)
            return null;
        try
        {
            reason = platform.Open(app, width, height);
        }
        catch (DllNotFoundException e)
        {
            reason = "no display: " + e.Message;
        }
        if (reason == null)
            return platform;
        platform.Dispose();
        return null;
    }

    /// <summary>
    /// The switch a host packed for one platform turns off (an APK, <c>RuntimeHostConfigurationOption Trim="true"</c>), with
    /// <see cref="PlatformFactory"/> set: trimming then drops os.net's platform and the search by name.
    /// </summary>
    public const string FindsPlatformSwitch = "OsNet.Ui.App.FindsPlatform";

    [FeatureSwitchDefinition(FindsPlatformSwitch)]
    private static bool FindsPlatform => !AppContext.TryGetSwitch(FindsPlatformSwitch, out bool on) || on;

    /// <summary>Makes the platform, for a host packed for one platform; null: it is found (os.net's, or a desktop's by name).</summary>
    public static Func<UiPlatform> PlatformFactory { get; set; }

    /// <summary>The platform this process runs on, not yet open; null with the reason when there is none.</summary>
    internal static UiPlatform CreatePlatform(out string reason)
    {
        reason = null;
        if (PlatformFactory != null)
            return PlatformFactory();
        if (!FindsPlatform)
        {
            reason = "no display: the host makes its platform, and set none";
            return null;
        }
        if (AppContext.GetData(UiPlatform.OsNetSystemData) != null)
            return new OsNet.Ui.Platform.OsNet.OsNetPlatform();
        string name = DesktopPlatform;
        if (name == null)
        {
            reason = "no display: neither os.net, Windows, a Wayland session (WAYLAND_DISPLAY) nor an X server (DISPLAY)";
            return null;
        }
        Type type = Type.GetType($"OsNet.Ui.Platform.{name}.{name}Platform, OsNet.Ui.Platform.{name}", throwOnError: false);
        if (type == null)
        {
            reason = $"no display: the {name} platform (OsNet.Ui.Platform.{name}) is not beside the app";
            return null;
        }
        return (UiPlatform)Activator.CreateInstance(type);
    }

    /// <summary>
    /// The desktop platform's name: Win32 on Windows; Android there; on Linux Wayland in a Wayland session, else X11 with an X
    /// server; else null. OSNET_UI_PLATFORM names one instead (X11 under a Wayland session's XWayland).
    /// </summary>
    internal static string DesktopPlatform
        => Environment.GetEnvironmentVariable("OSNET_UI_PLATFORM") is { Length: > 0 } chosen ? chosen
            : OperatingSystem.IsWindows() ? "Win32"
            : OperatingSystem.IsAndroid() ? "Android"
            : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ? "Wayland"
            : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ? "X11" : null;

    /// <summary>The size a window opens at: the page's osnet-viewport, else 1280×800.</summary>
    public static (int Width, int Height) WindowSize(UiPage page) => page.Viewport ?? (1280, 800);

    /// <summary>
    /// Shows <paramref name="page"/> on the platform's screen or window (Cross-Platform-Plan.md §4) for
    /// <paramref name="seconds"/> (0: until the app is asked to stop), with a new device; a device lost once is made anew.
    /// Returns the exit code: 0, or 3 when there is no display or Vulkan failed.
    /// </summary>
    public static int Run(string app, UiPage page, int seconds = 0, string device = null, bool mailbox = false)
    {
        UiSystemCheck.Result check = UiSystemCheck.Run(app);
        if (!check.Display || !check.Vulkan)
            return 3;
        (int width, int height) = WindowSize(page);
        using UiPlatform platform = OpenPlatform(app, width, height, out string noDisplay);
        if (platform == null)
        {
            Console.WriteLine($"{app}: {noDisplay}");
            return 3;
        }
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using UiDevice gpu = UiDevice.Create(app, platform.Surface, device);
                using var renderer = new UiRenderer(gpu, page.Glyphs, page.Images);
                using UiScreen screen = OpenScreen(platform, gpu, renderer, mailbox, out string reason);
                if (screen == null)
                {
                    Console.WriteLine($"{app}: no screen ({reason})");
                    return 3;
                }
                Show(app, platform, gpu, renderer, screen, page, seconds, platform.Stopping);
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

    /// <summary>The screen on <paramref name="platform"/>'s surface, at its window's size; null with the reason when there is none.</summary>
    public static UiScreen OpenScreen(UiPlatform platform, UiDevice device, UiRenderer renderer, bool mailbox, out string reason)
    {
        (int width, int height) = platform.Size;
        return UiScreen.TryCreate(device, renderer, platform.Surface, mailbox || platform.PrefersMailbox, width, height, out reason, translucent: platform.DrawsNoFrame);
    }

    /// <summary>
    /// The loop on a screen already made: the first frame, then <paramref name="afterFirstFrame"/> (htmlview's
    /// measurements), then frames on change until the time is up or <paramref name="stopping"/>. Reports frames, allocation
    /// per frame past the first second, and frame and input timings.
    /// </summary>
    public static void Show(string app, UiPlatform platform, UiDevice device, UiRenderer renderer, UiScreen screen, UiPage page, int seconds, CancellationToken stopping,
        Action<UiPage> afterFirstFrame = null, bool readBack = false)
    {
        var pointer = new UiInput(page, app, platform);         // before "on the screen": a test clicks once it reads that
        UiWindowFrame frame = platform.DrawsNoFrame && !platform.Surface.SizedBySurface
            ? pointer.Frame = new UiWindowFrame(platform, pointer, page.Text, (GlyphCache)page.Glyphs, screen.Translucent) : null;
        (int Width, int Height)? framed = Fit(platform, frame, screen);
        screen.CheckResized();                                  // the first frame at the frame's size: its geometry must lie in it
        (int width, int height) = framed ?? (screen.Width, screen.Height);
        Console.WriteLine($"{app}: {width}x{height} on {device.Name}, on the {(platform.Surface.SizedBySurface ? "screen" : platform.Name + " window")}" +
            (frame != null ? $", in a frame the app draws{(screen.Translucent ? " with a shadow" : "")}" : ""));
        frame?.Render(renderer);
        page.Render(renderer, width, height, app);
        pointer.Settle();
        double cost = screen.Present(readBack);
        Console.WriteLine($"{app}: first frame presented, {cost:F2} ms on the app thread, {Environment.TickCount64} ms after boot");
        UiMetrics.FirstFrame(app);
        afterFirstFrame?.Invoke(page);
        var clock = Stopwatch.StartNew();
        int frames = 1;
        var session = new UiSession(page, app);
        var timings = new FrameTimings();
        UiMetrics metrics = UiMetrics.FromEnvironment(app);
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
                int wait = page.View.NeedsFrames && screen.Width > 0 ? 0 : blink >= 0 ? Math.Min(250, blink) : 250;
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
                framed = Fit(platform, frame, screen);
                bool resized = screen.CheckResized();
                (width, height) = framed ?? (screen.Width, screen.Height);
                if (resized)
                    Console.WriteLine($"{app}: the screen is now {screen.Width}x{screen.Height}: laid out again");
                metrics?.Tick(width, height);
                if (screen.Width == 0 || screen.Height == 0 || width == 0 || height == 0)
                    continue;                                           // minimised: nothing to draw into
                long frameStart = Stopwatch.GetTimestamp();
                bool frameChanged = frame?.Render(renderer) ?? false;
                bool changed = page.Render(renderer, width, height, resized ? app : null);
                if (resized && pointer.RevealFocus())
                    changed |= page.Render(renderer, width, height);
                if (!changed && !frameChanged)
                {
                    pointer.OldestInput = 0;                            // input that changed nothing is shown by no frame
                    continue;
                }
                screen.Present();
                long presented = Stopwatch.GetTimestamp();
                page.OnPresented(Stopwatch.GetElapsedTime(frameStart, presented).TotalMilliseconds);
                frames++;
                timings.Frame(frameStart, presented, pointer.OldestInput);
                metrics?.Frame(new FrameCosts(page.View.StyleMilliseconds, page.View.LayoutMilliseconds, page.View.PaintMilliseconds, page.LastInstancesMilliseconds,
                    Stopwatch.GetElapsedTime(frameStart, presented).TotalMilliseconds), screen.LastAcquireMilliseconds, pointer.OldestInput, presented);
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

    /// <summary>
    /// Asks the screen for the window's size, with the frame the app draws if any; the page's size inside that frame, else
    /// null: the page fills the screen.
    /// </summary>
    private static (int Width, int Height)? Fit(UiPlatform platform, UiWindowFrame frame, UiScreen screen)
    {
        if (platform.Surface.SizedBySurface)
            return null;
        if (frame == null)
        {
            screen.Resize(platform.Size.Width, platform.Size.Height);
            return null;
        }
        frame.Layout();
        screen.Resize(frame.Surface.Width, frame.Surface.Height);
        return (frame.Content.Width, frame.Content.Height);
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

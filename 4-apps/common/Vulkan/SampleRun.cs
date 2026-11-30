using System.Diagnostics;
using System.Text;
using OsNet.Runtime;
using Vortice.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>
/// A sample's command line: <c>[SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]
/// [--mailbox] [--paced] [--damage] [--every MS]</c>. SECONDS 0 runs until the app is stopped; --hold ignores the stop request. --frame shows
/// frame N (at 60 fps) every frame, a still for reference images. --size is the off-screen image's (on the screen: the
/// screen's). --check checks the first frame read back, and --dump writes it as a binary PPM. --mailbox presents with
/// VK_PRESENT_MODE_MAILBOX_KHR instead of FIFO; --paced waits, before each frame, until the one before it is shown
/// (VK_KHR_present_wait); --damage presents only what the scene can change (VK_KHR_incremental_present); --every starts a frame every MS milliseconds rather than as soon as
/// the swapchain allows, as a UI that draws on change does.
/// </summary>
internal sealed class SampleOptions
{
    public int Seconds = 30;
    public bool Check, Offscreen, Hold;
    public long Frame = -1;
    public bool Mailbox;
    public bool Paced;
    public bool Damage;
    public int EveryMilliseconds;
    public VkExtent2D Size = new(1280, 800);
    public string Dump;

    public bool ReadsBack => Check || Dump != null;

    /// <summary>The options, or null with <paramref name="error"/> saying what is wrong.</summary>
    public static SampleOptions Parse(string[] args, out string error)
    {
        var options = new SampleOptions();
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--check":
                    options.Check = true;
                    break;
                case "--offscreen":
                    options.Offscreen = true;
                    break;
                case "--hold":
                    options.Hold = true;
                    break;
                case "--mailbox":
                    options.Mailbox = true;
                    break;
                case "--paced":
                    options.Paced = true;
                    break;
                case "--damage":
                    options.Damage = true;
                    break;
                case "--every" when int.TryParse(value, out int every) && every > 0:
                    options.EveryMilliseconds = every;
                    i++;
                    break;
                case "--frame" when long.TryParse(value, out long frame) && frame >= 0:
                    options.Frame = frame;
                    i++;
                    break;
                case "--size" when TryParseSize(value, out VkExtent2D size):
                    options.Size = size;
                    i++;
                    break;
                case "--dump" when value != null:
                    options.Dump = value;
                    i++;
                    break;
                default:
                    if (i == 0 && int.TryParse(args[0], out int seconds) && seconds >= 0)
                    {
                        options.Seconds = seconds;
                        break;
                    }
                    error = "unexpected argument '" + args[i] + "'";
                    return null;
            }
        }
        return options;
    }

    private static bool TryParseSize(string text, out VkExtent2D size)
    {
        size = default;
        int x = text?.IndexOf('x') ?? -1;
        if (x <= 0 || !uint.TryParse(text.AsSpan(0, x), out uint width) || !uint.TryParse(text.AsSpan(x + 1), out uint height)
            || width == 0 || height == 0 || width > 8192 || height > 8192)
            return false;
        size = new VkExtent2D(width, height);
        return true;
    }
}

/// <summary>
/// Runs a sample's scene: on the screen through a swapchain (off screen when there is none, or with --offscreen), its
/// frame times and pacing on the console every 2 s, its first frame read back for --check and --dump.
/// </summary>
internal static class SampleRun
{
    public const VkFormat Format = VkFormat.B8G8R8A8Unorm;
    private const double FramesPerSecond = 60;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static CancellationToken OsNetStopping() => App.Current?.Stopping ?? CancellationToken.None;

    public static int Run(string app, string[] args, Func<Gpu, VkFormat, IScene> createScene)
    {
        SampleOptions options = SampleOptions.Parse(args, out string error);
        if (options == null)
        {
            Console.WriteLine($"{app}: {error}; usage: {app} [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH] [--mailbox] [--paced] [--damage] [--every MS]");
            return 2;
        }
        // os.net's stop request only there (OS-Plan.md §3.14): elsewhere OsNet.Runtime need not be beside the app.
        CancellationToken stopping = options.Hold || AppContext.GetData("OsNet.System") == null ? CancellationToken.None : OsNetStopping();
        try
        {
            using var gpu = new Gpu(app, graphics: true, ScreenPresenter.InstanceExtensions, ScreenPresenter.DeviceExtensions);
            using IScene scene = createScene(gpu, Format);
            string reason = "asked for";
            using ScreenPresenter presenter = options.Offscreen ? null : ScreenPresenter.TryCreate(gpu, Format, options.Mailbox, out reason);
            if (presenter != null)
            {
                presenter.Paced = options.Paced;
                presenter.Damage = options.Damage;
            }
            if (presenter == null)
            {
                Console.WriteLine($"{app}: off screen: {reason}");
                return Offscreen(app, gpu, scene, options, stopping);
            }
            return OnScreen(app, gpu, presenter, scene, options, stopping);
        }
        catch (VulkanFailure e)
        {
            Console.WriteLine($"{app}: {e.Message}");
            return 3;
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"{app}: {e.Message}");
            return 2;
        }
    }

    /// <summary>Moves the scene on to this frame: the still frame for --frame, else frame 0 at time 0 (the one looked at), then the clock's time.</summary>
    private static void Advance(IScene scene, SampleOptions options, long frames, Stopwatch clock)
    {
        if (options.Frame >= 0)
            scene.Advance(options.Frame, options.Frame / FramesPerSecond);
        else
            scene.Advance(frames, frames == 0 ? 0 : clock.Elapsed.TotalSeconds);
    }

    private static int OnScreen(string app, Gpu gpu, ScreenPresenter presenter, IScene scene, SampleOptions options, CancellationToken stopping)
    {
        Console.WriteLine($"{app}: {presenter.Extent.width}x{presenter.Extent.height} on {gpu.Name}, on the screen, {presenter.ImageCount} images" +
            $"{(options.Mailbox ? ", mailbox" : "")}{(presenter.Paced && gpu.PresentWait ? ", paced" : "")}{(presenter.Damage && gpu.IncrementalPresent ? ", damage" : "")}{(options.EveryMilliseconds > 0 ? $", a frame every {options.EveryMilliseconds} ms" : "")}");
        using GpuBuffer pixels = options.ReadsBack ? gpu.CreateBuffer(presenter.Extent.width * presenter.Extent.height * 4, hostVisible: true) : null;
        var clock = Stopwatch.StartNew();
        long frames = 0, reportedAt = 0, steadyAllocated = 0, steadyFrames = 0, lastAcquired = 0, allocatingFrames = 0, allocatingWithCollection = 0;
        int failures = 0, reportFrames = 0, recreations = 0;
        bool looked = false;
        double acquireTotal = 0, recordTotal = 0, submitTotal = 0, presentTotal = 0, intervalTotal = 0, intervalSquares = 0, intervalMax = 0, gpuTotal = 0;
        int gpuFrames = 0;
        while (!stopping.IsCancellationRequested && (options.Seconds == 0 || clock.Elapsed.TotalSeconds < options.Seconds))
        {
            if (options.EveryMilliseconds > 0)
            {
                double due = frames * (double)options.EveryMilliseconds, left = due - clock.Elapsed.TotalMilliseconds;
                if (left >= 1)
                    Thread.Sleep((int)left);
            }
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            int collectionsBefore = GC.CollectionCount(0);
            Advance(scene, options, frames, clock);
            bool look = options.ReadsBack && !looked;
            VkExtent2D extent = presenter.Extent;
            ScreenPresenter.FrameTimes times = presenter.Present(scene, look ? pixels : null);
            if (look && times.Drawn)
            {
                failures = LookAt(app, scene, options, pixels, extent);
                looked = true;
            }
            if (times.Recreated)
            {
                recreations++;
                Console.WriteLine($"{app}: the screen asks for {presenter.Extent.width}x{presenter.Extent.height}: swapchain recreated");
            }
            // Steady state starts after the first report: the first frames warm up (JIT, the swapchain's first use).
            if (reportedAt > 0 && !times.Recreated)
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                steadyAllocated += allocated;
                steadyFrames++;
                if (allocated != 0)
                {
                    allocatingFrames++;
                    allocatingWithCollection += GC.CollectionCount(0) != collectionsBefore ? 1 : 0;
                }
            }
            if (lastAcquired != 0)
            {
                double interval = (times.AcquiredAt - lastAcquired) * 1000.0 / Stopwatch.Frequency;
                intervalTotal += interval;
                intervalSquares += interval * interval;
                intervalMax = Math.Max(intervalMax, interval);
                reportFrames++;
            }
            lastAcquired = times.AcquiredAt;
            acquireTotal += times.Acquire;
            recordTotal += times.Record;
            submitTotal += times.Submit;
            presentTotal += times.Present;
            if (!double.IsNaN(times.GpuTime))
            {
                gpuTotal += times.GpuTime;
                gpuFrames++;
            }
            frames++;
            long now = clock.ElapsedMilliseconds;
            if (now - reportedAt >= 2000 && reportFrames > 0)
            {
                double mean = intervalTotal / reportFrames;
                double spread = Math.Sqrt(Math.Max(intervalSquares / reportFrames - mean * mean, 0));
                Console.WriteLine($"{app}: frame {frames}: acquire {acquireTotal / reportFrames:F2} ms, record {recordTotal / reportFrames:F3} ms, " +
                    $"submit {submitTotal / reportFrames:F3} ms, present {presentTotal / reportFrames:F3} ms, interval {mean:F2} ms (sd {spread:F2}, max {intervalMax:F2}), " +
                    $"{reportFrames * 1000.0 / (now - reportedAt):F0} fps{(gpuFrames > 0 ? $", gpu {gpuTotal / gpuFrames:F3} ms" : "")}");
                reportedAt = now;
                reportFrames = gpuFrames = 0;
                acquireTotal = recordTotal = submitTotal = presentTotal = intervalTotal = intervalSquares = intervalMax = gpuTotal = 0;
            }
        }
        Console.WriteLine($"{app}: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s, {recreations} swapchain recreations, " +
            $"{steadyAllocated} B allocated over the {steadyFrames} after the first 2 s" +
            // Tech-Debt T21's trap: whether a collection on another thread ran while a frame counted bytes.
            (allocatingFrames != 0 ? $" ({allocatingFrames} frames allocated, {allocatingWithCollection} of them with a collection meanwhile)" : ""));
        return Verdict(app, scene, options, frames, failures);
    }

    private static int Offscreen(string app, Gpu gpu, IScene scene, SampleOptions options, CancellationToken stopping)
    {
        using var target = new OffscreenTarget(gpu, options.Size, Format);
        using CommandRecorder recorder = gpu.CreateRecorder();
        Console.WriteLine($"{app}: {options.Size.width}x{options.Size.height} on {gpu.Name}, off screen");
        var clock = Stopwatch.StartNew();
        long frames = 0, reportedAt = 0, reportFrames = 0;
        double drawTotal = 0;
        int failures = 0;
        while (!stopping.IsCancellationRequested && (options.Seconds == 0 || clock.Elapsed.TotalSeconds < options.Seconds))
        {
            long start = Stopwatch.GetTimestamp();
            Advance(scene, options, frames, clock);
            bool look = options.ReadsBack && frames == 0;
            recorder.Begin();
            target.Record(recorder.Buffer, scene, readBack: look);
            recorder.End();
            recorder.SubmitAndWait();
            drawTotal += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (look)
                failures = LookAt(app, scene, options, target.Pixels, target.Extent);
            frames++;
            reportFrames++;
            long now = clock.ElapsedMilliseconds;
            if (now - reportedAt >= 2000)
            {
                Console.WriteLine($"{app}: frame {frames}: draw (record, submit, wait) {drawTotal / reportFrames:F2} ms, {reportFrames * 1000.0 / (now - reportedAt):F0} fps");
                reportedAt = now;
                reportFrames = 0;
                drawTotal = 0;
            }
            double left = 1000.0 / FramesPerSecond - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (left > 1)
                Thread.Sleep((int)left);
        }
        Console.WriteLine($"{app}: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s");
        return Verdict(app, scene, options, frames, failures);
    }

    /// <summary>The frame read back: checked for --check, written for --dump. Returns the check's failures.</summary>
    private static int LookAt(string app, IScene scene, SampleOptions options, GpuBuffer pixels, VkExtent2D extent)
    {
        ReadOnlySpan<uint> frame = pixels.As<uint>()[..(int)(extent.width * extent.height)];
        int failures = options.Check ? scene.Check(frame, (int)extent.width, (int)extent.height) : 0;
        if (options.Dump != null)
        {
            FrameDump.Write(options.Dump, frame, (int)extent.width, (int)extent.height);
            Console.WriteLine($"{app}: frame written to {options.Dump} ({extent.width}x{extent.height})");
        }
        return failures;
    }

    private static int Verdict(string app, IScene scene, SampleOptions options, long frames, int failures)
    {
        if (!options.Check)
            return 0;
        if (frames == 0)
        {
            Console.WriteLine($"{app}: no frame to check");
            return 1;
        }
        Console.WriteLine(failures == 0 ? $"{app}: {scene.Checked}" : $"{app}: {failures} checks of the first frame failed");
        return failures == 0 ? 0 : 1;
    }
}

/// <summary>A frame read back (B8G8R8A8 words), as a binary PPM: what the GPU harness compares with its reference images.</summary>
internal static class FrameDump
{
    public static void Write(string path, ReadOnlySpan<uint> pixels, int width, int height)
    {
        string directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        byte[] header = Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        // One write: the FAT driver writes through, so many small writes would each cost a disk round trip.
        var file = new byte[header.Length + width * height * 3];
        header.CopyTo(file, 0);
        int at = header.Length;
        foreach (uint pixel in pixels[..(width * height)])
        {
            file[at++] = (byte)(pixel >> 16);
            file[at++] = (byte)(pixel >> 8);
            file[at++] = (byte)pixel;
        }
        File.WriteAllBytes(path, file);
    }
}

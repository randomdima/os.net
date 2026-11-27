using System.Diagnostics;
using OsNet.Devices;
using OsNet.Runtime;
using OsNet.Samples.Vulkan;

// text3d [SECONDS] [--check]: the word "OS.Net" in 3D, swaying over a reflective floor, each frame ray marched by the GPU
// through Vulkan and shown on the screen the host lends; frame times go to the console. SECONDS 0 runs until the app is
// stopped. --check looks at the first frame: the "O"'s ring is text, its hole and the sky are not.
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 30;
bool check = args.Contains("--check");
CancellationToken stopping = App.Current?.Stopping ?? CancellationToken.None;

using IScreenLease screen = (App.Current?.Services.GetService(typeof(IScreen)) as IScreen)?.TryAcquire();
if (screen == null)
    Console.WriteLine("text3d: no screen to show on (no GPU scanout, or another app has it); rendering only");
uint width = (uint)(screen?.Width ?? 1280), height = (uint)(screen?.Height ?? 800);
try
{
    return Scene.Run(screen, width, height, seconds, check, stopping);
}
catch (VulkanFailure e)
{
    Console.WriteLine("text3d: " + e.Message);
    return 3;
}
catch (InvalidOperationException e)
{
    Console.WriteLine("text3d: " + e.Message);
    return 2;
}

internal static class Scene
{
    private const float SwayRadians = 0.55f, SwayPerSecond = 0.5f, BobUnits = 0.04f, BobPerSecond = 1.3f;
    private const double FrameMilliseconds = 1000.0 / 60;

    public static int Run(IScreenLease screen, uint width, uint height, int seconds, bool check, CancellationToken stopping)
    {
        using var gpu = new Gpu("text3d");
        using GpuBuffer image = gpu.CreateBuffer(width * height * 4, hostVisible: true);
        using Kernel kernel = gpu.CreateKernel<TextFrame>(Shaders.Text3d, bindings: 1);
        kernel.Bind(0, image);
        using CommandRecorder recorder = gpu.CreateRecorder();
        Console.WriteLine($"text3d: {width}x{height} on {gpu.Name}, {(screen != null ? "on the screen" : "off screen")}");

        var frame = new TextFrame { Camera = new(0, 1.25f, 5.6f), Target = new(0, 0.42f, 0), Focal = 2.4f, Width = width, Height = height };
        var clock = Stopwatch.StartNew();
        double gpuTotal = 0, copyTotal = 0, presentTotal = 0;
        long frames = 0, reportedAt = 0, reportFrames = 0, steadyAllocated = 0, steadyFrames = 0;
        int failures = 0;
        while (!stopping.IsCancellationRequested && (seconds == 0 || clock.Elapsed.TotalSeconds < seconds))
        {
            long frameStart = Stopwatch.GetTimestamp(), allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            float time = frames == 0 ? 0 : (float)clock.Elapsed.TotalSeconds;
            frame.YawRadians = SwayRadians * MathF.Sin(SwayPerSecond * time);
            frame.BobUnits = BobUnits * MathF.Sin(BobPerSecond * time);
            recorder.Begin();
            recorder.Dispatch(kernel, 0, frame, (width + 15) / 16, (height + 15) / 16);
            recorder.End();
            recorder.SubmitAndWait();
            long computed = Stopwatch.GetTimestamp(), copied = computed;
            Span<uint> pixels = image.As<uint>();
            if (check && frames == 0)
                failures = CheckFirstFrame(frame, pixels);
            if (screen != null)
            {
                for (int y = 0; y < height; y++)
                    pixels.Slice(y * (int)width, (int)width).CopyTo(screen.Row(y));
                copied = Stopwatch.GetTimestamp();
                screen.Present(0, 0, (int)width, (int)height);
            }
            long presented = Stopwatch.GetTimestamp();
            gpuTotal += Stopwatch.GetElapsedTime(frameStart, computed).TotalMilliseconds;
            copyTotal += Stopwatch.GetElapsedTime(computed, copied).TotalMilliseconds;
            presentTotal += Stopwatch.GetElapsedTime(copied, presented).TotalMilliseconds;
            // Steady state starts after the first report: the first run after boot allocates once while warming up (544 B
            // measured, none on a second run), and --check's look is in frame 0.
            if (reportedAt > 0)
            {
                steadyAllocated += GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                steadyFrames++;
            }
            frames++;
            reportFrames++;
            long now = clock.ElapsedMilliseconds;
            if (now - reportedAt >= 2000)
            {
                Console.WriteLine($"text3d: frame {frames}, turned {frame.YawRadians * 180 / MathF.PI:F0} degrees: GPU {gpuTotal / reportFrames:F2} ms, " +
                    $"copy {copyTotal / reportFrames:F2} ms, present {presentTotal / reportFrames:F2} ms, {reportFrames * 1000.0 / (now - reportedAt):F0} fps");
                reportedAt = now;
                reportFrames = 0;
                gpuTotal = copyTotal = presentTotal = 0;
            }
            double left = FrameMilliseconds - Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds;
            if (left > 1)
                Thread.Sleep((int)left);
        }
        Console.WriteLine($"text3d: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s{(screen != null ? $", {screen.Errors} present errors" : "")}, " +
            $"{steadyAllocated} B allocated over the {steadyFrames} after the first 2 s");
        if (!check)
            return 0;
        if (frames == 0)
        {
            Console.WriteLine("text3d: no frame to check");
            return 1;
        }
        Console.WriteLine(failures == 0 ? "text3d: the first frame shows the word where it belongs" : $"text3d: {failures} checks of the first frame failed");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>The unturned word's "O": its ring's left stroke is text, its hole and the top-left corner (sky) are not.</summary>
    private static int CheckFirstFrame(in TextFrame frame, ReadOnlySpan<uint> pixels)
    {
        int failures = 0;
        failures += Expect("the O's ring", frame, pixels, frame.Project(TextLayout.Front(TextLayout.RingCentreX - TextLayout.RingRadius, TextLayout.RingCentreY)), text: true);
        failures += Expect("the O's hole", frame, pixels, frame.Project(TextLayout.Front(TextLayout.RingCentreX, TextLayout.RingCentreY)), text: false);
        failures += Expect("the sky", frame, pixels, (0, 0), text: false);
        int shown = 0;
        foreach (uint pixel in pixels)
            shown += pixel >> 24 == TextLayout.TextMask ? 1 : 0;
        Console.WriteLine($"text3d: the word covers {shown * 100.0 / pixels.Length:F1}% of the first frame");
        return failures + (shown * 100 >= pixels.Length ? 0 : 1);
    }

    private static int Expect(string what, in TextFrame frame, ReadOnlySpan<uint> pixels, (int X, int Y) at, bool text)
    {
        bool inside = at.X >= 0 && at.Y >= 0 && at.X < frame.Width && at.Y < frame.Height;
        bool isText = inside && pixels[at.Y * (int)frame.Width + at.X] >> 24 == TextLayout.TextMask;
        if (isText == text)
            return 0;
        Console.WriteLine($"text3d: {what} at ({at.X}, {at.Y}) is {(isText ? "text" : "not text")}");
        return 1;
    }
}

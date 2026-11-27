using System.Diagnostics;
using OsNet.Runtime;
using OsNet.Samples.Vulkan;
using Vortice.Vulkan;

// triangle [SECONDS] [--check] [--offscreen] [--hold]: a turning triangle drawn by Vulkan graphics through an unmodified
// binding and presented through a VK_KHR_display swapchain on the screen the host lends (off screen when there is none, or
// with --offscreen). Frame times and pacing go to the console every 2 s. SECONDS 0 runs until the app is stopped. --check
// reads the first frame back and checks it: background around the triangle, the corners' colours near the corners, their
// mix inside. --hold ignores the stop request, so stopping the app releases its Vulkan objects under a live swapchain.
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 30;
bool check = args.Contains("--check");
bool offscreen = args.Contains("--offscreen");
CancellationToken stopping = args.Contains("--hold") ? CancellationToken.None : App.Current?.Stopping ?? CancellationToken.None;
try
{
    using var gpu = new Gpu("triangle", graphics: true, ScreenPresenter.InstanceExtensions, ScreenPresenter.DeviceExtensions);
    using var pipeline = new TrianglePipeline(gpu, VkFormat.B8G8R8A8Unorm);
    string reason = "asked for";
    using ScreenPresenter presenter = offscreen ? null : ScreenPresenter.TryCreate(gpu, pipeline, out reason);
    if (presenter == null)
    {
        Console.WriteLine($"triangle: off screen: {reason}");
        return Offscreen.Run(gpu, pipeline, 1280, 800, seconds, check, stopping);
    }
    return OnScreen.Run(gpu, presenter, seconds, check, stopping);
}
catch (VulkanFailure e)
{
    Console.WriteLine("triangle: " + e.Message);
    return 3;
}
catch (InvalidOperationException e)
{
    Console.WriteLine("triangle: " + e.Message);
    return 2;
}

internal static class Turning
{
    private const double TurnsPerSecond = 0.25;

    public static float Angle(Stopwatch clock, long frames) => frames == 0 ? 0 : (float)(clock.Elapsed.TotalSeconds * TurnsPerSecond * 2 * Math.PI);
}

internal static class OnScreen
{
    public static int Run(Gpu gpu, ScreenPresenter presenter, int seconds, bool check, CancellationToken stopping)
    {
        Console.WriteLine($"triangle: {presenter.Extent.width}x{presenter.Extent.height} on {gpu.Name}, on the screen, {presenter.ImageCount} images");
        using GpuBuffer pixels = check ? gpu.CreateBuffer(presenter.Extent.width * presenter.Extent.height * 4, hostVisible: true) : null;
        var clock = Stopwatch.StartNew();
        var frame = new TriangleFrame { Scale = 1 };
        long frames = 0, reportedAt = 0, steadyAllocated = 0, steadyFrames = 0, lastAcquired = 0;
        int failures = 0, reportFrames = 0, recreations = 0;
        double acquireTotal = 0, recordTotal = 0, submitTotal = 0, presentTotal = 0, intervalTotal = 0, intervalSquares = 0, intervalMax = 0;
        while (!stopping.IsCancellationRequested && (seconds == 0 || clock.Elapsed.TotalSeconds < seconds))
        {
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            frame.Angle = Turning.Angle(clock, frames);
            frame.Aspect = (float)presenter.Extent.width / presenter.Extent.height;
            bool look = check && frames == 0;
            ScreenPresenter.FrameTimes times = presenter.Present(frame, look ? pixels : null);
            if (look)
                failures = TriangleModel.Check(frame, pixels.As<uint>(), (int)presenter.Extent.width, (int)presenter.Extent.height, (int)presenter.Extent.width, "triangle");
            if (times.Recreated)
            {
                recreations++;
                Console.WriteLine($"triangle: the screen asks for {presenter.Extent.width}x{presenter.Extent.height}: swapchain recreated");
            }
            // Steady state starts after the first report: the first frames warm up (JIT, the swapchain's first use).
            if (reportedAt > 0 && !times.Recreated)
            {
                steadyAllocated += GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                steadyFrames++;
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
            frames++;
            long now = clock.ElapsedMilliseconds;
            if (now - reportedAt >= 2000 && reportFrames > 0)
            {
                double mean = intervalTotal / reportFrames;
                double spread = Math.Sqrt(Math.Max(intervalSquares / reportFrames - mean * mean, 0));
                Console.WriteLine($"triangle: frame {frames}: acquire {acquireTotal / reportFrames:F2} ms, record {recordTotal / reportFrames:F3} ms, " +
                    $"submit {submitTotal / reportFrames:F3} ms, present {presentTotal / reportFrames:F3} ms, interval {mean:F2} ms (sd {spread:F2}, max {intervalMax:F2}), " +
                    $"{reportFrames * 1000.0 / (now - reportedAt):F0} fps");
                reportedAt = now;
                reportFrames = 0;
                acquireTotal = recordTotal = submitTotal = presentTotal = intervalTotal = intervalSquares = intervalMax = 0;
            }
        }
        Console.WriteLine($"triangle: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s, {recreations} swapchain recreations, " +
            $"{steadyAllocated} B allocated over the {steadyFrames} after the first 2 s");
        if (!check)
            return 0;
        Console.WriteLine(failures == 0 ? "triangle: the first frame shows the triangle where it belongs" : $"triangle: {failures} checks of the first frame failed");
        return failures == 0 ? 0 : 1;
    }
}

internal static class Offscreen
{
    public static int Run(Gpu gpu, TrianglePipeline pipeline, uint width, uint height, int seconds, bool check, CancellationToken stopping)
    {
        using var target = new OffscreenTarget(gpu, width, height, pipeline.Format);
        using CommandRecorder recorder = gpu.CreateRecorder();
        Console.WriteLine($"triangle: {width}x{height} on {gpu.Name}, off screen");
        var frame = new TriangleFrame { Aspect = (float)width / height, Scale = 1 };
        var clock = Stopwatch.StartNew();
        long frames = 0, reportedAt = 0, reportFrames = 0;
        double gpuTotal = 0;
        int failures = 0;
        while (!stopping.IsCancellationRequested && (seconds == 0 || clock.Elapsed.TotalSeconds < seconds))
        {
            long start = Stopwatch.GetTimestamp();
            frame.Angle = Turning.Angle(clock, frames);
            recorder.Begin();
            target.Record(recorder.Buffer, pipeline, frame, readBack: check && frames == 0);
            recorder.End();
            recorder.SubmitAndWait();
            gpuTotal += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (check && frames == 0)
                failures = TriangleModel.Check(frame, target.Pixels.As<uint>(), (int)width, (int)height, (int)width, "triangle");
            frames++;
            reportFrames++;
            long now = clock.ElapsedMilliseconds;
            if (now - reportedAt >= 2000)
            {
                Console.WriteLine($"triangle: frame {frames}: draw (record, submit, wait) {gpuTotal / reportFrames:F2} ms, {reportFrames * 1000.0 / (now - reportedAt):F0} fps");
                reportedAt = now;
                reportFrames = 0;
                gpuTotal = 0;
            }
            double left = 1000.0 / 60 - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (left > 1)
                Thread.Sleep((int)left);
        }
        Console.WriteLine($"triangle: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s");
        if (!check)
            return 0;
        Console.WriteLine(failures == 0 ? "triangle: the first frame shows the triangle where it belongs" : $"triangle: {failures} checks of the first frame failed");
        return failures == 0 ? 0 : 1;
    }
}

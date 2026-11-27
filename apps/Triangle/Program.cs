using System.Diagnostics;
using OsNet.Runtime;
using OsNet.Samples.Vulkan;

// triangle [SECONDS] [--check]: a turning triangle drawn by Vulkan graphics through an unmodified binding, rendered off
// screen; frame times go to the console every 2 s. SECONDS 0 runs until the app is stopped. --check reads the first
// frame back and checks it: background around the triangle, the corners' colours near the corners, their mix inside.
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 30;
bool check = args.Contains("--check");
CancellationToken stopping = App.Current?.Stopping ?? CancellationToken.None;
try
{
    return Offscreen.Run(1280, 800, seconds, check, stopping);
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

internal static class Offscreen
{
    private const float TurnsPerSecond = 0.25f;

    public static int Run(uint width, uint height, int seconds, bool check, CancellationToken stopping)
    {
        using var gpu = new Gpu("triangle", graphics: true);
        using var pipeline = new TrianglePipeline(gpu, Vortice.Vulkan.VkFormat.B8G8R8A8Unorm);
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
            frame.Angle = frames == 0 ? 0 : (float)(clock.Elapsed.TotalSeconds * TurnsPerSecond * 2 * Math.PI);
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

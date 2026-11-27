using System.Diagnostics;
using OsNet.Devices;
using OsNet.Runtime;
using OsNet.Samples.Vulkan;

// mandelbrot [SECONDS] [--check]: zooms into the Mandelbrot set, each frame computed by the GPU through Vulkan and shown
// on the screen the host lends; frame times go to the console. SECONDS 0 runs until the app is stopped. --check compares
// the last frame with the CPU's, pixel for pixel.
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 30;
bool check = args.Contains("--check");
CancellationToken stopping = App.Current?.Stopping ?? CancellationToken.None;

using IScreenLease screen = (App.Current?.Services.GetService(typeof(IScreen)) as IScreen)?.TryAcquire();
if (screen == null)
    Console.WriteLine("mandelbrot: no screen to show on (no GPU scanout, or another app has it); computing only");
uint width = (uint)(screen?.Width ?? 1280), height = (uint)(screen?.Height ?? 800);
try
{
    return Zoom.Run(screen, width, height, seconds, check, stopping);
}
catch (VulkanFailure e)
{
    Console.WriteLine("mandelbrot: " + e.Message);
    return 3;
}
catch (InvalidOperationException e)
{
    Console.WriteLine("mandelbrot: " + e.Message);
    return 2;
}

internal static unsafe class Zoom
{
    /// <summary>The seahorse valley: detail at every scale down to Q4.28's resolution.</summary>
    private const double TargetX = -0.743643887037151, TargetY = 0.131825904205330;
    private const double StartSpan = 3.2, ZoomPerFrame = 0.985;
    private const double FrameMilliseconds = 1000.0 / 60;

    public static int Run(IScreenLease screen, uint width, uint height, int seconds, bool check, CancellationToken stopping)
    {
        using var gpu = new Gpu("mandelbrot");
        using GpuBuffer image = gpu.CreateBuffer(width * height * 4, hostVisible: true);
        using Kernel kernel = gpu.CreateKernel(Shaders.Mandelbrot, bindings: 1, pushConstantBytes: (uint)sizeof(MandelbrotView));
        kernel.Bind(0, image);
        using CommandRecorder recorder = gpu.CreateRecorder();
        Console.WriteLine($"mandelbrot: {width}x{height} on {gpu.Name}, {(screen != null ? "on the screen" : "off screen")}");

        var clock = Stopwatch.StartNew();
        double span = StartSpan, gpuTotal = 0, copyTotal = 0, presentTotal = 0;
        long frames = 0, reportedAt = 0, reportFrames = 0;
        MandelbrotView view = default;
        while (!stopping.IsCancellationRequested && (seconds == 0 || clock.Elapsed.TotalSeconds < seconds))
        {
            long frameStart = Stopwatch.GetTimestamp();
            view = MandelbrotView.Of(TargetX, TargetY, span, width, height, (uint)Math.Min(96 + frames / 2, 1500));
            if (view.Step < 8)
            {
                span = StartSpan;               // Q4.28 runs out of resolution: start over
                continue;
            }
            recorder.Begin();
            recorder.Dispatch(kernel, 0, &view, (uint)sizeof(MandelbrotView), (width + 15) / 16, (height + 15) / 16);
            recorder.End();
            recorder.SubmitAndWait();
            long computed = Stopwatch.GetTimestamp(), copied = computed;
            if (screen != null)
            {
                Span<uint> pixels = image.As<uint>();
                for (int y = 0; y < height; y++)
                    pixels.Slice(y * (int)width, (int)width).CopyTo(screen.Row(y));
                copied = Stopwatch.GetTimestamp();
                screen.Present(0, 0, (int)width, (int)height);
            }
            long presented = Stopwatch.GetTimestamp();
            gpuTotal += Stopwatch.GetElapsedTime(frameStart, computed).TotalMilliseconds;
            copyTotal += Stopwatch.GetElapsedTime(computed, copied).TotalMilliseconds;
            presentTotal += Stopwatch.GetElapsedTime(copied, presented).TotalMilliseconds;
            frames++;
            reportFrames++;
            span *= ZoomPerFrame;
            long now = clock.ElapsedMilliseconds;
            if (now - reportedAt >= 2000)
            {
                Console.WriteLine($"mandelbrot: frame {frames}, zoom {StartSpan / span:F0}x, {view.MaxIterations} iterations: GPU {gpuTotal / reportFrames:F2} ms, " +
                    $"copy {copyTotal / reportFrames:F2} ms, present {presentTotal / reportFrames:F2} ms, {reportFrames * 1000.0 / (now - reportedAt):F0} fps");
                reportedAt = now;
                reportFrames = 0;
                gpuTotal = copyTotal = presentTotal = 0;
            }
            double left = FrameMilliseconds - Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds;
            if (left > 1)
                Thread.Sleep((int)left);
        }
        Console.WriteLine($"mandelbrot: {frames} frames in {clock.Elapsed.TotalSeconds:F1} s{(screen != null ? $", {screen.Errors} present errors" : "")}");
        if (!check || frames == 0)
            return 0;
        var reference = new uint[width * height];
        MandelbrotMath.Render(view, reference);
        Span<uint> last = image.As<uint>();
        int wrong = 0;
        for (int i = 0; i < reference.Length; i++)
            wrong += last[i] != reference[i] ? 1 : 0;
        Console.WriteLine(wrong == 0 ? $"mandelbrot: the last frame matches the CPU ({width}x{height}, {view.MaxIterations} iterations)" : $"mandelbrot: {wrong} pixels differ from the CPU");
        return wrong == 0 ? 0 : 1;
    }
}

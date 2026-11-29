using System.Diagnostics;

namespace OsNet.Ui.App;

/// <summary>
/// A line on the app's performance every <c>OSNET_UI_METRICS</c> seconds while it draws (off when unset), for a device
/// with no debugger: frames and their stages on the app thread, the wait for a swapchain image (the display's pace, or a
/// busy GPU), input to presented, allocation, the GC's collections and pauses, the JIT's methods and time (all threads', and
/// the app thread's: background tiering does not stall frames), and the process's CPU. The Android APK sets it.
/// </summary>
internal sealed class UiMetrics
{
    private const string Variable = "OSNET_UI_METRICS";

    private readonly string _app;
    private readonly TimeSpan _interval;
    private readonly List<double> _frames = [], _acquires = [], _inputs = [];
    private double _style, _layout, _paint, _instances;
    private long _start, _allocated, _jitMethods, _jitMethodsHere;
    private int _gen0, _gen1, _gen2;
    private TimeSpan _gcPause, _jitTime, _jitTimeHere, _cpu;

    private UiMetrics(string app, int seconds)
    {
        (_app, _interval) = (app, TimeSpan.FromSeconds(seconds));
        Restart();
    }

    public static UiMetrics FromEnvironment(string app)
        => int.TryParse(Environment.GetEnvironmentVariable(Variable), out int seconds) && seconds > 0 ? new UiMetrics(app, seconds) : null;

    /// <summary>What the time from the process's start to the first frame was: the start-up a person waits through.</summary>
    public static void FirstFrame(string app)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 })
            return;
        TimeSpan sinceStart = DateTime.Now - Process.GetCurrentProcess().StartTime;
        Console.WriteLine($"{app}: metrics: first frame {sinceStart.TotalMilliseconds:F0} ms after the process started; " +
            $"JIT {System.Runtime.JitInfo.GetCompiledMethodCount()} methods in {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} ms; {RuntimeInformation()}");
    }

    public void Frame(FrameCosts costs, double acquireMilliseconds, long input, long presented)
    {
        _frames.Add(costs.Frame);
        _acquires.Add(acquireMilliseconds);
        if (input != 0)
            _inputs.Add(Stopwatch.GetElapsedTime(input, presented).TotalMilliseconds);
        _style += costs.Style;
        _layout += costs.Layout;
        _paint += costs.Paint;
        _instances += costs.Instances;
    }

    /// <summary>Prints the line once the interval is over, if anything was drawn or compiled in it.</summary>
    public void Tick(int width, int height)
    {
        TimeSpan elapsed = Stopwatch.GetElapsedTime(_start);
        if (elapsed < _interval)
            return;
        long jitMethods = System.Runtime.JitInfo.GetCompiledMethodCount();
        if (_frames.Count > 0 || jitMethods != _jitMethods)
        {
            int n = Math.Max(1, _frames.Count);
            TimeSpan cpu = Environment.CpuUsage.TotalTime;
            Console.WriteLine($"{_app}: metrics: {elapsed.TotalSeconds:F0} s at {width}x{height}: {_frames.Count} frames; " +
                $"frame {Stats(_frames)}; stages per frame: style {_style / n:F2}, layout {_layout / n:F2}, paint {_paint / n:F2}, instances {_instances / n:F2} ms; " +
                $"image wait {Stats(_acquires)}; input to presented {(_inputs.Count > 0 ? Stats(_inputs) : "none")}; " +
                $"{(GC.GetAllocatedBytesForCurrentThread() - _allocated) / n / 1024} KiB allocated per frame; " +
                $"GC {GC.CollectionCount(0) - _gen0}/{GC.CollectionCount(1) - _gen1}/{GC.CollectionCount(2) - _gen2} (gen 0/1/2), paused {(GC.GetTotalPauseDuration() - _gcPause).TotalMilliseconds:F0} ms; " +
                $"JIT {jitMethods - _jitMethods} methods in {(System.Runtime.JitInfo.GetCompilationTime() - _jitTime).TotalMilliseconds:F0} ms, " +
                $"{System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - _jitMethodsHere} of them in {(System.Runtime.JitInfo.GetCompilationTime(currentThread: true) - _jitTimeHere).TotalMilliseconds:F0} ms on the app thread; " +
                $"CPU {(cpu - _cpu).TotalMilliseconds / elapsed.TotalMilliseconds * 100:F0} % of a core");
        }
        Restart();
    }

    private void Restart()
    {
        _frames.Clear();
        _acquires.Clear();
        _inputs.Clear();
        (_style, _layout, _paint, _instances) = (0, 0, 0, 0);
        _start = Stopwatch.GetTimestamp();
        _allocated = GC.GetAllocatedBytesForCurrentThread();
        (_gen0, _gen1, _gen2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        _gcPause = GC.GetTotalPauseDuration();
        _jitMethods = System.Runtime.JitInfo.GetCompiledMethodCount();
        _jitTime = System.Runtime.JitInfo.GetCompilationTime();
        _jitMethodsHere = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        _jitTimeHere = System.Runtime.JitInfo.GetCompilationTime(currentThread: true);
        _cpu = Environment.CpuUsage.TotalTime;
    }

    /// <summary>Median, p90 and max in milliseconds.</summary>
    private static string Stats(List<double> values)
    {
        if (values.Count == 0)
            return "none";
        values.Sort();
        return $"median {values[values.Count / 2]:F2}, p90 {values[Math.Min(values.Count - 1, (int)(values.Count * 0.9))]:F2}, max {values[^1]:F2} ms";
    }

    private static string RuntimeInformation()
    {
        string tiered = AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out bool on) && !on ? "off" : "on";
        return $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, " +
            $"{Environment.ProcessorCount} cores, tiered compilation {tiered}";
    }
}

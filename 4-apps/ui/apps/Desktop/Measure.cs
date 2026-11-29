using NativeBlazor.App;

namespace Desktop;

/// <summary>
/// <c>desktop --measure</c> (System-UI-Plan.md U5.6): each presented frame's costs, by what caused it (the component that
/// asked for it names it in <see cref="Cause"/>), reported as medians and maxima at the end; and a script of its own that
/// causes them: terminal bursts, a sample taking the screen and giving it back, an app's start and end, status ticks.
/// </summary>
public static class Measure
{
    public static bool Enabled { get; set; }

    /// <summary>What the next frame shows: set before a component's StateHasChanged; null for input.</summary>
    public static string Cause { get; set; }

    private static readonly Dictionary<string, List<FrameCosts>> s_frames = new();

    public static void Watch(UiPage page) => page.Presented += Record;

    private static void Record(FrameCosts costs)
    {
        string cause = Cause ?? "input";
        Cause = null;
        if (!s_frames.TryGetValue(cause, out List<FrameCosts> frames))
            s_frames[cause] = frames = new List<FrameCosts>();
        frames.Add(costs);
    }

    public static void Report()
    {
        foreach ((string cause, List<FrameCosts> frames) in s_frames.OrderBy(pair => pair.Key))
        {
            static double Median(IEnumerable<double> values)
            {
                double[] sorted = values.OrderBy(v => v).ToArray();
                return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
            }
            Console.WriteLine($"desktop: measure: {cause} frames: {frames.Count}, medians style {Median(frames.Select(f => f.Style)):F2} ms, " +
                $"layout {Median(frames.Select(f => f.Layout)):F2} ms, paint {Median(frames.Select(f => f.Paint)):F2} ms, instances {Median(frames.Select(f => f.Instances)):F2} ms, " +
                $"frame {Median(frames.Select(f => f.Frame)):F2} ms (max {frames.Max(f => f.Frame):F2} ms)");
        }
    }
}

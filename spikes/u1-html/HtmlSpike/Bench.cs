using System.Diagnostics;

namespace HtmlSpike;

/// <summary>Times a workload cold (its first run, JIT included) and warm (median and minimum of the rest), with its allocations.</summary>
static class Bench
{
    public static long LastResult;

    public static void Run(string prefix, string name, int iterations, Func<long> body)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        LastResult = body();
        double cold = watch.Elapsed.TotalMilliseconds;
        long coldBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var times = new List<double>();
        long bytes = 0;
        for (int i = 1; i < iterations; i++)
        {
            before = GC.GetAllocatedBytesForCurrentThread();
            watch.Restart();
            LastResult = body();
            times.Add(watch.Elapsed.TotalMilliseconds);
            bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        times.Sort();
        string warm = times.Count == 0 ? "" :
            $", warm median {times[times.Count / 2]:0.000} ms (min {times[0]:0.000}), {bytes / 1024} KiB allocated";
        Console.WriteLine($"{prefix}: {name}: cold {cold:0.000} ms ({coldBytes / 1024} KiB){warm}; result {LastResult}");
    }
}

using OsNet.Apps;

namespace SystemMonitor;

/// <summary>
/// The graphs of CPU and memory over the history's five minutes, as columns of boxes (the engine has neither SVG nor
/// canvas, Desktop-Plan.md §1.2): a fixed scale of <see cref="Columns"/> columns, each the mean of
/// <see cref="SamplesPerColumn"/> seconds, newest on the right; a history not yet full leaves the left empty.
/// </summary>
public static class Charts
{
    public const int Columns = 100;

    public const int SamplesPerColumn = (ISystemStatusHistory.Capacity + Columns - 1) / Columns;

    /// <summary>The busy share of every processor, in percent, per column, oldest first.</summary>
    public static IReadOnlyList<double> Cpu(IReadOnlyList<SystemStatus> samples)
    {
        var intervals = new List<double>(samples.Count);
        for (int i = 1; i < samples.Count; i++)
            intervals.Add(CpuPercent(samples[i - 1], samples[i]));
        return Bucket(intervals);
    }

    /// <summary>Memory in use (the nucleus's, not only the heap's), in percent of the machine's, per column, oldest first.</summary>
    public static IReadOnlyList<double> Memory(IReadOnlyList<SystemStatus> samples)
        => Bucket([.. samples.Select(MemoryPercent)]);

    /// <summary>The busy share of every processor between two samples, in percent; 0 when no time passed.</summary>
    public static double CpuPercent(SystemStatus before, SystemStatus after)
    {
        long elapsed = (after.UptimeNanoseconds - before.UptimeNanoseconds) * Math.Max(1, after.Processors);
        return elapsed <= 0 ? 0 : Math.Clamp(100.0 * (after.BusyNanoseconds - before.BusyNanoseconds) / elapsed, 0, 100);
    }

    public static double MemoryPercent(SystemStatus sample)
        => sample.MemoryBytes <= 0 ? 0 : Math.Clamp(100.0 * (sample.MemoryBytes - sample.MemoryFreeBytes) / sample.MemoryBytes, 0, 100);

    /// <summary>Means of <see cref="SamplesPerColumn"/> values, grouped from the newest: the last column is always the latest seconds'.</summary>
    private static IReadOnlyList<double> Bucket(IReadOnlyList<double> values)
    {
        var columns = new List<double>(Columns);
        for (int end = values.Count; end > 0 && columns.Count < Columns; end -= SamplesPerColumn)
        {
            int start = Math.Max(0, end - SamplesPerColumn);
            double sum = 0;
            for (int i = start; i < end; i++)
                sum += values[i];
            columns.Add(sum / (end - start));
        }
        columns.Reverse();
        return columns;
    }
}

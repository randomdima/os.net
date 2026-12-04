using System.Globalization;
using OsNet.Apps;

namespace SystemMonitor;

/// <summary>One line of the apps' table, as of one sample of <see cref="IAppMetrics"/> and the one before.</summary>
/// <param name="CpuPercent">Its busy share of every processor since the sample before; null for a first sample.</param>
/// <param name="AgeNanoseconds">Time since it started, when sampled.</param>
public sealed record AppRow(AppUsage Usage, double? CpuPercent, long AgeNanoseconds)
{
    public bool IsSystem => Usage.Id == 0;
}

/// <summary>The apps' table: <see cref="IAppMetrics"/> sampled once a tick while the page is shown (no history per app, Desktop-Plan §8).</summary>
public sealed class AppTable(IAppMetrics metrics)
{
    private AppMetrics _previous;

    public IReadOnlyList<AppRow> Rows { get; private set; } = [];

    /// <summary>Samples the metrics; rates are against the sample before (none for the first).</summary>
    /// <param name="processors">The machine's processors, which a busy share is of.</param>
    public void Sample(int processors)
    {
        AppMetrics now = metrics.Sample();
        long elapsed = _previous == null ? 0 : (now.UptimeNanoseconds - _previous.UptimeNanoseconds) * Math.Max(1, processors);
        long nowMilliseconds = now.UptimeNanoseconds / 1_000_000;
        AppRow Row(AppUsage usage)
        {
            AppUsage before = usage.Id == 0 ? _previous?.System : _previous?.Apps.FirstOrDefault(app => app.Id == usage.Id);
            double? cpu = before == null || elapsed <= 0 ? null : Math.Clamp(100.0 * (usage.CpuNanoseconds - before.CpuNanoseconds) / elapsed, 0, 100);
            long age = usage.Id == 0 ? now.UptimeNanoseconds : Math.Max(0, nowMilliseconds - usage.StartedAt) * 1_000_000;
            return new AppRow(usage, cpu, age);
        }
        List<AppRow> rows = [.. now.Apps.Select(Row)];
        if (now.System != null)
            rows.Add(Row(now.System));
        Rows = rows;
        _previous = now;
    }
}

/// <summary>The monitor's numbers in words, invariant: the guest's culture may be anything.</summary>
public static class Format
{
    public static string Bytes(long bytes) => bytes switch
    {
        >= 10L << 30 => Invariant($"{bytes / (double)(1L << 30):F0} GiB"),
        >= 1L << 30 => Invariant($"{bytes / (double)(1L << 30):F1} GiB"),
        >= 10L << 20 => Invariant($"{bytes >> 20} MiB"),
        >= 1L << 20 => Invariant($"{bytes / (double)(1L << 20):F1} MiB"),
        >= 1L << 10 => Invariant($"{bytes >> 10} KiB"),
        _ => Invariant($"{bytes} B"),
    };

    /// <summary>A span as <c>1:02:03</c>, or <c>2:03</c> under an hour; days as <c>3 d 1:02:03</c>.</summary>
    public static string Duration(long nanoseconds)
    {
        var span = TimeSpan.FromTicks(Math.Max(0, nanoseconds) / 100);
        string time = span.TotalHours >= 1 ? Invariant($"{span.Hours}:{span.Minutes:D2}:{span.Seconds:D2}") : Invariant($"{span.Minutes}:{span.Seconds:D2}");
        return span.Days > 0 ? Invariant($"{span.Days} d {time}") : time;
    }

    /// <summary>CPU time to the tenth of a second: <c>12.3 s</c>.</summary>
    public static string CpuTime(long nanoseconds) => Invariant($"{nanoseconds / 1e9:F1} s");

    public static string Percent(double? percent) => percent is { } value ? Invariant($"{value:F0}%") : "–";

    public static string Hex(int value, int digits) => value.ToString("x" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    public static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

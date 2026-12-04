using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps
{
    /// <summary>
    /// The last minutes of <see cref="ISystemStatus"/>, one sample a second, kept by the host from boot so that a graph of
    /// CPU and memory starts filled when it is first shown (Desktop-Plan.md §8, decided in DT5). Per-app figures have no
    /// history: a view samples <see cref="IAppMetrics"/> while shown.
    /// </summary>
    public interface ISystemStatusHistory
    {
        /// <summary>Samples kept: the newest, five minutes' worth.</summary>
        const int Capacity = 300;

        const int IntervalMilliseconds = 1000;

        /// <summary>The samples kept that were taken after <paramref name="afterUptimeNanoseconds"/>, oldest first (0: every one kept).</summary>
        /// <remarks>A reader passes its newest sample's <see cref="SystemStatus.UptimeNanoseconds"/> to get only what came since.</remarks>
        IReadOnlyList<SystemStatus> Read(long afterUptimeNanoseconds = 0);

        /// <summary>Counts the samples taken.</summary>
        long Version { get; }

        /// <summary>Completes once <see cref="Version"/> is no longer <paramref name="version"/> (at once if it is not).</summary>
        Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default);
    }
}

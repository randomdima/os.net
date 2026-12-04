using System.Collections.Generic;

namespace OsNet.Apps
{
    /// <summary>
    /// What the scheduler and the GC can charge to each running app (Desktop-Plan.md DT5), sampled when asked; the host
    /// keeps nothing per caller. Counters run from the app's start: a rate is the difference of two samples.
    /// </summary>
    /// <remarks>
    /// <para>An app is charged for its own threads: its first one, and every thread a thread of its creates (as its
    /// <c>new Thread</c>, its UI thread), from start to exit, with the time spent in host code they call and in interrupts
    /// that land on them. An isolated app (OS-Plan.md §3.11) is charged for every thread of its universe, its pool's
    /// included.</para>
    /// <para>Not attributable, and charged to <see cref="AppMetrics.System"/> instead: work a trusted app hands to shared
    /// threads (the thread pool's workers, so every <c>Task.Run</c> and continuation that does not run inline, timers,
    /// the socket engine, the finalizer), the host's services and drivers, and the engine's recompilation of hot methods
    /// (a thread of its own). A first compilation runs on the calling thread, so its time is the app's, but the engine's
    /// objects are not counted as the app's allocations. Nor is memory attributable: apps share one GC heap and may
    /// share objects (D34), so what an app's threads allocated is counted, not what of it is still alive; GPU memory is
    /// the GPU driver's to report.</para>
    /// </remarks>
    public interface IAppMetrics
    {
        AppMetrics Sample();
    }

    /// <summary>One sample of <see cref="IAppMetrics"/>.</summary>
    public sealed class AppMetrics
    {
        /// <summary>Time since boot when sampled, as <see cref="SystemStatus.UptimeNanoseconds"/>.</summary>
        public long UptimeNanoseconds { get; init; }

        /// <summary>Time all processors together spent busy since boot, as <see cref="SystemStatus.BusyNanoseconds"/>.</summary>
        public long BusyNanoseconds { get; init; }

        /// <summary>The apps <see cref="IAppManager.Running"/> lists, oldest first.</summary>
        public IReadOnlyList<AppUsage> Apps { get; init; }

        /// <summary>
        /// What no app is charged for: the host, drivers and shared threads (id 0, named <c>"system"</c>), from boot. The
        /// rest of <see cref="BusyNanoseconds"/> is apps that ended, and the idle loop's own polling.
        /// </summary>
        public AppUsage System { get; init; }
    }

    /// <summary>What one app's threads did.</summary>
    public sealed class AppUsage
    {
        /// <summary>As <see cref="IRunningApp.Id"/>; 0 for the system.</summary>
        public int Id { get; init; }

        public string Name { get; init; }

        public AppState State { get; init; }

        public bool Isolated { get; init; }

        /// <summary>When it started, in <c>Environment.TickCount64</c> milliseconds.</summary>
        public long StartedAt { get; init; }

        /// <summary>Its threads alive now.</summary>
        public int Threads { get; init; }

        /// <summary>Its threads that have ended.</summary>
        public int ExitedThreads { get; init; }

        /// <summary>CPU time of its threads, the ended ones' included.</summary>
        public long CpuNanoseconds { get; init; }

        /// <summary>Bytes of managed objects its threads allocated, the ended ones' included, whatever has been collected since.</summary>
        public long AllocatedBytes { get; init; }

        /// <summary>Descriptors it has open (files and sockets), as <see cref="IRunningApp.OpenDescriptors"/>.</summary>
        public int OpenDescriptors { get; init; }
    }
}

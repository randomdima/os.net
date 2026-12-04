using System.Linq;
using OsNet.Apps;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// The host's <see cref="IAppMetrics"/>: the scheduler's charges by owner (Nucleus.ThreadUsage), each running app's
    /// threads being charged to its id from its first thread on (RunningApp), and the descriptors the app owns.
    /// </summary>
    internal sealed class AppMetricsService(AppManager apps) : IAppMetrics
    {
        public AppMetrics Sample()
        {
            Nucleus.CpuValues(out ulong up, out int processors, out ulong idle, out _);
            return new AppMetrics
            {
                UptimeNanoseconds = (long)up,
                BusyNanoseconds = (long)System.Math.Max(0, (double)up * processors - idle),
                Apps = apps.Running.Select(Usage).ToArray(),
                System = Usage(0, "system"),
            };
        }

        private static AppUsage Usage(IRunningApp app)
        {
            Nucleus.ThreadUsage(app.Id, out int threads, out long cpu, out long allocated, out int exited);
            return new AppUsage
            {
                Id = app.Id,
                Name = app.Name,
                State = app.State,
                Isolated = app.Isolated,
                StartedAt = app.StartedAt,
                Threads = threads,
                ExitedThreads = exited,
                CpuNanoseconds = cpu,
                AllocatedBytes = allocated,
                OpenDescriptors = app.OpenDescriptors,
            };
        }

        private static AppUsage Usage(int id, string name)
        {
            Nucleus.ThreadUsage(id, out int threads, out long cpu, out long allocated, out int exited);
            return new AppUsage { Id = id, Name = name, Threads = threads, ExitedThreads = exited, CpuNanoseconds = cpu, AllocatedBytes = allocated };
        }
    }
}

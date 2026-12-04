using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Apps;

namespace OsNet.Host
{
    /// <summary><see cref="ISystemStatusHistory"/>: a ring of the newest samples, which the host's <c>StatusSampler</c> fills once a second.</summary>
    internal sealed class StatusHistory(int capacity = ISystemStatusHistory.Capacity) : ISystemStatusHistory
    {
        private readonly Lock _lock = new Lock();
        private readonly SystemStatus[] _ring = new SystemStatus[capacity];
        private long _version;
        private TaskCompletionSource _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Version => Interlocked.Read(ref _version);

        public void Add(SystemStatus sample)
        {
            TaskCompletionSource previous;
            lock (_lock)
            {
                _ring[_version % _ring.Length] = sample;
                Interlocked.Increment(ref _version);
                previous = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            previous.TrySetResult();
        }

        public IReadOnlyList<SystemStatus> Read(long afterUptimeNanoseconds = 0)
        {
            var samples = new List<SystemStatus>();
            lock (_lock)
            {
                for (long i = Math.Max(0, _version - _ring.Length); i < _version; i++)
                {
                    SystemStatus sample = _ring[i % _ring.Length];
                    if (sample.UptimeNanoseconds > afterUptimeNanoseconds)
                        samples.Add(sample);
                }
            }
            return samples;
        }

        public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
        {
            Task changed;
            lock (_lock)
                changed = _changed.Task;
            return Version != version ? Task.CompletedTask : changed.WaitAsync(cancellationToken);
        }
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// A fence: a sequence number on its queue's timeline (the compute queue's or the graphics ring's), armed by the submission that signals it
    /// (<see cref="FenceTimeline"/>), or signalled by the host. Waiting allocates nothing; <see cref="WaitAsync"/> reuses one
    /// pooled awaitable per fence.
    /// </summary>
    internal sealed class AmdFence(AmdDevice device, ulong handle, bool signalled) : AmdObject(handle), IGpuFence, IValueTaskSource, IThreadPoolWorkItem
    {
        private const int Unsignalled = 0, Pending = 1, HostSignalled = 2;

        private int _state = signalled ? HostSignalled : Unsignalled;
        private FenceTimeline _timeline;
        private uint _sequence;
        private long _submitted;
        private ManualResetValueTaskSourceCore<bool> _waiter;
        private CancellationToken _cancel;
        private int _awaiting;

        internal void Arm(FenceTimeline timeline, uint sequence, long submitted)
        {
            _timeline = timeline;
            _sequence = sequence;
            _submitted = submitted;
            Volatile.Write(ref _state, Pending);
        }

        internal void Reset() => Volatile.Write(ref _state, Unsignalled);

        public GpuWait Status
        {
            get
            {
                if (device.Session.IsLost)
                    return GpuWait.Lost;
                return Volatile.Read(ref _state) switch
                {
                    HostSignalled => GpuWait.Signaled,
                    Pending => device.WaitFor(_timeline, _sequence, _submitted, 0) == GpuWait.Lost ? GpuWait.Lost
                        : _timeline.IsCompleted(_sequence) ? GpuWait.Signaled : GpuWait.Timeout,
                    _ => GpuWait.Timeout,
                };
            }
        }

        public bool IsPending => Volatile.Read(ref _state) == Pending && !_timeline.IsCompleted(_sequence);

        public GpuWait Wait(ulong timeoutNanoseconds)
        {
            if (Volatile.Read(ref _state) == Pending)
            {
                GpuWait result = device.WaitFor(_timeline, _sequence, _submitted, timeoutNanoseconds);
                if (result == GpuWait.Signaled)
                    device.Reclaim();
                return result;
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (true)
            {
                if (device.Session.IsLost)
                    return GpuWait.Lost;
                int state = Volatile.Read(ref _state);
                if (state == HostSignalled)
                    return GpuWait.Signaled;
                if (state == Pending)
                    return Wait(timeoutNanoseconds);
                if (timeoutNanoseconds != ulong.MaxValue && System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks * 100 >= (long)Math.Min(timeoutNanoseconds, long.MaxValue))
                    return GpuWait.Timeout;
                Thread.Sleep(1);
            }
        }

        public void Signal() => Volatile.Write(ref _state, HostSignalled);

        /// <summary>Completes on the thread pool once the fence signals; one wait at a time per fence is pooled, a second allocates.</summary>
        public ValueTask WaitAsync(CancellationToken cancellationToken = default)
        {
            GpuWait now = Status;
            if (now == GpuWait.Signaled)
                return default;
            if (now == GpuWait.Lost)
                return ValueTask.FromException(VulkanException.DeviceLost("amd: the device was lost"));
            if (Interlocked.Exchange(ref _awaiting, 1) != 0)
                return new ValueTask(Task.Run(() => Finish(Wait(ulong.MaxValue)), cancellationToken));
            _waiter.Reset();
            _cancel = cancellationToken;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            return new ValueTask(this, _waiter.Version);
        }

        private static void Finish(GpuWait result)
        {
            if (result != GpuWait.Signaled)
                throw VulkanException.DeviceLost("amd: the device was lost");
        }

        void IThreadPoolWorkItem.Execute()
        {
            GpuWait result;
            do
            {
                result = Wait(50_000_000);
            }
            while (result == GpuWait.Timeout && !_cancel.IsCancellationRequested);
            if (result == GpuWait.Signaled)
                _waiter.SetResult(true);
            else if (_cancel.IsCancellationRequested)
                _waiter.SetException(new OperationCanceledException(_cancel));
            else
                _waiter.SetException(VulkanException.DeviceLost("amd: the device was lost"));
        }

        void IValueTaskSource.GetResult(short token)
        {
            try
            {
                _waiter.GetResult(token);
            }
            finally
            {
                Volatile.Write(ref _awaiting, 0);
            }
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _waiter.GetStatus(token);

        void IValueTaskSource.OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _waiter.OnCompleted(continuation, state, token, flags);
    }
}

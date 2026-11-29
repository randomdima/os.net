using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// One context ring's fences: the device completes a ring's submissions in submission order, so the ring is a
    /// timeline, and a fence is complete once the timeline has reached it. Waiters block or await; awaiting uses pooled
    /// waiters, so neither allocates once warm (GPU-Plan.md §4.5a). A failed submission fails the ring for good (Vulkan's
    /// device loss): every later wait throws it.
    /// </summary>
    /// <remarks>Only the driver's completion thread completes or fails fences; any thread waits.</remarks>
    public sealed class VirtioGpuFenceTimeline
    {
        /// <summary>A blocking wait gives up after this long even if the driver's own timeout never fires.</summary>
        private const int WaitBackstopMilliseconds = 2 * VirtioGpu.CommandTimeoutMilliseconds;

        private readonly object _lock = new object();
        private readonly List<Waiter> _waiting = new List<Waiter>();
        private readonly Stack<Waiter> _pool = new Stack<Waiter>();
        private readonly List<Waiter> _ready = new List<Waiter>();
        private long _submitted;
        private long _completed;
        private long _completions;
        private long _outOfOrder;
        private int _blocked;
        private Exception _failure;

        public VirtioGpuFenceTimeline(int ring) => Ring = ring;

        public int Ring { get; }

        /// <summary>The newest fence submitted on the ring.</summary>
        public long LastSubmitted => Interlocked.Read(ref _submitted);

        /// <summary>The newest fence the device completed; every earlier one on the ring is complete too.</summary>
        public long CompletedFence => Interlocked.Read(ref _completed);

        public long Completions => Interlocked.Read(ref _completions);

        /// <summary>Completions that arrived after a newer fence's: the device broke the ring's order (should stay 0).</summary>
        public long OutOfOrder => Interlocked.Read(ref _outOfOrder);

        /// <summary>The failure that ended the ring, if one did.</summary>
        public Exception Failure => Volatile.Read(ref _failure);

        public bool IsComplete(long fence) => Interlocked.Read(ref _completed) >= fence;

        internal void Submitted(long fence)
        {
            lock (_lock)
                _submitted = Math.Max(_submitted, fence);
        }

        internal void Complete(long fence) => Signal(fence, null);

        internal void Fail(long fence, Exception failure) => Signal(fence, failure);

        private void Signal(long fence, Exception failure)
        {
            lock (_ready)                       // the completion thread, or a failed send or reset on another
            {
                SignalLocked(fence, failure);
            }
        }

        private void SignalLocked(long fence, Exception failure)
        {
            lock (_lock)
            {
                if (fence < _completed)
                    _outOfOrder++;
                else
                    _completed = fence;
                _completions++;
                if (failure != null && _failure == null)
                    _failure = failure;
                for (int i = _waiting.Count - 1; i >= 0; i--)
                {
                    Waiter waiter = _waiting[i];
                    if (waiter.Fence <= _completed || _failure != null)
                    {
                        _waiting.RemoveAt(i);
                        _ready.Add(waiter);
                    }
                }
                if (_blocked > 0)
                    Monitor.PulseAll(_lock);
            }
            foreach (Waiter waiter in _ready)
                waiter.Signal(Volatile.Read(ref _failure));
            _ready.Clear();
        }

        /// <summary>Blocks until <paramref name="fence"/> completes.</summary>
        /// <exception cref="VirtioGpuException">The ring failed (an error response, a timeout, the device reset).</exception>
        public void Wait(long fence)
        {
            if (!Wait(fence, WaitBackstopMilliseconds))
                throw new TimeoutException("virtio-gpu: fence " + fence + " on ring " + Ring + " did not complete");
        }

        /// <summary>
        /// Blocks until <paramref name="fence"/> completes or <paramref name="timeoutMilliseconds"/> pass (-1: no limit);
        /// false on timeout. Allocates nothing.
        /// </summary>
        /// <exception cref="VirtioGpuException">The ring failed (an error response, a timeout, the device reset).</exception>
        public bool Wait(long fence, int timeoutMilliseconds)
        {
            lock (_lock)
            {
                _blocked++;
                try
                {
                    long deadline = timeoutMilliseconds < 0 ? long.MaxValue : Environment.TickCount64 + timeoutMilliseconds;
                    while (_completed < fence && _failure == null)
                    {
                        long remaining = deadline - Environment.TickCount64;
                        if (remaining <= 0 || !Monitor.Wait(_lock, (int)Math.Min(remaining, int.MaxValue)))
                        {
                            if (_completed >= fence || _failure != null)
                                break;
                            return false;
                        }
                    }
                }
                finally
                {
                    _blocked--;
                }
                if (_failure != null)
                    throw _failure;
                return true;
            }
        }

        /// <summary>Completes when <paramref name="fence"/> does; its continuation runs on the thread pool, not the driver's thread.</summary>
        public ValueTask WaitAsync(long fence, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled(cancellationToken);
            Waiter waiter;
            lock (_lock)
            {
                if (_failure != null)
                    return ValueTask.FromException(_failure);
                if (_completed >= fence)
                    return default;
                waiter = _pool.Count > 0 ? _pool.Pop() : new Waiter(this);
                waiter.Fence = fence;
                _waiting.Add(waiter);
            }
            short token = waiter.Version;
            if (cancellationToken.CanBeCanceled)
                waiter.Cancellation = cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), waiter);
            return new ValueTask(waiter, token);
        }

        private void Cancel(Waiter waiter, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                if (!_waiting.Remove(waiter))
                    return;                     // signalled meanwhile
            }
            waiter.Signal(new OperationCanceledException(cancellationToken));
        }

        private void Return(Waiter waiter)
        {
            lock (_lock)
                _pool.Push(waiter);
        }

        /// <summary>One pending await, reused: its core is reset when its result is taken.</summary>
        private sealed class Waiter(VirtioGpuFenceTimeline timeline) : IValueTaskSource
        {
            private ManualResetValueTaskSourceCore<bool> _core = new ManualResetValueTaskSourceCore<bool> { RunContinuationsAsynchronously = true };
            public long Fence;
            public CancellationTokenRegistration Cancellation;

            public short Version => _core.Version;

            public void Signal(Exception failure)
            {
                if (failure == null)
                    _core.SetResult(true);
                else
                    _core.SetException(failure);
            }

            public void Cancel(CancellationToken cancellationToken) => timeline.Cancel(this, cancellationToken);

            public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

            public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
                => _core.OnCompleted(continuation, state, token, flags);

            public void GetResult(short token)
            {
                try
                {
                    _core.GetResult(token);
                }
                finally
                {
                    Cancellation.Dispose();
                    Cancellation = default;
                    _core.Reset();
                    timeline.Return(this);
                }
            }
        }
    }
}

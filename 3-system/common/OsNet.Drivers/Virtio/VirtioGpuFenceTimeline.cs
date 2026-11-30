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
        private readonly List<BlockedWaiter> _blockedWaiting = new List<BlockedWaiter>();
        private readonly Stack<BlockedWaiter> _blockedPool = new Stack<BlockedWaiter>();
        private readonly List<BlockedWaiter> _blockedReady = new List<BlockedWaiter>();
        private long _submitted;
        private long _completed;
        private long _completions;
        private long _outOfOrder;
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

        /// <summary>Awaits and blocked waits pending now.</summary>
        public int Waiting
        {
            get
            {
                lock (_lock)
                    return _waiting.Count + _blockedWaiting.Count;
            }
        }

        /// <summary>The fences waited for now, awaited then blocked; empty when none waits (Tech-Debt S44, S48).</summary>
        public string DescribeWaiters()
        {
            lock (_lock)
            {
                var text = new System.Text.StringBuilder();
                foreach (Waiter waiter in _waiting)
                    text.Append(text.Length == 0 ? "" : " ").Append(waiter.Fence);
                foreach (BlockedWaiter waiter in _blockedWaiting)
                    text.Append(text.Length == 0 ? "" : " ").Append(waiter.Fence).Append(" (blocked)");
                return text.ToString();
            }
        }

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
                for (int i = _blockedWaiting.Count - 1; i >= 0; i--)
                {
                    BlockedWaiter waiter = _blockedWaiting[i];
                    if (waiter.Fence <= _completed || _failure != null)
                    {
                        _blockedWaiting.RemoveAt(i);
                        waiter.Signalled = true;
                        _blockedReady.Add(waiter);
                    }
                }
            }
            // After the lock: a woken waiter does not find it held (Tech-Debt T21).
            foreach (BlockedWaiter waiter in _blockedReady)
                waiter.Event.Set();
            _blockedReady.Clear();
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
        /// false on timeout. Allocates nothing once warm.
        /// </summary>
        /// <remarks>
        /// On an event of its own, pooled, which the completion thread sets after leaving the timeline's lock: a monitor's
        /// waiter woken under the lock re-entered it while the completion thread still held it, and the lock's first
        /// contended wait made its wait event inside allocation-free measurements (Tech-Debt T21).
        /// </remarks>
        /// <exception cref="VirtioGpuException">The ring failed (an error response, a timeout, the device reset).</exception>
        public bool Wait(long fence, int timeoutMilliseconds)
        {
            BlockedWaiter waiter;
            lock (_lock)
            {
                if (_failure != null)
                    throw _failure;
                if (_completed >= fence)
                    return true;
                waiter = _blockedPool.Count > 0 ? _blockedPool.Pop() : new BlockedWaiter();
                waiter.Fence = fence;
                waiter.Signalled = false;
                _blockedWaiting.Add(waiter);
            }
            bool signalled = waiter.Event.WaitOne(timeoutMilliseconds);
            lock (_lock)
            {
                if (!waiter.Signalled)
                    _blockedWaiting.Remove(waiter);
                if (signalled || !waiter.Signalled)
                    _blockedPool.Push(waiter);          // signalled as the timeout ran out, its event may yet be set: not reused
                if (_failure != null)
                    throw _failure;
                return _completed >= fence;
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

        /// <summary>One blocked wait, reused: its event is set once its fence completes or the ring fails.</summary>
        private sealed class BlockedWaiter
        {
            public readonly AutoResetEvent Event = new AutoResetEvent(false);
            public long Fence;
            public bool Signalled;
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

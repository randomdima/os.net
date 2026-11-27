namespace OsNet.Kernel.Threading
{
    /// <summary>Kernel event: threads block until it is set. Auto-reset events release one waiter per <see cref="Set"/>.</summary>
    /// <remarks>
    /// A heap object; the managed heap never moves objects, so the embedded lock and wait queue keep their addresses.
    /// <see cref="Set"/> is safe in interrupt handlers.
    /// </remarks>
    internal sealed unsafe class KernelEvent
    {
        private readonly bool _autoReset;
        private readonly WaitKind _kind;
        private SpinLock _lock;
        private bool _signaled;
        private WaitQueue _waiters;

        /// <param name="kind">What waiting for the event means: an I/O wait for device and input events.</param>
        public KernelEvent(bool autoReset, bool initiallySignaled = false, WaitKind kind = WaitKind.UserBlock)
        {
            _autoReset = autoReset;
            _signaled = initiallySignaled;
            _kind = kind;
        }

        public void Wait()
        {
            fixed (SpinLock* guard = &_lock)
            fixed (WaitQueue* waiters = &_waiters)
            {
                ulong flags = guard->Acquire();
                while (!_signaled)
                    Scheduler.Block(waiters, guard, _kind);
                if (_autoReset)
                    _signaled = false;
                guard->Release(flags);
            }
        }

        /// <summary>Waits up to <paramref name="milliseconds"/>; true if the event was set.</summary>
        public bool Wait(ulong milliseconds)
        {
            fixed (SpinLock* guard = &_lock)
            fixed (WaitQueue* waiters = &_waiters)
            {
                ulong flags = guard->Acquire();
                if (!_signaled)
                    Scheduler.BlockWithTimeout(waiters, guard, milliseconds, _kind);
                bool signaled = _signaled;
                if (signaled && _autoReset)
                    _signaled = false;
                guard->Release(flags);
                return signaled;
            }
        }

        public void Set()
        {
            fixed (SpinLock* guard = &_lock)
            fixed (WaitQueue* waiters = &_waiters)
            {
                ulong flags = guard->Acquire();
                _signaled = true;
                if (_autoReset)
                    Scheduler.WakeOne(waiters);
                else
                    Scheduler.WakeAll(waiters);
                guard->Release(flags);
            }
        }

        public void Reset()
        {
            fixed (SpinLock* guard = &_lock)
            {
                ulong flags = guard->Acquire();
                _signaled = false;
                guard->Release(flags);
            }
        }
    }
}

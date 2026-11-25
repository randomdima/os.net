namespace OsNet.Kernel.Threading
{
    /// <summary>Kernel event: threads block until it is set. Auto-reset events release one waiter per <see cref="Set"/>.</summary>
    /// <remarks>A heap object; the managed heap never moves objects, so the embedded wait queue's address is stable.</remarks>
    internal sealed unsafe class KernelEvent
    {
        private readonly bool _autoReset;
        private bool _signaled;
        private WaitQueue _waiters;

        public KernelEvent(bool autoReset, bool initiallySignaled = false)
        {
            _autoReset = autoReset;
            _signaled = initiallySignaled;
        }

        public void Wait()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            fixed (WaitQueue* waiters = &_waiters)
            {
                while (!_signaled)
                    Scheduler.Block(waiters);
            }
            if (_autoReset)
                _signaled = false;
            guard.Exit();
        }

        public void Set()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            fixed (WaitQueue* waiters = &_waiters)
            {
                if (_autoReset)
                {
                    _signaled = true;
                    Scheduler.WakeOne(waiters);
                }
                else
                {
                    _signaled = true;
                    Scheduler.WakeAll(waiters);
                }
            }
            guard.Exit();
        }

        public void Reset()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            _signaled = false;
            guard.Exit();
        }
    }
}

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// A counter threads wait to see move: a broadcast for conditions kept outside it. Read <see cref="Value"/>, check
    /// the condition, then <see cref="WaitPast"/> the value read; an <see cref="Advance"/> after the read is never missed.
    /// </summary>
    /// <remarks>A heap object, as <see cref="KernelEvent"/>; <see cref="Advance"/> is safe in interrupt handlers.</remarks>
    internal sealed unsafe class KernelSequence
    {
        private SpinLock _lock;
        private WaitQueue _waiters;
        private ulong _value;

        public ulong Value => System.Threading.Volatile.Read(ref _value);

        /// <summary>Moves the counter on and wakes every waiter.</summary>
        public void Advance()
        {
            fixed (SpinLock* guard = &_lock)
            fixed (WaitQueue* waiters = &_waiters)
            {
                ulong flags = guard->Acquire();
                _value++;
                Scheduler.WakeAll(waiters);
                guard->Release(flags);
            }
        }

        /// <summary>Waits until the counter is past <paramref name="seen"/>, for up to <paramref name="milliseconds"/>; true if it is.</summary>
        public bool WaitPast(ulong seen, ulong milliseconds, WaitKind kind = WaitKind.UserBlock)
        {
            fixed (SpinLock* guard = &_lock)
            fixed (WaitQueue* waiters = &_waiters)
            {
                ulong flags = guard->Acquire();
                if (_value == seen)
                    Scheduler.BlockWithTimeout(waiters, guard, milliseconds, kind);
                bool moved = _value != seen;
                guard->Release(flags);
                return moved;
            }
        }
    }
}

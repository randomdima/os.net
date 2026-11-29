using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Drivers.Hardware
{
    /// <summary>
    /// An interrupt source as an ordinary .NET wait (OS-Plan.md §3.5, D13). The nucleus only counts and signals in
    /// interrupt context; here a thread blocks for it (<see cref="Wait"/>), or a task awaits it (<see cref="WaitAsync"/>).
    /// </summary>
    /// <remarks>
    /// Use one style per line. Blocking suits a driver's completion thread, which has nothing else to do. Awaiting
    /// suits many lines that wait at once: one dispatcher thread serves every awaited line.
    /// </remarks>
    public sealed class InterruptLine : IDisposable
    {
        private nint _handle;
        private readonly Lock _lock = new Lock();
        private readonly List<TaskCompletionSource<int>> _waiters = new List<TaskCompletionSource<int>>();
        private bool _registered;
        private int _stashed;

        internal InterruptLine(nint handle) => _handle = handle;

        /// <summary>A line no device drives, which <see cref="Raise"/> fires through the real vector path: for tests.</summary>
        public static InterruptLine Software()
        {
            nint handle = Nucleus.InterruptSoftware();
            return handle == 0 ? null : new InterruptLine(handle);
        }

        internal nint Handle => _handle;

        /// <summary>Interrupts delivered on the line so far.</summary>
        public long Delivered => Nucleus.InterruptDelivered(_handle);

        /// <summary>Blocks until interrupts arrive.</summary>
        /// <param name="timeoutMilliseconds">-1: no limit.</param>
        /// <returns>How many arrived since the last wait (consumed); 0 on timeout; -1 once the line is closed.</returns>
        public int Wait(int timeoutMilliseconds = Timeout.Infinite) => Nucleus.InterruptWait(_handle, timeoutMilliseconds);

        /// <summary>Completes when interrupts arrive, without holding a thread.</summary>
        /// <returns>How many arrived since the last wait (consumed).</returns>
        /// <exception cref="IOException">The line was closed.</exception>
        public ValueTask<int> WaitAsync(CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<int> waiter;
            lock (_lock)
            {
                int arrived = _stashed + Math.Max(Nucleus.InterruptTake(_handle), 0);
                _stashed = 0;
                if (arrived != 0)
                    return ValueTask.FromResult(arrived);
                if (_handle == 0)
                    return ValueTask.FromException<int>(new IOException("the interrupt line is closed"));
                waiter = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add(waiter);
                if (!_registered)
                {
                    _registered = true;
                    InterruptDispatcher.Add(this);
                }
            }
            if (cancellationToken.CanBeCanceled)
            {
                cancellationToken.Register(() =>
                {
                    lock (_lock)
                        _waiters.Remove(waiter);
                    waiter.TrySetCanceled(cancellationToken);
                });
            }
            return new ValueTask<int>(waiter.Task);
        }

        /// <summary>The dispatcher's turn: takes what arrived and completes the waiters, or keeps it for the next wait.</summary>
        internal void Dispatch()
        {
            TaskCompletionSource<int>[] waiters;
            int arrived;
            lock (_lock)
            {
                arrived = Nucleus.InterruptTake(_handle);
                if (arrived == 0 || (arrived > 0 && _waiters.Count == 0))
                {
                    _stashed += Math.Max(arrived, 0);
                    return;
                }
                waiters = _waiters.ToArray();
                _waiters.Clear();
            }
            foreach (TaskCompletionSource<int> waiter in waiters)
            {
                if (arrived > 0)
                    waiter.TrySetResult(arrived);
                else
                    waiter.TrySetException(new IOException("the interrupt line is closed"));
            }
        }

        /// <summary>Fires a <see cref="Software"/> line.</summary>
        public void Raise() => Nucleus.InterruptRaise(_handle);

        /// <summary>Frees the vector; waits in progress end (-1, or <see cref="IOException"/>). The device must already be quiet.</summary>
        public void Dispose()
        {
            nint handle;
            lock (_lock)
            {
                handle = _handle;
                _handle = 0;
            }
            if (handle == 0)
                return;
            Nucleus.InterruptClose(handle);
            TaskCompletionSource<int>[] waiters;
            lock (_lock)
            {
                waiters = _waiters.ToArray();
                _waiters.Clear();
            }
            foreach (TaskCompletionSource<int> waiter in waiters)
                waiter.TrySetException(new IOException("the interrupt line is closed"));
            InterruptDispatcher.Remove(this);
        }
    }

    /// <summary>
    /// One thread for every awaited line: it blocks on the nucleus's interrupt group, and when any member line fires,
    /// completes that line's awaiters (on the thread pool).
    /// </summary>
    internal static class InterruptDispatcher
    {
        private static readonly Lock s_lock = new Lock();
        private static readonly List<InterruptLine> s_lines = new List<InterruptLine>();
        private static nint s_group;

        public static void Add(InterruptLine line)
        {
            lock (s_lock)
            {
                if (s_group == 0)
                {
                    s_group = Nucleus.InterruptGroup();
                    new Thread(Run) { IsBackground = true, Name = "interrupt dispatcher" }.Start();
                }
                s_lines.Add(line);
                Nucleus.InterruptGroupAdd(s_group, line.Handle);
            }
            Nucleus.InterruptGroupWake(s_group);           // an interrupt may have arrived before the line joined
        }

        public static void Remove(InterruptLine line)
        {
            lock (s_lock)
                s_lines.Remove(line);
        }

        private static void Run()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            while (true)
            {
                Nucleus.InterruptGroupWait(s_group, Timeout.Infinite);
                InterruptLine[] lines;
                lock (s_lock)
                    lines = s_lines.ToArray();
                foreach (InterruptLine line in lines)
                    line.Dispatch();
            }
        }
    }
}

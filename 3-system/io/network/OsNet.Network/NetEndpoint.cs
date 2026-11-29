using System;
using System.Threading;

namespace OsNet.Network
{
    /// <summary>Told when an endpoint's readiness may have changed (a socket's event ports, poll).</summary>
    public interface IEndpointObserver
    {
        /// <summary>Called without the network stack's lock held; must not block.</summary>
        void OnChanged(NetEndpoint endpoint);
    }

    /// <summary>
    /// A UDP endpoint, TCP connection or TCP listener: something callers wait on. The stack signals it after any change
    /// to its state (data, space, connection, error, close), once per operation and outside its lock; waiters sleep
    /// until then, with no polling (OS-Plan.md §3.6).
    /// </summary>
    public abstract class NetEndpoint
    {
        // A plain monitor, not a Lock: waiters use Monitor.Wait on it.
        private readonly object _gate = new object();
        private int _version;

        /// <summary>Queued for signalling by the current operation (under the stack's lock).</summary>
        internal bool SignalPending;

        /// <summary>Changes with every signal: read it before checking a condition, then wait for it to move.</summary>
        public int Version => Volatile.Read(ref _version);

        /// <summary>Counters for edge-triggered readiness: data, end of stream or error; and space, connection or error.</summary>
        public int ReadEvents { get; internal set; }
        public int WriteEvents { get; internal set; }

        public IEndpointObserver Observer { get; set; }

        /// <summary>Waits until <see cref="Version"/> differs from <paramref name="seen"/>.</summary>
        /// <param name="timeoutMilliseconds">-1: no limit.</param>
        /// <returns>False on timeout.</returns>
        public bool WaitForChange(int seen, int timeoutMilliseconds = Timeout.Infinite)
        {
            long deadline = timeoutMilliseconds < 0 ? long.MaxValue : Environment.TickCount64 + timeoutMilliseconds;
            lock (_gate)
            {
                while (_version == seen)
                {
                    long remaining = deadline == long.MaxValue ? Timeout.Infinite : deadline - Environment.TickCount64;
                    if (remaining <= 0 && deadline != long.MaxValue)
                        return false;
                    Monitor.Wait(_gate, (int)Math.Min(remaining, int.MaxValue));
                }
                return true;
            }
        }

        /// <summary>Wakes the waiters and the observer, as a change does (the stack calls it after each one).</summary>
        public void Wake()
        {
            lock (_gate)
            {
                _version++;
                Monitor.PulseAll(_gate);
            }
            Observer?.OnChanged(this);
        }
    }
}

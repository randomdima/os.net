using System.Collections.Generic;

namespace OsNet.Host
{
    /// <summary>Whether a failed component may restart again: not once <c>maxFailures</c> failures fall within the window.</summary>
    public sealed class RestartPolicy(int maxFailures, long windowMilliseconds)
    {
        private readonly Queue<long> _failures = new Queue<long>();

        /// <returns>False when this failure makes <c>maxFailures</c> within the window: give up.</returns>
        public bool RecordFailure(long nowMilliseconds)
        {
            _failures.Enqueue(nowMilliseconds);
            while (nowMilliseconds - _failures.Peek() >= windowMilliseconds)
                _failures.Dequeue();
            return _failures.Count < maxFailures;
        }
    }
}

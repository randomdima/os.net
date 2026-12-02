namespace OsNet.Host
{
    /// <summary>
    /// What the network's supervision does about a silence (Remote-Diagnostics-Plan.md A7): pure, from the times it is
    /// given, so the unit tests drive it.
    /// </summary>
    /// <remarks>
    /// A silence starts at the supervision's start or the network's last proof of reachability, whichever is later. The
    /// interface is reset once the silence reaches <c>interfaceResetMilliseconds</c>, and again each time as much passes
    /// after a reset; the machine, once it reaches <c>unreachableMilliseconds</c> (0: never). A boot with an address but no
    /// gateway has nothing to probe, so its silence proves nothing and is not judged.
    /// </remarks>
    public sealed class ReachabilityWatch(long startMilliseconds, long interfaceResetMilliseconds, long unreachableMilliseconds)
    {
        public enum Action
        {
            None,
            ResetInterface,
            ResetMachine,
        }

        private long _lastReset = long.MinValue;

        /// <summary>How long the current silence has lasted at the last <see cref="Decide"/>.</summary>
        public long SilentMilliseconds { get; private set; }

        /// <param name="reachableAt">The last proof of reachability, on the same clock; negative for none yet.</param>
        /// <param name="judged">False when there is nothing to probe (an address without a gateway).</param>
        public Action Decide(long nowMilliseconds, long reachableAt, bool judged)
        {
            long since = reachableAt > startMilliseconds ? reachableAt : startMilliseconds;
            SilentMilliseconds = nowMilliseconds - since;
            if (!judged)
                return Action.None;
            if (unreachableMilliseconds > 0 && SilentMilliseconds >= unreachableMilliseconds)
                return Action.ResetMachine;
            long resetDue = (_lastReset > since ? _lastReset : since) + interfaceResetMilliseconds;
            if (interfaceResetMilliseconds <= 0 || nowMilliseconds < resetDue)
                return Action.None;
            _lastReset = nowMilliseconds;
            return Action.ResetInterface;
        }
    }
}

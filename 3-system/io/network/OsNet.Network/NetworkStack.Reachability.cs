using System.Threading;
using OsNet.Devices;

namespace OsNet.Network
{
    /// <summary>
    /// Whether the network still reaches this machine (Remote-Diagnostics-Plan.md A7): the stack keeps when it last had
    /// proof, probes the gateway for it, and resets its interface; the host's supervision decides when.
    /// </summary>
    /// <remarks>
    /// Proof is the gateway's ARP reply to this machine (its answer to <see cref="ProbeGateway"/>): it crosses the wire both
    /// ways. Nothing that only arrives is proof: a datagram to this address comes from a peer that may hold the address in an
    /// old ARP cache, and keeps coming while this machine's sending is broken (the device's first A7 run, where a boot no
    /// one could reach was taken for reachable). A quiet LAN with no clients still answers the probes, through its gateway.
    /// </remarks>
    public sealed partial class NetworkStack
    {
        private long _reachableAt = -1;
        private long _probesSent, _interfaceResets, _stalledFrames;
        /// <summary>Test switch: from this time (stack milliseconds) every frame from the wire is dropped.</summary>
        private long _stallReceiveAt = long.MaxValue;
        private bool _stallSurvivesReset;

        /// <summary>The stack's clock, in milliseconds: what <see cref="ReachableAt"/> is measured on.</summary>
        public long NowMilliseconds => Now;

        /// <summary>When the network last proved this machine reachable (stack milliseconds); -1 never.</summary>
        public long ReachableAt => Volatile.Read(ref _reachableAt);

        public long ProbesSent => Volatile.Read(ref _probesSent);

        public long InterfaceResets => Volatile.Read(ref _interfaceResets);

        /// <summary>Frames the test switch dropped (<see cref="StallReceive"/>).</summary>
        public long StalledFrames => Volatile.Read(ref _stalledFrames);

        /// <summary>Asks who has the gateway's address; its answer is proof (<see cref="ReachableAt"/>).</summary>
        /// <returns>False with no interface, address or gateway: nothing to probe.</returns>
        public bool ProbeGateway()
        {
            Enter();
            try
            {
                if (_interface == null || Address == 0 || Gateway == 0)
                    return false;
                _probesSent++;
                SendArp(operation: 1, BroadcastMac, new byte[6], Gateway);
                return true;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Resets the interface's hardware where it can (<see cref="INetworkReset"/>); ends a test stall unless it survives resets.</summary>
        /// <returns>False when the interface has no reset: only the test stall, if any, was ended.</returns>
        public bool ResetInterface()
        {
            INetworkInterface device;
            Enter();
            try
            {
                device = _interface;
                _interfaceResets++;
                if (!_stallSurvivesReset)
                    Volatile.Write(ref _stallReceiveAt, long.MaxValue);
            }
            finally
            {
                Leave();
            }
            if (device is not INetworkReset reset)
                return false;
            reset.RequestReset();
            return true;
        }

        /// <summary>
        /// Test switch (<c>Network.Test.StallReceive</c>): from <paramref name="atMilliseconds"/> on, every frame from the wire
        /// is dropped, as by a receive path that stalled, until <see cref="ResetInterface"/>, or for good when
        /// <paramref name="survivesReset"/>.
        /// </summary>
        public void StallReceive(long atMilliseconds, bool survivesReset)
        {
            _stallSurvivesReset = survivesReset;
            Volatile.Write(ref _stallReceiveAt, atMilliseconds);
        }

        /// <summary>The test stall drops this frame.</summary>
        private bool ReceiveStalled()
        {
            if (Now < Volatile.Read(ref _stallReceiveAt))
                return false;
            Interlocked.Increment(ref _stalledFrames);
            return true;
        }

        /// <summary>Under the lock, as the gateway's ARP reply to this machine is handled.</summary>
        private void GatewayAnswered() => Volatile.Write(ref _reachableAt, Now);
    }
}

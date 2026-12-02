using System;
using System.Collections.Generic;

namespace OsNet.Devices
{
    /// <summary>An Ethernet interface: frames out, and frames in through the receiver it is started with.</summary>
    public interface INetworkInterface
    {
        /// <summary>The station address (6 bytes).</summary>
        ReadOnlySpan<byte> MacAddress { get; }

        /// <summary>The largest IP datagram a frame carries (1500 for Ethernet).</summary>
        int Mtu { get; }

        /// <summary>Starts delivering received frames to <paramref name="receiver"/>; null stops delivery.</summary>
        /// <remarks>Frames arrive on one thread of the interface's, in order.</remarks>
        void Start(IFrameReceiver receiver);

        /// <summary>Queues one frame (without FCS) for transmission. It is copied before this returns.</summary>
        /// <returns>False if the interface dropped it: its transmit ring is full or it is stopped.</returns>
        /// <remarks>Never blocks, so it may be called under the network stack's lock.</remarks>
        bool Send(ReadOnlySpan<byte> frame);
    }

    /// <summary>An interface with a physical link that can be down (no cable, negotiation not done); one without this is always up.</summary>
    public interface INetworkLink
    {
        bool LinkUp { get; }
    }

    /// <summary>An interface whose hardware can be started again, for a receive path or link that stalled (Remote-Diagnostics-Plan.md A7).</summary>
    public interface INetworkReset
    {
        /// <summary>
        /// Asks for the controller to be reset and brought up again (rings refilled, the link negotiated anew); returns at
        /// once, the reset following on the interface's own thread. Frames in flight are lost; the address is kept.
        /// </summary>
        void RequestReset();
    }

    /// <summary>An interface that counts what it did and what its hardware saw (the shell's <c>net</c>).</summary>
    public interface INetworkCounters
    {
        /// <summary>Named counters since the driver started; may ask the device for its own, so not for a hot path.</summary>
        IReadOnlyList<KeyValuePair<string, long>> ReadCounters();
    }

    /// <summary>What an <see cref="INetworkInterface"/> hands received frames to.</summary>
    public interface IFrameReceiver
    {
        /// <summary>One received frame, valid only during the call.</summary>
        void Receive(ReadOnlySpan<byte> frame);

        /// <summary>The interface has no further frames for now: work held back over a batch (acknowledgments) may go out.</summary>
        void Flush();
    }
}

namespace OsNet.Network
{
    /// <summary>TCP's counters over all connections since boot (the shell's <c>net</c>); written under the stack's lock.</summary>
    public sealed class TcpCounters
    {
        /// <summary>Segments that carried data.</summary>
        public long DataSegmentsIn { get; internal set; }
        /// <summary>Data segments that started beyond the next expected byte: a segment before them was lost or reordered.</summary>
        public long OutOfOrderIn { get; internal set; }
        /// <summary>Data segments wholly received before: the peer retransmitted what had arrived.</summary>
        public long DuplicateIn { get; internal set; }
        /// <summary>Data bytes in order that did not fit the receive buffer, beyond the advertised window.</summary>
        public long BeyondWindowBytesIn { get; internal set; }
        public long ChecksumErrors { get; internal set; }
        /// <summary>
        /// Data segments that came <see cref="PauseMilliseconds"/> or more after the connection's previous one although the
        /// window we last advertised was open: the sender waited (a retransmission timeout, or nothing to send), not us.
        /// </summary>
        public long PausesIn { get; internal set; }
        public long PausedMilliseconds { get; internal set; }
        public const int PauseMilliseconds = 100;
        /// <summary>Segments advertising less than a segment of window: the reader had not kept up.</summary>
        public long ClosedWindowsOut { get; internal set; }
        /// <summary>Segments with nothing but an acknowledgment (and window).</summary>
        public long AcksOut { get; internal set; }
        public long TimeoutRetransmits { get; internal set; }
        public long FastRetransmits { get; internal set; }
    }
}

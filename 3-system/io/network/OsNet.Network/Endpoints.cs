using System.Collections.Generic;

namespace OsNet.Network
{
    /// <summary>A bound UDP port: received datagrams queue here until read. State changes under the stack's lock.</summary>
    public sealed class UdpEndpoint : NetEndpoint
    {
        internal const int MaxQueued = 64;

        internal readonly Queue<(uint Address, ushort Port, byte[] Data)> Received = new Queue<(uint, ushort, byte[])>();

        internal UdpEndpoint(uint address, ushort port)
        {
            LocalAddress = address;
            Port = port;
        }

        /// <summary>The address it is bound to; <see cref="IPv4.Any"/> for every local address.</summary>
        public uint LocalAddress { get; }
        public ushort Port { get; }
        public bool IsClosed { get; internal set; }
        public bool IsReadable => Received.Count != 0 || IsClosed;
    }

    public enum TcpState { Closed, SynSent, SynReceived, Established, FinWait1, FinWait2, CloseWait, Closing, LastAck, TimeWait }

    /// <summary>One TCP connection (RFC 9293). Fields change only under the stack's lock.</summary>
    public sealed class TcpConnection : NetEndpoint
    {
        internal const int SendBufferBytes = 256 * 1024;
        /// <summary>The receive window's ceiling: no window scaling.</summary>
        internal const int ReceiveBufferBytes = 65535;

        internal TcpConnection(uint localAddress, ushort localPort, uint remoteAddress, ushort remotePort)
        {
            LocalAddress = localAddress;
            LocalPort = localPort;
            RemoteAddress = remoteAddress;
            RemotePort = remotePort;
        }

        public uint LocalAddress { get; }
        public ushort LocalPort { get; }
        public uint RemoteAddress { get; }
        public ushort RemotePort { get; }
        public TcpState State { get; internal set; }

        /// <summary>The errno that ended the connection, or 0.</summary>
        public int Error { get; internal set; }

        internal (uint, ushort, uint, ushort) Key => (LocalAddress, LocalPort, RemoteAddress, RemotePort);

        internal uint SendUnacknowledged;
        internal uint SendNext;
        internal uint ReceiveNext;
        internal uint PeerWindow;
        internal int SendMss;
        /// <summary>Bytes from <see cref="SendUnacknowledged"/> on: sent but unacknowledged, then not yet sent.</summary>
        internal readonly ByteRing SendBuffer = new ByteRing(SendBufferBytes);
        internal readonly ByteRing Received = new ByteRing(ReceiveBufferBytes);
        /// <summary>Our FIN follows the send buffer.</summary>
        internal bool FinQueued;
        /// <summary>The peer's FIN arrived: it sends no more.</summary>
        public bool FinReceived { get; internal set; }
        /// <summary>The application closed it: nobody reads, and FIN-WAIT-2 times out.</summary>
        internal bool Orphaned;
        /// <summary>An acknowledgment is owed; it goes out at the end of the operation unless a segment carried it.</summary>
        internal bool AckPending;
        /// <summary>The window last advertised, to tell when reading reopened it enough to say so.</summary>
        internal int AdvertisedWindow;
        internal long RetransmitDeadline = long.MaxValue;
        internal long RetransmitInterval = NetworkStack.InitialRetransmitMilliseconds;
        internal int Retransmits;
        internal int DuplicateAcks;
        /// <summary>When the last data segment arrived (stack milliseconds), 0 before the first.</summary>
        internal long LastDataAt;
        /// <summary>When TIME-WAIT, or an orphan's FIN-WAIT-2, ends.</summary>
        internal long StateDeadline = long.MaxValue;
        /// <summary>The listener that took this connection's SYN, until accepted.</summary>
        internal TcpListener Listener;

        internal int SendInFlight => (int)(SendNext - SendUnacknowledged);

        public bool IsReadable => Received.Count != 0 || FinReceived || Error != 0 || State == TcpState.Closed;

        public bool IsWritable => Error != 0 || State is TcpState.Established or TcpState.CloseWait && !FinQueued && SendBuffer.Free != 0;

        /// <summary>Bytes received and not yet read.</summary>
        public int Available => Received.Count;

        /// <summary>No more data will arrive: the peer's FIN, a reset, or a timeout.</summary>
        public bool IsAtEnd => FinReceived || State == TcpState.Closed;
    }

    /// <summary>A listening port: connections complete the handshake here and wait to be accepted.</summary>
    public sealed class TcpListener : NetEndpoint
    {
        internal TcpListener(ushort port, int backlog)
        {
            LocalPort = port;
            Backlog = backlog;
        }

        public ushort LocalPort { get; }
        internal int Backlog;
        /// <summary>Handshakes in progress or complete, not yet accepted; at most <see cref="Backlog"/>.</summary>
        internal int Embryonic;
        internal readonly Queue<TcpConnection> Established = new Queue<TcpConnection>();
        public bool IsClosed { get; internal set; }
        public bool IsReadable => Established.Count != 0 || IsClosed;
    }
}

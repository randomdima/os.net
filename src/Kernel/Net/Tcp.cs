using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Net
{
    /// <summary>
    /// TCP (RFC 9293): active and passive open, in-order receive with immediate ACKs, segmentation by MSS within the
    /// peer's window, go-back-N retransmission on a timer with exponential back-off, orderly close (FIN) and reset.
    /// Out-of-order segments are dropped and re-acknowledged.
    /// </summary>
    /// <remarks>
    /// Segments are built under the TCP lock and sent after it is released: sending may resolve a hardware address,
    /// which polls the network and so re-enters <see cref="OnSegment"/>.
    /// </remarks>
    internal static class Tcp
    {
        public const byte Protocol = 6;
        public const int HeaderBytes = 20;

        private const byte FlagFin = 0x01;
        private const byte FlagSyn = 0x02;
        private const byte FlagRst = 0x04;
        private const byte FlagPsh = 0x08;
        private const byte FlagAck = 0x10;

        private const int Mss = 1460;
        private const ushort ReceiveWindow = 65535;
        private const ulong InitialRetransmitNanoseconds = 1_000_000_000;
        private const int MaxRetransmits = 6;
        private const int SendBufferLimit = 256 * 1024;
        private const ushort FirstEphemeralPort = 49152;

        // PAL error codes (Interop.Error).
        public const int ECONNREFUSED = 0x1000E;
        public const int ECONNRESET = 0x1000F;
        public const int ETIMEDOUT = 0x1004D;

        public enum TcpState { Closed, SynSent, SynReceived, Established, FinWait1, FinWait2, CloseWait, Closing, LastAck }

        /// <summary>One connection. Fields change only under the TCP lock.</summary>
        public sealed class Connection
        {
            public ushort LocalPort;
            public uint RemoteAddress;
            public ushort RemotePort;
            public TcpState State;
            public uint SendUnacknowledged;
            public uint SendNext;
            public uint PeerWindow = Mss;
            public uint ReceiveNext;
            /// <summary>Bytes from <see cref="SendUnacknowledged"/> on: sent but unacknowledged, then not yet sent.</summary>
            public readonly List<byte> SendBuffer = new List<byte>();
            public readonly Queue<byte> Received = new Queue<byte>();
            public bool FinQueued;              // our FIN follows the send buffer
            public bool FinReceived;
            /// <summary>The PAL error that ended the connection, or 0.</summary>
            public int Error;
            public ulong RetransmitDeadline;
            public ulong RetransmitInterval = InitialRetransmitNanoseconds;
            public int Retransmits;
            /// <summary>Change counters for edge-triggered readiness: data, EOF or error; connected, space, or error.</summary>
            public int ReadEvents;
            public int WriteEvents;
            /// <summary>The listener that accepted this connection's SYN, until <see cref="Accept"/> hands it out.</summary>
            public Listener Listener;

            public bool IsWritable => State is TcpState.Established or TcpState.CloseWait || Error != 0;
            public bool IsReadable => Received.Count != 0 || FinReceived || Error != 0;
            public int SendInFlight => (int)(SendNext - SendUnacknowledged);
        }

        /// <summary>A listening port: connections complete the handshake here and wait for <see cref="Accept"/>.</summary>
        public sealed class Listener
        {
            public ushort LocalPort;
            public int Backlog;
            /// <summary>Handshakes in progress or complete, not yet accepted; at most <see cref="Backlog"/>.</summary>
            public int Embryonic;
            public readonly Queue<Connection> Established = new Queue<Connection>();
            /// <summary>Change counter for edge-triggered readiness: a connection to accept.</summary>
            public int ReadEvents;

            public bool IsReadable => Established.Count != 0;
        }

        private readonly struct Segment
        {
            public Segment(uint destination, byte[] bytes)
            {
                Destination = destination;
                Bytes = bytes;
            }

            public uint Destination { get; }
            public byte[] Bytes { get; }
        }

        private static readonly List<Connection> s_connections = new List<Connection>();
        private static readonly List<Listener> s_listeners = new List<Listener>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        private static ushort s_nextPort = FirstEphemeralPort;

        /// <summary>Starts connecting; the result shows as the connection leaving <see cref="TcpState.SynSent"/>.</summary>
        public static Connection Connect(uint address, ushort port)
        {
            var segments = new List<Segment>();
            Connection connection;
            lock (s_lock)
            {
                connection = new Connection { RemoteAddress = address, RemotePort = port, LocalPort = AllocatePort() };
                uint initial = (uint)Tsc.NanosecondsSinceBoot ^ ((uint)port << 16);
                connection.SendUnacknowledged = initial;
                connection.SendNext = initial + 1;          // the SYN
                connection.State = TcpState.SynSent;
                connection.RetransmitDeadline = Tsc.NanosecondsSinceBoot + connection.RetransmitInterval;
                s_connections.Add(connection);
                segments.Add(SynSegment(connection));
            }
            Transmit(segments);
            return connection;
        }

        /// <summary>Listens on <paramref name="port"/> (0: an ephemeral port); null if the port is taken.</summary>
        public static Listener Listen(ushort port, int backlog)
        {
            lock (s_lock)
            {
                if (port == 0)
                    port = AllocatePort();
                else if (PortInUse(port))
                    return null;
                var listener = new Listener { LocalPort = port, Backlog = Math.Clamp(backlog, 1, 128) };
                s_listeners.Add(listener);
                return listener;
            }
        }

        /// <summary>The next fully established connection on <paramref name="listener"/>, or null.</summary>
        public static Connection Accept(Listener listener)
        {
            lock (s_lock)
            {
                if (!listener.Established.TryDequeue(out Connection connection))
                    return null;
                listener.Embryonic--;
                connection.Listener = null;
                return connection;
            }
        }

        /// <summary>Stops listening; connections not yet accepted are reset.</summary>
        public static void StopListening(Listener listener)
        {
            var segments = new List<Segment>();
            lock (s_lock)
            {
                s_listeners.Remove(listener);
                for (int i = s_connections.Count - 1; i >= 0; i--)
                {
                    Connection connection = s_connections[i];
                    if (connection.Listener != listener)
                        continue;
                    segments.Add(Build(connection, connection.SendNext, FlagRst | FlagAck, ReadOnlySpan<byte>.Empty));
                    Remove(connection, ECONNRESET);
                }
                listener.Established.Clear();
                listener.Embryonic = 0;
            }
            Transmit(segments);
        }

        /// <summary>Queues <paramref name="data"/>; returns how much was accepted (0 when the buffer is full), or -1 if the connection cannot send.</summary>
        public static int Send(Connection connection, ReadOnlySpan<byte> data)
        {
            var segments = new List<Segment>();
            int accepted;
            lock (s_lock)
            {
                if (connection.Error != 0 || connection.FinQueued || !(connection.State is TcpState.Established or TcpState.CloseWait))
                    return -1;
                accepted = Math.Min(data.Length, SendBufferLimit - connection.SendBuffer.Count);
                for (int i = 0; i < accepted; i++)
                    connection.SendBuffer.Add(data[i]);
                Pump(connection, segments);
            }
            Transmit(segments);
            return accepted;
        }

        /// <summary>Takes up to <c>destination.Length</c> received bytes; 0 if none are queued.</summary>
        public static int Receive(Connection connection, Span<byte> destination)
        {
            var segments = new List<Segment>();
            int count;
            lock (s_lock)
            {
                bool windowWasSmall = ReceiveWindow - connection.Received.Count < ReceiveWindow / 2;
                count = Math.Min(destination.Length, connection.Received.Count);
                for (int i = 0; i < count; i++)
                    destination[i] = connection.Received.Dequeue();
                // The peer may have stopped at a nearly closed window: tell it the window has reopened.
                if (count != 0 && windowWasSmall && connection.State != TcpState.Closed)
                    segments.Add(Build(connection, connection.SendNext, FlagAck, ReadOnlySpan<byte>.Empty));
            }
            Transmit(segments);
            return count;
        }

        /// <summary>Copies received bytes into <paramref name="destination"/> without taking them (MSG_PEEK).</summary>
        public static int Peek(Connection connection, Span<byte> destination)
        {
            lock (s_lock)
            {
                int count = 0;
                foreach (byte value in connection.Received)
                {
                    if (count == destination.Length)
                        break;
                    destination[count++] = value;
                }
                return count;
            }
        }

        public static int Available(Connection connection)
        {
            lock (s_lock)
                return connection.Received.Count;
        }

        /// <summary>Sends our FIN after any queued data (shutdown for sending, or close).</summary>
        public static void Close(Connection connection)
        {
            var segments = new List<Segment>();
            lock (s_lock)
            {
                if (connection.FinQueued || connection.State is TcpState.Closed or TcpState.SynSent or TcpState.SynReceived)
                {
                    if (connection.State is TcpState.SynSent or TcpState.SynReceived)
                        Remove(connection, 0);
                    return;
                }
                connection.FinQueued = true;
                Pump(connection, segments);
            }
            Transmit(segments);
        }

        /// <summary>From the network's receive path: one TCP segment from <paramref name="source"/> to <paramref name="destination"/>.</summary>
        public static void OnSegment(uint source, uint destination, ReadOnlySpan<byte> tcp)
        {
            ushort sourcePort = BinaryPrimitives.ReadUInt16BigEndian(tcp);
            ushort destinationPort = BinaryPrimitives.ReadUInt16BigEndian(tcp.Slice(2));
            uint sequence = BinaryPrimitives.ReadUInt32BigEndian(tcp.Slice(4));
            uint acknowledgment = BinaryPrimitives.ReadUInt32BigEndian(tcp.Slice(8));
            int dataOffset = (tcp[12] >> 4) * 4;
            byte flags = tcp[13];
            ushort window = BinaryPrimitives.ReadUInt16BigEndian(tcp.Slice(14));
            if (dataOffset < HeaderBytes || dataOffset > tcp.Length)
                return;
            ReadOnlySpan<byte> data = tcp.Slice(dataOffset);

            var segments = new List<Segment>();
            lock (s_lock)
            {
                Connection connection = Find(destinationPort, source, sourcePort);
                if (connection == null)
                {
                    Listener listener = FindListener(destinationPort);
                    if ((flags & (FlagSyn | FlagAck | FlagRst)) == FlagSyn && listener != null)
                    {
                        if (listener.Embryonic < listener.Backlog)       // else drop: the peer retries the SYN
                            segments.Add(Open(listener, source, sourcePort, sequence, window));
                    }
                    else if ((flags & FlagRst) == 0)
                    {
                        segments.Add(Reset(source, destinationPort, sourcePort, sequence, acknowledgment, flags, data.Length));
                    }
                }
                else
                {
                    Process(connection, sequence, acknowledgment, flags, window, data, segments);
                }
            }
            Transmit(segments);
        }

        /// <summary>Retransmits whatever has waited too long for an acknowledgment.</summary>
        public static void Tick()
        {
            var segments = new List<Segment>();
            lock (s_lock)
            {
                ulong now = Tsc.NanosecondsSinceBoot;
                for (int i = s_connections.Count - 1; i >= 0; i--)
                {
                    Connection connection = s_connections[i];
                    bool outstanding = connection.State is TcpState.SynSent or TcpState.SynReceived || connection.SendInFlight != 0;
                    if (!outstanding || now < connection.RetransmitDeadline)
                        continue;
                    if (++connection.Retransmits > MaxRetransmits)
                    {
                        Remove(connection, ETIMEDOUT);
                        continue;
                    }
                    connection.RetransmitInterval *= 2;
                    connection.RetransmitDeadline = now + connection.RetransmitInterval;
                    if (connection.State is TcpState.SynSent or TcpState.SynReceived)
                    {
                        segments.Add(SynSegment(connection));
                        continue;
                    }
                    connection.SendNext = connection.SendUnacknowledged;        // go back N
                    Pump(connection, segments);
                }
            }
            Transmit(segments);
        }

        private static void Process(Connection connection, uint sequence, uint acknowledgment, byte flags, ushort window,
            ReadOnlySpan<byte> data, List<Segment> segments)
        {
            if ((flags & FlagRst) != 0)
            {
                Remove(connection, connection.State == TcpState.SynSent ? ECONNREFUSED : ECONNRESET);
                return;
            }

            if (connection.State == TcpState.SynReceived)
            {
                if ((flags & FlagSyn) != 0)
                {
                    if (sequence + 1 == connection.ReceiveNext)
                        segments.Add(SynSegment(connection));       // our SYN-ACK was lost
                    return;
                }
                if ((flags & FlagAck) == 0)
                    return;
                if (acknowledgment != connection.SendNext)
                {
                    segments.Add(Reset(connection.RemoteAddress, connection.LocalPort, connection.RemotePort, sequence, acknowledgment, flags, data.Length));
                    return;
                }
                connection.SendUnacknowledged = acknowledgment;
                connection.PeerWindow = window;
                connection.State = TcpState.Established;
                connection.Retransmits = 0;
                connection.RetransmitInterval = InitialRetransmitNanoseconds;
                connection.WriteEvents++;
                connection.Listener.Established.Enqueue(connection);
                connection.Listener.ReadEvents++;
                // The ACK may carry data or a FIN: carry on as an established connection.
            }
            else if (connection.State == TcpState.SynSent)
            {
                if ((flags & (FlagSyn | FlagAck)) != (FlagSyn | FlagAck) || acknowledgment != connection.SendNext)
                    return;
                connection.ReceiveNext = sequence + 1;
                connection.SendUnacknowledged = acknowledgment;
                connection.PeerWindow = window;
                connection.State = TcpState.Established;
                connection.Retransmits = 0;
                connection.RetransmitInterval = InitialRetransmitNanoseconds;
                connection.WriteEvents++;
                segments.Add(Build(connection, connection.SendNext, FlagAck, ReadOnlySpan<byte>.Empty));
                return;
            }

            if ((flags & FlagAck) != 0)
                Acknowledge(connection, acknowledgment, window);

            bool acknowledge = false;
            if (data.Length != 0)
            {
                if (sequence == connection.ReceiveNext && !connection.FinReceived)
                {
                    foreach (byte b in data)
                        connection.Received.Enqueue(b);
                    connection.ReceiveNext += (uint)data.Length;
                    connection.ReadEvents++;
                }
                acknowledge = true;                     // in order or not: (re-)acknowledge what we have
            }
            if ((flags & FlagFin) != 0 && sequence + (uint)data.Length == connection.ReceiveNext && !connection.FinReceived)
            {
                connection.ReceiveNext++;
                connection.FinReceived = true;
                connection.ReadEvents++;
                connection.State = connection.State switch
                {
                    TcpState.Established => TcpState.CloseWait,
                    TcpState.FinWait1 => TcpState.Closing,
                    _ => connection.State,
                };
                acknowledge = true;
                if (connection.State == TcpState.FinWait2)
                {
                    segments.Add(Build(connection, connection.SendNext, FlagAck, ReadOnlySpan<byte>.Empty));
                    Remove(connection, 0);              // no TIME-WAIT: ports are not reused soon
                    return;
                }
            }
            if (acknowledge)
                segments.Add(Build(connection, connection.SendNext, FlagAck, ReadOnlySpan<byte>.Empty));
            Pump(connection, segments);
        }

        private static void Acknowledge(Connection connection, uint acknowledgment, ushort window)
        {
            connection.PeerWindow = window;
            int acknowledged = (int)(acknowledgment - connection.SendUnacknowledged);
            if (acknowledged <= 0 || acknowledged > connection.SendInFlight)
                return;
            int dataAcknowledged = Math.Min(acknowledged, connection.SendBuffer.Count);
            connection.SendBuffer.RemoveRange(0, dataAcknowledged);
            connection.SendUnacknowledged = acknowledgment;
            connection.Retransmits = 0;
            connection.RetransmitInterval = InitialRetransmitNanoseconds;
            connection.RetransmitDeadline = Tsc.NanosecondsSinceBoot + connection.RetransmitInterval;
            connection.WriteEvents++;
            bool finAcknowledged = connection.FinQueued && connection.SendBuffer.Count == 0 && connection.SendInFlight == 0;
            if (!finAcknowledged)
                return;
            switch (connection.State)
            {
                case TcpState.FinWait1:
                    connection.State = TcpState.FinWait2;
                    break;
                case TcpState.Closing:
                case TcpState.LastAck:
                    Remove(connection, 0);
                    break;
            }
        }

        /// <summary>Sends as much of the send buffer as the peer's window allows, then the FIN if it is due.</summary>
        private static void Pump(Connection connection, List<Segment> segments)
        {
            if (connection.State is TcpState.Closed or TcpState.SynSent or TcpState.SynReceived)
                return;
            int window = (int)Math.Max(connection.PeerWindow, 1);
            while (true)
            {
                int offset = connection.SendInFlight;
                int unsent = connection.SendBuffer.Count - offset;
                if (unsent <= 0 || offset >= window)
                    break;
                int length = Math.Min(Math.Min(unsent, Mss), window - offset);
                byte[] chunk = connection.SendBuffer.GetRange(offset, length).ToArray();
                segments.Add(Build(connection, connection.SendNext, FlagAck | FlagPsh, chunk));
                if (connection.SendInFlight == 0)
                    connection.RetransmitDeadline = Tsc.NanosecondsSinceBoot + connection.RetransmitInterval;
                connection.SendNext += (uint)length;
            }
            // The FIN is due once every data byte is in flight and the FIN is not (also after going back N over it).
            if (connection.FinQueued && connection.SendInFlight == connection.SendBuffer.Count)
            {
                segments.Add(Build(connection, connection.SendNext, FlagFin | FlagAck, ReadOnlySpan<byte>.Empty));
                connection.SendNext++;
                connection.RetransmitDeadline = Tsc.NanosecondsSinceBoot + connection.RetransmitInterval;
                if (connection.State == TcpState.Established)
                    connection.State = TcpState.FinWait1;
                else if (connection.State == TcpState.CloseWait)
                    connection.State = TcpState.LastAck;
            }
        }

        /// <summary>A passive open: the connection for a SYN to <paramref name="listener"/>, and its SYN-ACK.</summary>
        private static Segment Open(Listener listener, uint address, ushort port, uint sequence, ushort window)
        {
            uint initial = (uint)Tsc.NanosecondsSinceBoot ^ ((uint)port << 16) ^ address;
            var connection = new Connection
            {
                LocalPort = listener.LocalPort,
                RemoteAddress = address,
                RemotePort = port,
                State = TcpState.SynReceived,
                SendUnacknowledged = initial,
                SendNext = initial + 1,
                ReceiveNext = sequence + 1,
                PeerWindow = window,
                Listener = listener,
            };
            connection.RetransmitDeadline = Tsc.NanosecondsSinceBoot + connection.RetransmitInterval;
            listener.Embryonic++;
            s_connections.Add(connection);
            return SynSegment(connection);
        }

        /// <summary>The SYN (active open) or SYN-ACK (passive open), with our MSS.</summary>
        private static Segment SynSegment(Connection connection)
        {
            byte flags = connection.State == TcpState.SynReceived ? (byte)(FlagSyn | FlagAck) : FlagSyn;
            return Build(connection, connection.SendUnacknowledged, flags, ReadOnlySpan<byte>.Empty, synOption: true);
        }

        private static Segment Build(Connection connection, uint sequence, byte flags, ReadOnlySpan<byte> data, bool synOption = false)
        {
            int header = HeaderBytes + (synOption ? 4 : 0);
            var bytes = new byte[header + data.Length];
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(0), connection.LocalPort);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), connection.RemotePort);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), sequence);
            if ((flags & FlagAck) != 0)
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), connection.ReceiveNext);
            bytes[12] = (byte)((header / 4) << 4);
            bytes[13] = flags;
            int window = ReceiveWindow - connection.Received.Count;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(14), (ushort)Math.Max(window, 0));
            if (synOption)
            {
                bytes[20] = 2;                          // MSS
                bytes[21] = 4;
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(22), Mss);
            }
            data.CopyTo(bytes.AsSpan(header));
            Finish(bytes, NetworkStack.Address, connection.RemoteAddress);
            return new Segment(connection.RemoteAddress, bytes);
        }

        private static Segment Reset(uint source, ushort localPort, ushort remotePort, uint sequence, uint acknowledgment, byte flags, int dataLength)
        {
            var bytes = new byte[HeaderBytes];
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(0), localPort);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), remotePort);
            if ((flags & FlagAck) != 0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), acknowledgment);
                bytes[13] = FlagRst;
            }
            else
            {
                uint length = (uint)dataLength + ((flags & FlagSyn) != 0 ? 1u : 0) + ((flags & FlagFin) != 0 ? 1u : 0);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), sequence + length);
                bytes[13] = FlagRst | FlagAck;
            }
            bytes[12] = (HeaderBytes / 4) << 4;
            Finish(bytes, NetworkStack.Address, source);
            return new Segment(source, bytes);
        }

        /// <summary>The checksum over the IPv4 pseudo-header and the segment.</summary>
        private static void Finish(byte[] segment, uint source, uint destination)
        {
            uint sum = (source >> 16) + (source & 0xFFFF) + (destination >> 16) + (destination & 0xFFFF) + Protocol + (uint)segment.Length;
            BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(16), NetworkStack.Checksum(segment, sum));
        }

        private static void Transmit(List<Segment> segments)
        {
            foreach (Segment segment in segments)
                NetworkStack.SendIPv4(segment.Destination, Protocol, segment.Bytes);
        }

        private static Connection Find(ushort localPort, uint remoteAddress, ushort remotePort)
        {
            foreach (Connection connection in s_connections)
            {
                if (connection.LocalPort == localPort && connection.RemoteAddress == remoteAddress && connection.RemotePort == remotePort)
                    return connection;
            }
            return null;
        }

        private static Listener FindListener(ushort localPort)
        {
            foreach (Listener listener in s_listeners)
            {
                if (listener.LocalPort == localPort)
                    return listener;
            }
            return null;
        }

        private static void Remove(Connection connection, int error)
        {
            if (connection.Listener != null && connection.State == TcpState.SynReceived)
                connection.Listener.Embryonic--;            // established ones leave the backlog through Accept
            connection.State = TcpState.Closed;
            if (error != 0 && connection.Error == 0)
                connection.Error = error;
            connection.ReadEvents++;
            connection.WriteEvents++;
            s_connections.Remove(connection);
        }

        private static ushort AllocatePort()
        {
            for (int tries = 0; tries < 16384; tries++)
            {
                ushort port = s_nextPort;
                s_nextPort = s_nextPort == ushort.MaxValue ? FirstEphemeralPort : (ushort)(s_nextPort + 1);
                if (!PortInUse(port))
                    return port;
            }
            throw new InvalidOperationException("tcp: no free port");
        }

        private static bool PortInUse(ushort port)
        {
            if (FindListener(port) != null)
                return true;
            foreach (Connection connection in s_connections)
            {
                if (connection.LocalPort == port)
                    return true;
            }
            return false;
        }
    }
}

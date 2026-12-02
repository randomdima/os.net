using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace OsNet.Network
{
    /// <summary>
    /// TCP (RFC 9293): active and passive open, in-order receive (out-of-order segments are dropped and re-acknowledged),
    /// segmentation by MSS within the peer's window, go-back-N retransmission on a timer with exponential back-off and
    /// on three duplicate acknowledgments, zero-window probes, orderly close with FIN-WAIT-2 and TIME-WAIT timers, and
    /// reset.
    /// </summary>
    public sealed partial class NetworkStack
    {
        private const byte FlagFin = 0x01;
        private const byte FlagSyn = 0x02;
        private const byte FlagRst = 0x04;
        private const byte FlagPsh = 0x08;
        private const byte FlagAck = 0x10;
        private const int TcpHeader = 20;
        private const int DefaultMss = 536;

        internal const long InitialRetransmitMilliseconds = 1000;
        private const long MaxRetransmitMilliseconds = 60_000;
        /// <summary>Retransmissions before the connection fails with ETIMEDOUT; window probes do not count.</summary>
        private const int MaxRetransmits = 6;
        /// <summary>How long an orphaned connection waits in FIN-WAIT-2 for the peer's FIN (Linux's tcp_fin_timeout).</summary>
        private const long FinWait2Milliseconds = 60_000;
        /// <summary>2 MSL, with a short MSL: time-wait keeps only the 4-tuple, and the ephemeral range is large.</summary>
        private const long TimeWaitMilliseconds = 10_000;

        private readonly Dictionary<(uint, ushort, uint, ushort), TcpConnection> _connections = new Dictionary<(uint, ushort, uint, ushort), TcpConnection>();
        private readonly Dictionary<ushort, TcpListener> _listeners = new Dictionary<ushort, TcpListener>();
        /// <summary>Connections per local port, so a free ephemeral port is found without a scan.</summary>
        private readonly Dictionary<ushort, int> _tcpPorts = new Dictionary<ushort, int>();
        private ushort _nextTcpPort = FirstEphemeralPort;
        private readonly ulong[] _isnSecret;

        /// <summary>Starts connecting; the outcome shows as the connection leaving <see cref="TcpState.SynSent"/>.</summary>
        /// <returns>Null with <paramref name="error"/> set (ENETUNREACH, EADDRNOTAVAIL) if it cannot start.</returns>
        public TcpConnection Connect(uint address, ushort port, out int error)
        {
            Enter();
            try
            {
                error = 0;
                if (!IsLocal(address) && (_interface == null || Address == 0))
                {
                    error = Errno.ENETUNREACH;
                    return null;
                }
                ushort localPort = AllocatePort();
                if (localPort == 0)
                {
                    error = Errno.EADDRNOTAVAIL;
                    return null;
                }
                var connection = new TcpConnection(SourceFor(address), localPort, address, port)
                {
                    State = TcpState.SynSent,
                    SendMss = MtuFor(address) - IPv4Header - TcpHeader,
                };
                uint initial = InitialSequence(connection);
                connection.SendUnacknowledged = initial;
                connection.SendNext = initial + 1;          // the SYN
                Add(connection);
                ArmRetransmit(connection);
                SendSyn(connection);
                return connection;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Listens on <paramref name="port"/> (0: an ephemeral one); null if the port is taken.</summary>
        public TcpListener Listen(ushort port, int backlog)
        {
            Enter();
            try
            {
                if (port == 0)
                    port = AllocatePort();
                else if (_listeners.ContainsKey(port) || _tcpPorts.ContainsKey(port))
                    return null;
                if (port == 0)
                    return null;
                var listener = new TcpListener(port, Math.Clamp(backlog, 1, 128));
                _listeners.Add(port, listener);
                return listener;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>The next fully established connection, or null.</summary>
        public TcpConnection Accept(TcpListener listener)
        {
            Enter();
            try
            {
                if (!listener.Established.TryDequeue(out TcpConnection connection))
                    return null;
                listener.Embryonic--;
                connection.Listener = null;
                return connection;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Stops listening; connections not yet accepted are reset.</summary>
        public void Close(TcpListener listener)
        {
            Enter();
            try
            {
                if (listener.IsClosed)
                    return;
                listener.IsClosed = true;
                _listeners.Remove(listener.LocalPort);
                var embryos = new List<TcpConnection>();
                foreach (TcpConnection connection in _connections.Values)
                {
                    if (connection.Listener == listener)
                        embryos.Add(connection);
                }
                foreach (TcpConnection connection in embryos)
                {
                    SendSegment(connection, connection.SendNext, FlagRst | FlagAck, 0, 0);
                    Remove(connection, Errno.ECONNRESET);
                }
                listener.Established.Clear();
                listener.Embryonic = 0;
                listener.ReadEvents++;
                Changed(listener);
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Queues <paramref name="data"/> for sending.</summary>
        /// <returns>How much was taken (0 when the buffer is full), or a negative errno if the connection cannot send.</returns>
        public int Send(TcpConnection connection, ReadOnlySpan<byte> data)
        {
            Enter();
            try
            {
                if (connection.Error != 0)
                    return -connection.Error;
                if (connection.FinQueued || connection.State is not (TcpState.Established or TcpState.CloseWait))
                    return connection.State is TcpState.SynSent or TcpState.SynReceived ? -Errno.ENOTCONN : -Errno.EPIPE;
                int accepted = connection.SendBuffer.Write(data);
                Pump(connection);
                return accepted;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Takes (or with <paramref name="peek"/>, copies) up to <c>destination.Length</c> received bytes; 0 if none are queued.</summary>
        public int Receive(TcpConnection connection, Span<byte> destination, bool peek = false)
        {
            Enter();
            try
            {
                if (peek)
                    return connection.Received.Peek(0, destination);
                int count = connection.Received.Read(destination);
                // The peer may have stopped at a nearly closed window: tell it once it has reopened by half or by a segment.
                if (count != 0 && connection.State is not (TcpState.Closed or TcpState.TimeWait)
                    && connection.Received.Free - connection.AdvertisedWindow >= Math.Min(TcpConnection.ReceiveBufferBytes / 2, connection.SendMss))
                    OweAck(connection);
                return count;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Sends our FIN after the queued data (shutdown for sending); the application may still read.</summary>
        public void Shutdown(TcpConnection connection)
        {
            Enter();
            try
            {
                QueueFin(connection);
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>
        /// The application is done with the connection: a FIN after the queued data, or a reset if received data is left
        /// unread (as Linux does). The stack finishes the close on its own.
        /// </summary>
        public void Close(TcpConnection connection)
        {
            Enter();
            try
            {
                connection.Orphaned = true;
                if (connection.State == TcpState.Closed)
                    return;
                if (connection.Received.Count != 0 || connection.State is TcpState.SynSent or TcpState.SynReceived)
                {
                    if (connection.State != TcpState.SynSent)
                        SendSegment(connection, connection.SendNext, FlagRst | FlagAck, 0, 0);
                    Remove(connection, 0);
                    return;
                }
                QueueFin(connection);
                if (connection.State == TcpState.FinWait2)
                    StartFinWait2Timer(connection);
            }
            finally
            {
                Leave();
            }
        }

        private void QueueFin(TcpConnection connection)
        {
            if (connection.FinQueued || connection.State is not (TcpState.Established or TcpState.CloseWait))
                return;
            connection.FinQueued = true;
            connection.WriteEvents++;
            Changed(connection);
            Pump(connection);
        }

        // ---- receiving ----

        private void HandleTcp(uint source, uint destination, ReadOnlySpan<byte> tcp, bool local)
        {
            if (tcp.Length < TcpHeader)
                return;
            int dataOffset = (tcp[12] >> 4) * 4;
            if (dataOffset < TcpHeader || dataOffset > tcp.Length)
                return;
            if (!local && IPv4.Fold(IPv4.PseudoHeaderSum(source, destination, ProtocolTcp, tcp.Length) + IPv4.Sum(tcp)) != 0)
            {
                Tcp.ChecksumErrors++;
                return;
            }
            ushort sourcePort = BinaryPrimitives.ReadUInt16BigEndian(tcp);
            ushort destinationPort = BinaryPrimitives.ReadUInt16BigEndian(tcp.Slice(2));
            uint sequence = BinaryPrimitives.ReadUInt32BigEndian(tcp.Slice(4));
            uint acknowledgment = BinaryPrimitives.ReadUInt32BigEndian(tcp.Slice(8));
            byte flags = tcp[13];
            ushort window = BinaryPrimitives.ReadUInt16BigEndian(tcp.Slice(14));
            ReadOnlySpan<byte> options = tcp.Slice(TcpHeader, dataOffset - TcpHeader);
            ReadOnlySpan<byte> data = tcp.Slice(dataOffset);

            if (_connections.TryGetValue((destination, destinationPort, source, sourcePort), out TcpConnection connection))
            {
                Process(connection, sequence, acknowledgment, flags, window, options, data);
                return;
            }
            if ((flags & FlagRst) != 0)
                return;
            if ((flags & (FlagSyn | FlagAck)) == FlagSyn && _listeners.TryGetValue(destinationPort, out TcpListener listener)
                && destination != IPv4.Broadcast)
            {
                if (listener.Embryonic < listener.Backlog)           // else dropped: the peer retries its SYN
                    Open(listener, destination, source, sourcePort, sequence, window, PeerMss(options));
                return;
            }
            SendReset(destination, destinationPort, source, sourcePort, sequence, acknowledgment, flags, data.Length);
        }

        private void Process(TcpConnection connection, uint sequence, uint acknowledgment, byte flags, ushort window,
            ReadOnlySpan<byte> options, ReadOnlySpan<byte> data)
        {
            if ((flags & FlagRst) != 0)
            {
                // A reset counts only inside the receive window, or while connecting, if it answers our SYN.
                if (connection.State == TcpState.SynSent
                        ? (flags & FlagAck) != 0 && acknowledgment == connection.SendNext
                        : sequence - connection.ReceiveNext <= (uint)Math.Max(connection.Received.Free, 1))
                    Remove(connection, connection.State == TcpState.SynSent ? Errno.ECONNREFUSED : connection.State == TcpState.TimeWait ? 0 : Errno.ECONNRESET);
                return;
            }

            switch (connection.State)
            {
                case TcpState.SynSent:
                    if ((flags & (FlagSyn | FlagAck)) != (FlagSyn | FlagAck) || acknowledgment != connection.SendNext)
                        return;
                    connection.ReceiveNext = sequence + 1;
                    connection.SendUnacknowledged = acknowledgment;
                    connection.PeerWindow = window;
                    connection.SendMss = Math.Min(connection.SendMss, PeerMss(options));
                    Establish(connection);
                    OweAck(connection);
                    return;

                case TcpState.SynReceived:
                    if ((flags & FlagSyn) != 0)
                    {
                        if (sequence + 1 == connection.ReceiveNext)
                            SendSyn(connection);                    // our SYN-ACK was lost
                        return;
                    }
                    if ((flags & FlagAck) == 0)
                        return;
                    if (acknowledgment != connection.SendNext)
                    {
                        SendReset(connection.LocalAddress, connection.LocalPort, connection.RemoteAddress, connection.RemotePort, sequence, acknowledgment, flags, data.Length);
                        return;
                    }
                    connection.SendUnacknowledged = acknowledgment;
                    connection.PeerWindow = window;
                    Establish(connection);
                    connection.Listener.Established.Enqueue(connection);
                    connection.Listener.ReadEvents++;
                    Changed(connection.Listener);
                    break;                                          // the ACK may carry data or a FIN

                case TcpState.TimeWait:
                    if ((flags & FlagFin) != 0)
                    {
                        connection.StateDeadline = Now + TimeWaitMilliseconds;     // the peer lost our ACK of its FIN
                        Schedule(connection.StateDeadline);
                        OweAck(connection);
                    }
                    return;
            }

            if ((flags & FlagSyn) != 0)
            {
                OweAck(connection);                         // a retransmitted SYN-ACK: our ACK of it was lost
                return;
            }
            if ((flags & FlagAck) != 0)
                Acknowledge(connection, acknowledgment, window, duplicateCandidate: data.Length == 0 && (flags & FlagFin) == 0);
            if (connection.State == TcpState.Closed)
                return;

            if (data.Length != 0)
            {
                if (connection.Orphaned)
                {
                    // Nobody will read it: reset, as Linux does for data after close.
                    SendSegment(connection, connection.SendNext, FlagRst | FlagAck, 0, 0);
                    Remove(connection, 0);
                    return;
                }
                Tcp.DataSegmentsIn++;
                long now = Now;
                if (connection.LastDataAt != 0 && now - connection.LastDataAt >= TcpCounters.PauseMilliseconds
                    && connection.AdvertisedWindow >= connection.SendMss)
                {
                    Tcp.PausesIn++;
                    Tcp.PausedMilliseconds += now - connection.LastDataAt;
                }
                connection.LastDataAt = now;
                if ((int)(sequence - connection.ReceiveNext) > 0)
                    Tcp.OutOfOrderIn++;
                else if ((int)(sequence + (uint)data.Length - connection.ReceiveNext) <= 0)
                    Tcp.DuplicateIn++;
                else if ((int)(connection.ReceiveNext - sequence) > 0)
                {
                    // Partly received already (RFC 9293 3.10.7.4): after a window probe was taken and the sender then
                    // went back over it, or a retransmission the sender repacketised. Taken from the next byte on.
                    data = data.Slice((int)(connection.ReceiveNext - sequence));
                    sequence = connection.ReceiveNext;
                }
                if (sequence == connection.ReceiveNext && !connection.FinReceived)
                {
                    int taken = connection.Received.Write(data);
                    Tcp.BeyondWindowBytesIn += data.Length - taken;
                    connection.ReceiveNext += (uint)taken;
                    if (taken != 0)
                    {
                        connection.ReadEvents++;
                        Changed(connection);
                    }
                    if (taken != data.Length)
                        flags &= unchecked((byte)~FlagFin);         // the FIN is behind bytes we could not take
                }
                OweAck(connection);                                 // in order or not: (re-)acknowledge what we have
            }
            if ((flags & FlagFin) != 0 && connection.FinReceived)
                OweAck(connection);                         // a retransmitted FIN: our ACK of it was lost
            else if ((flags & FlagFin) != 0 && sequence + (uint)data.Length == connection.ReceiveNext)
            {
                connection.ReceiveNext++;
                connection.FinReceived = true;
                connection.ReadEvents++;
                Changed(connection);
                OweAck(connection);
                switch (connection.State)
                {
                    case TcpState.Established:
                        connection.State = TcpState.CloseWait;
                        break;
                    case TcpState.FinWait1:
                        connection.State = TcpState.Closing;
                        break;
                    case TcpState.FinWait2:
                        EnterTimeWait(connection);
                        return;
                }
            }
            Pump(connection);
        }

        private void Establish(TcpConnection connection)
        {
            connection.State = TcpState.Established;
            connection.Retransmits = 0;
            connection.RetransmitInterval = InitialRetransmitMilliseconds;
            connection.RetransmitDeadline = long.MaxValue;
            connection.WriteEvents++;
            Changed(connection);
        }

        private void Acknowledge(TcpConnection connection, uint acknowledgment, ushort window, bool duplicateCandidate)
        {
            int acknowledged = (int)(acknowledgment - connection.SendUnacknowledged);
            if (acknowledged < 0 || acknowledged > connection.SendInFlight)
                return;                                     // old, or for data never sent
            bool windowOpened = connection.PeerWindow == 0 && window != 0;
            if (acknowledged == 0)
            {
                // Three duplicates of an acknowledgment, with data in flight, mean a lost segment: go back N at once.
                // Answers to window probes are not duplicates: the window is closed.
                if (duplicateCandidate && connection.SendInFlight != 0 && window != 0 && window == connection.PeerWindow
                    && ++connection.DuplicateAcks == 3)
                {
                    connection.SendNext = connection.SendUnacknowledged;
                    Tcp.FastRetransmits++;
                }
                connection.PeerWindow = window;
                if (windowOpened)
                {
                    // The probe byte was refused (else it would be acknowledged): send again from the first unacknowledged byte.
                    connection.SendNext = connection.SendUnacknowledged;
                    connection.DuplicateAcks = 0;
                    ResetRetransmit(connection);
                }
                return;
            }
            connection.PeerWindow = window;
            connection.DuplicateAcks = 0;
            connection.SendBuffer.Skip(Math.Min(acknowledged, connection.SendBuffer.Count));
            connection.SendUnacknowledged = acknowledgment;
            ResetRetransmit(connection);
            connection.WriteEvents++;
            Changed(connection);
            bool finAcknowledged = connection.FinQueued && connection.SendBuffer.Count == 0 && connection.SendInFlight == 0;
            if (!finAcknowledged)
                return;
            switch (connection.State)
            {
                case TcpState.FinWait1:
                    connection.State = TcpState.FinWait2;
                    if (connection.Orphaned)
                        StartFinWait2Timer(connection);
                    break;
                case TcpState.Closing:
                    EnterTimeWait(connection);
                    break;
                case TcpState.LastAck:
                    Remove(connection, 0);
                    break;
            }
        }

        private void ResetRetransmit(TcpConnection connection)
        {
            connection.Retransmits = 0;
            connection.RetransmitInterval = InitialRetransmitMilliseconds;
            connection.RetransmitDeadline = connection.SendInFlight != 0 ? Now + connection.RetransmitInterval : long.MaxValue;
            Schedule(connection.RetransmitDeadline);
        }

        private void StartFinWait2Timer(TcpConnection connection)
        {
            connection.StateDeadline = Now + FinWait2Milliseconds;
            Schedule(connection.StateDeadline);
        }

        private void EnterTimeWait(TcpConnection connection)
        {
            connection.State = TcpState.TimeWait;
            connection.RetransmitDeadline = long.MaxValue;
            connection.StateDeadline = Now + TimeWaitMilliseconds;
            Schedule(connection.StateDeadline);
            connection.ReadEvents++;
            connection.WriteEvents++;
            Changed(connection);
        }

        // ---- sending ----

        /// <summary>Sends as much of the send buffer as the peer's window allows, then the FIN if it is due.</summary>
        private void Pump(TcpConnection connection)
        {
            if (connection.State is TcpState.Closed or TcpState.SynSent or TcpState.SynReceived or TcpState.TimeWait)
                return;
            // A closed window still lets one byte out: the probe that learns when it reopens.
            int window = (int)Math.Max(connection.PeerWindow, 1);
            while (true)
            {
                int offset = connection.SendInFlight;
                int unsent = connection.SendBuffer.Count - offset;
                if (unsent <= 0 || offset >= window)
                    break;
                int length = Math.Min(Math.Min(unsent, connection.SendMss), window - offset);
                bool wasIdle = connection.SendInFlight == 0;
                SendSegment(connection, connection.SendNext, FlagAck | FlagPsh, offset, length);
                connection.SendNext += (uint)length;
                if (wasIdle)
                    ArmRetransmit(connection);
            }
            // The FIN is due once every data byte is in flight and the FIN is not (also after going back N over it).
            if (connection.FinQueued && connection.SendInFlight == connection.SendBuffer.Count)
            {
                bool wasIdle = connection.SendInFlight == 0;
                SendSegment(connection, connection.SendNext, FlagFin | FlagAck, 0, 0);
                connection.SendNext++;
                if (wasIdle)
                    ArmRetransmit(connection);
                if (connection.State == TcpState.Established)
                    connection.State = TcpState.FinWait1;
                else if (connection.State == TcpState.CloseWait)
                    connection.State = TcpState.LastAck;
            }
        }

        private void ArmRetransmit(TcpConnection connection)
        {
            connection.RetransmitDeadline = Now + connection.RetransmitInterval;
            Schedule(connection.RetransmitDeadline);
        }

        private void OweAck(TcpConnection connection)
        {
            if (connection.AckPending)
                return;
            connection.AckPending = true;
            _acksOwed.Add(connection);
        }

        private void SendOwedAcknowledgments()
        {
            // Sending can owe nothing new: only received segments do, and those arrive through the loopback queue.
            foreach (TcpConnection connection in _acksOwed)
            {
                if (connection.AckPending && connection.State != TcpState.Closed)
                {
                    SendSegment(connection, connection.SendNext, FlagAck, 0, 0);
                    Tcp.AcksOut++;
                }
                connection.AckPending = false;
            }
            _acksOwed.Clear();
        }

        private void SendSyn(TcpConnection connection)
        {
            byte flags = connection.State == TcpState.SynReceived ? (byte)(FlagSyn | FlagAck) : FlagSyn;
            SendSegment(connection, connection.SendUnacknowledged, flags, 0, 0, mssOption: true);
        }

        /// <summary>One segment of <paramref name="connection"/>, with <paramref name="length"/> bytes of the send buffer from <paramref name="offset"/>.</summary>
        private void SendSegment(TcpConnection connection, uint sequence, byte flags, int offset, int length, bool mssOption = false)
        {
            int header = TcpHeader + (mssOption ? 4 : 0);
            byte[] frame = RentFrame(header + length);
            Span<byte> tcp = frame.AsSpan(Headroom, header + length);
            int window = connection.Received.Free;
            WriteHeader(tcp, connection.LocalPort, connection.RemotePort, sequence, (flags & FlagAck) != 0 ? connection.ReceiveNext : 0, flags, header, window);
            if (mssOption)
            {
                tcp[20] = 2;
                tcp[21] = 4;
                BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(22), (ushort)(MtuFor(connection.RemoteAddress) - IPv4Header - TcpHeader));
            }
            if (length != 0)
                connection.SendBuffer.Peek(offset, tcp.Slice(header, length));
            if ((flags & FlagAck) != 0)
            {
                connection.AckPending = false;
                connection.AdvertisedWindow = window;
                if (window < connection.SendMss)
                    Tcp.ClosedWindowsOut++;
            }
            SendTcp(frame, tcp, connection.LocalAddress, connection.RemoteAddress);
        }

        private void SendReset(uint localAddress, ushort localPort, uint remoteAddress, ushort remotePort, uint sequence, uint acknowledgment, byte flags, int dataLength)
        {
            if (localAddress == IPv4.Any || localAddress == IPv4.Broadcast)
                return;
            byte[] frame = RentFrame(TcpHeader);
            Span<byte> tcp = frame.AsSpan(Headroom, TcpHeader);
            if ((flags & FlagAck) != 0)
            {
                WriteHeader(tcp, localPort, remotePort, acknowledgment, 0, FlagRst, TcpHeader, 0);
            }
            else
            {
                uint length = (uint)dataLength + ((flags & FlagSyn) != 0 ? 1u : 0) + ((flags & FlagFin) != 0 ? 1u : 0);
                WriteHeader(tcp, localPort, remotePort, 0, sequence + length, FlagRst | FlagAck, TcpHeader, 0);
            }
            SendTcp(frame, tcp, localAddress, remoteAddress);
        }

        private static void WriteHeader(Span<byte> tcp, ushort sourcePort, ushort destinationPort, uint sequence, uint acknowledgment, byte flags, int headerLength, int window)
        {
            BinaryPrimitives.WriteUInt16BigEndian(tcp, sourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(2), destinationPort);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(4), sequence);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(8), acknowledgment);
            tcp[12] = (byte)(headerLength / 4 << 4);
            tcp[13] = flags;
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(14), (ushort)Math.Clamp(window, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(16), 0);       // checksum, urgent pointer
        }

        private void SendTcp(byte[] frame, Span<byte> tcp, uint source, uint destination)
        {
            if (!IsLocal(destination))
                BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(16), IPv4.Fold(IPv4.PseudoHeaderSum(source, destination, ProtocolTcp, tcp.Length) + IPv4.Sum(tcp)));
            SendIPv4(frame, tcp.Length, source, destination, ProtocolTcp);
        }

        // ---- timers ----

        private void TcpTimers(long now)
        {
            List<TcpConnection> expired = null;
            foreach (TcpConnection connection in _connections.Values)
            {
                if (now >= connection.StateDeadline)
                {
                    (expired ??= new List<TcpConnection>()).Add(connection);
                    continue;
                }
                Schedule(connection.StateDeadline);
                if (now < connection.RetransmitDeadline)
                {
                    Schedule(connection.RetransmitDeadline);
                    continue;
                }
                bool outstanding = connection.State is TcpState.SynSent or TcpState.SynReceived || connection.SendInFlight != 0;
                if (!outstanding)
                {
                    connection.RetransmitDeadline = long.MaxValue;
                    continue;
                }
                // A probe into a closed window is not a retransmission: the connection lives while the peer answers.
                bool probe = connection.PeerWindow == 0 && connection.State is not (TcpState.SynSent or TcpState.SynReceived);
                if (!probe && ++connection.Retransmits > MaxRetransmits)
                {
                    (expired ??= new List<TcpConnection>()).Add(connection);
                    connection.Error = Errno.ETIMEDOUT;
                    continue;
                }
                connection.RetransmitInterval = Math.Min(connection.RetransmitInterval * 2, MaxRetransmitMilliseconds);
                ArmRetransmit(connection);
                if (connection.State is TcpState.SynSent or TcpState.SynReceived)
                {
                    SendSyn(connection);
                    continue;
                }
                connection.SendNext = connection.SendUnacknowledged;        // go back N
                Tcp.TimeoutRetransmits++;
                Pump(connection);
            }
            if (expired != null)
            {
                foreach (TcpConnection connection in expired)
                    Remove(connection, connection.Error);
            }
        }

        // ---- connections ----

        /// <summary>A passive open: the connection for a SYN to <paramref name="listener"/>, and its SYN-ACK.</summary>
        private void Open(TcpListener listener, uint localAddress, uint address, ushort port, uint sequence, ushort window, int peerMss)
        {
            var connection = new TcpConnection(localAddress, listener.LocalPort, address, port)
            {
                State = TcpState.SynReceived,
                ReceiveNext = sequence + 1,
                PeerWindow = window,
                Listener = listener,
                SendMss = Math.Min(MtuFor(address) - IPv4Header - TcpHeader, peerMss),
            };
            uint initial = InitialSequence(connection);
            connection.SendUnacknowledged = initial;
            connection.SendNext = initial + 1;
            listener.Embryonic++;
            Add(connection);
            ArmRetransmit(connection);
            SendSyn(connection);
        }

        private void Add(TcpConnection connection)
        {
            _connections.Add(connection.Key, connection);
            _tcpPorts[connection.LocalPort] = _tcpPorts.GetValueOrDefault(connection.LocalPort) + 1;
        }

        private void Remove(TcpConnection connection, int error)
        {
            if (connection.State == TcpState.Closed)
                return;
            if (connection.Listener != null && connection.State == TcpState.SynReceived)
                connection.Listener.Embryonic--;            // established ones leave the backlog when accepted
            connection.State = TcpState.Closed;
            if (error != 0)
                connection.Error = error;
            connection.RetransmitDeadline = connection.StateDeadline = long.MaxValue;
            connection.ReadEvents++;
            connection.WriteEvents++;
            Changed(connection);
            _connections.Remove(connection.Key);
            int users = _tcpPorts[connection.LocalPort] - 1;
            if (users == 0)
                _tcpPorts.Remove(connection.LocalPort);
            else
                _tcpPorts[connection.LocalPort] = users;
        }

        /// <returns>A local port no connection or listener uses; 0 if there is none.</returns>
        private ushort AllocatePort()
        {
            for (int tries = 0; tries < 16384; tries++)
            {
                ushort port = _nextTcpPort;
                _nextTcpPort = NextEphemeral(_nextTcpPort);
                if (!_tcpPorts.ContainsKey(port) && !_listeners.ContainsKey(port))
                    return port;
            }
            return 0;
        }

        /// <summary>The MSS option among <paramref name="options"/>, or the default of RFC 9293 3.7.1.</summary>
        private static int PeerMss(ReadOnlySpan<byte> options)
        {
            for (int i = 0; i < options.Length;)
            {
                byte kind = options[i];
                if (kind == 0)
                    break;
                if (kind == 1)
                {
                    i++;
                    continue;
                }
                if (i + 1 >= options.Length || options[i + 1] < 2 || i + options[i + 1] > options.Length)
                    break;
                if (kind == 2 && options[i + 1] == 4)
                    return Math.Max((int)BinaryPrimitives.ReadUInt16BigEndian(options.Slice(i + 2)), 64);
                i += options[i + 1];
            }
            return DefaultMss;
        }

        // ---- initial sequence numbers (RFC 6528) ----

        /// <summary>A clock ticking every 4 microseconds plus a keyed hash of the connection's 4-tuple.</summary>
        private uint InitialSequence(TcpConnection connection)
        {
            long ticks = _time.GetTimestamp();
            uint clock = (uint)(ticks / Math.Max(_time.TimestampFrequency / 250_000, 1));
            ulong tuple = (ulong)connection.LocalAddress << 32 | connection.RemoteAddress;
            ulong ports = (ulong)connection.LocalPort << 16 | connection.RemotePort;
            return clock + (uint)SipHash(_isnSecret[0], _isnSecret[1], tuple, ports);
        }

        private static ulong[] NewSecret()
        {
            Span<byte> bytes = stackalloc byte[16];
            RandomNumberGenerator.Fill(bytes);
            return [BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8))];
        }

        /// <summary>SipHash-2-4 of two 64-bit words.</summary>
        private static ulong SipHash(ulong key0, ulong key1, ulong word0, ulong word1)
        {
            ulong v0 = 0x736f6d6570736575 ^ key0, v1 = 0x646f72616e646f6d ^ key1;
            ulong v2 = 0x6c7967656e657261 ^ key0, v3 = 0x7465646279746573 ^ key1;
            foreach (ulong m in (ReadOnlySpan<ulong>)[word0, word1, 16UL << 56])
            {
                v3 ^= m;
                Round(ref v0, ref v1, ref v2, ref v3);
                Round(ref v0, ref v1, ref v2, ref v3);
                v0 ^= m;
            }
            v2 ^= 0xFF;
            for (int i = 0; i < 4; i++)
                Round(ref v0, ref v1, ref v2, ref v3);
            return v0 ^ v1 ^ v2 ^ v3;

            static void Round(ref ulong v0, ref ulong v1, ref ulong v2, ref ulong v3)
            {
                v0 += v1; v1 = ulong.RotateLeft(v1, 13); v1 ^= v0; v0 = ulong.RotateLeft(v0, 32);
                v2 += v3; v3 = ulong.RotateLeft(v3, 16); v3 ^= v2;
                v0 += v3; v3 = ulong.RotateLeft(v3, 21); v3 ^= v0;
                v2 += v1; v1 = ulong.RotateLeft(v1, 17); v1 ^= v2; v2 = ulong.RotateLeft(v2, 32);
            }
        }
    }
}

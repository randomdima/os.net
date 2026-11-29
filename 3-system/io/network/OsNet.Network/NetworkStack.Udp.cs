using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace OsNet.Network
{
    public sealed partial class NetworkStack
    {
        private const int UdpHeader = 8;
        private const ushort FirstEphemeralPort = 49152;
        private const ushort EchoIdentifier = 0x05E7;

        private readonly Dictionary<ushort, UdpEndpoint> _udp = new Dictionary<ushort, UdpEndpoint>();
        private ushort _nextUdpPort = FirstEphemeralPort;
        private readonly EchoReplies _echo = new EchoReplies();

        /// <summary>The last echo reply to our pings.</summary>
        private sealed class EchoReplies : NetEndpoint
        {
            public ushort Sequence;
            public bool Replied;
        }

        /// <summary>Binds a UDP port on <paramref name="address"/> (<see cref="IPv4.Any"/>: every local one); 0 picks a free ephemeral port.</summary>
        /// <returns>Null if the port is taken.</returns>
        public UdpEndpoint BindUdp(uint address, ushort port)
        {
            Enter();
            try
            {
                if (port == 0)
                {
                    for (int tries = 0; tries < 16384 && _udp.ContainsKey(_nextUdpPort); tries++)
                        _nextUdpPort = NextEphemeral(_nextUdpPort);
                    port = _nextUdpPort;
                    _nextUdpPort = NextEphemeral(_nextUdpPort);
                }
                if (_udp.ContainsKey(port))
                    return null;
                var endpoint = new UdpEndpoint(address, port);
                _udp.Add(port, endpoint);
                return endpoint;
            }
            finally
            {
                Leave();
            }
        }

        private static ushort NextEphemeral(ushort port) => port == ushort.MaxValue ? FirstEphemeralPort : (ushort)(port + 1);

        public void Close(UdpEndpoint endpoint)
        {
            Enter();
            try
            {
                if (endpoint.IsClosed)
                    return;
                endpoint.IsClosed = true;
                _udp.Remove(endpoint.Port);
                endpoint.Received.Clear();
                endpoint.ReadEvents++;
                Changed(endpoint);
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Sends one datagram from <paramref name="endpoint"/>'s port.</summary>
        /// <returns>0, or an errno: EMSGSIZE beyond one unfragmented datagram, ENETUNREACH without a route.</returns>
        public int SendUdp(UdpEndpoint endpoint, uint destination, ushort destinationPort, ReadOnlySpan<byte> payload)
        {
            Enter();
            try
            {
                if (endpoint.IsClosed)
                    return Errno.EBADF;
                if (IPv4Header + UdpHeader + payload.Length > MtuFor(destination))
                    return Errno.EMSGSIZE;
                if (!IsLocal(destination) && _interface == null)
                    return Errno.ENETUNREACH;
                uint source = endpoint.LocalAddress != IPv4.Any ? endpoint.LocalAddress : SourceFor(destination);
                int length = UdpHeader + payload.Length;
                byte[] frame = RentFrame(length);
                Span<byte> datagram = frame.AsSpan(Headroom, length);
                BinaryPrimitives.WriteUInt16BigEndian(datagram, endpoint.Port);
                BinaryPrimitives.WriteUInt16BigEndian(datagram.Slice(2), destinationPort);
                BinaryPrimitives.WriteUInt16BigEndian(datagram.Slice(4), (ushort)length);
                BinaryPrimitives.WriteUInt16BigEndian(datagram.Slice(6), 0);
                payload.CopyTo(datagram.Slice(UdpHeader));
                if (!IsLocal(destination))
                {
                    ushort checksum = IPv4.Fold(IPv4.PseudoHeaderSum(source, destination, ProtocolUdp, length) + IPv4.Sum(datagram));
                    BinaryPrimitives.WriteUInt16BigEndian(datagram.Slice(6), checksum == 0 ? (ushort)0xFFFF : checksum);
                }
                return SendIPv4(frame, length, source, destination, ProtocolUdp) ? 0 : Errno.ENETUNREACH;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>
        /// Copies the next datagram into <paramref name="destination"/>, taking it unless <paramref name="peek"/>; a
        /// datagram longer than the buffer is truncated (its rest is lost unless peeking).
        /// </summary>
        /// <returns>Bytes copied, or -1 if none is queued.</returns>
        public int ReceiveUdp(UdpEndpoint endpoint, Span<byte> destination, bool peek, out uint source, out ushort sourcePort, out int datagramLength)
        {
            Enter();
            try
            {
                if (!endpoint.Received.TryPeek(out (uint Address, ushort Port, byte[] Data) next))
                {
                    (source, sourcePort, datagramLength) = (0, 0, 0);
                    return -1;
                }
                if (!peek)
                    endpoint.Received.Dequeue();
                (source, sourcePort, datagramLength) = (next.Address, next.Port, next.Data.Length);
                int copied = Math.Min(destination.Length, next.Data.Length);
                next.Data.AsSpan(0, copied).CopyTo(destination);
                return copied;
            }
            finally
            {
                Leave();
            }
        }

        /// <summary>Bytes in the next queued datagram; 0 if none.</summary>
        public int NextDatagramLength(UdpEndpoint endpoint)
        {
            Enter();
            try
            {
                return endpoint.Received.TryPeek(out (uint, ushort, byte[] Data) next) ? next.Data.Length : 0;
            }
            finally
            {
                Leave();
            }
        }

        private void HandleUdp(uint source, uint destination, ReadOnlySpan<byte> datagram, bool local)
        {
            if (datagram.Length < UdpHeader)
                return;
            int length = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(4));
            if (length < UdpHeader || length > datagram.Length)
                return;
            datagram = datagram.Slice(0, length);
            if (!local && BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(6)) != 0
                && IPv4.Fold(IPv4.PseudoHeaderSum(source, destination, ProtocolUdp, length) + IPv4.Sum(datagram)) != 0)
                return;
            ushort destinationPort = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(2));
            if (!_udp.TryGetValue(destinationPort, out UdpEndpoint endpoint)
                || (endpoint.LocalAddress != IPv4.Any && endpoint.LocalAddress != destination))
                return;
            if (endpoint.Received.Count == UdpEndpoint.MaxQueued)
                return;                                 // dropped, as UDP may
            endpoint.Received.Enqueue((source, BinaryPrimitives.ReadUInt16BigEndian(datagram), datagram.Slice(UdpHeader).ToArray()));
            endpoint.ReadEvents++;
            Changed(endpoint);
        }

        // ---- ICMP echo ----

        /// <summary>Sends one echo request and waits for its reply.</summary>
        /// <returns>The round trip in milliseconds, or -1 on timeout or without a route.</returns>
        public long Ping(uint destination, ushort sequence, int timeoutMilliseconds = 1000)
        {
            long started = Now;
            int seen;
            Enter();
            try
            {
                if (!IsLocal(destination) && (_interface == null || Address == 0))
                    return -1;
                _echo.Replied = false;
                seen = _echo.Version;
                const int length = 8 + 32;
                byte[] frame = RentFrame(length);
                Span<byte> echo = frame.AsSpan(Headroom, length);
                echo.Clear();
                echo[0] = 8;                                    // echo request
                BinaryPrimitives.WriteUInt16BigEndian(echo.Slice(4), EchoIdentifier);
                BinaryPrimitives.WriteUInt16BigEndian(echo.Slice(6), sequence);
                for (int i = 8; i < length; i++)
                    echo[i] = (byte)('a' + i % 26);
                BinaryPrimitives.WriteUInt16BigEndian(echo.Slice(2), IPv4.Checksum(echo));
                if (!SendIPv4(frame, length, SourceFor(destination), destination, ProtocolIcmp))
                    return -1;
            }
            finally
            {
                Leave();
            }
            while (true)
            {
                Enter();
                try
                {
                    if (_echo.Replied && _echo.Sequence == sequence)
                        return Now - started;
                }
                finally
                {
                    Leave();
                }
                int remaining = (int)(started + timeoutMilliseconds - Now);
                if (remaining <= 0 || !_echo.WaitForChange(seen, remaining))
                    return -1;
                seen = _echo.Version;
            }
        }

        private void HandleIcmp(uint source, uint destination, ReadOnlySpan<byte> icmp, bool local)
        {
            if (icmp.Length < 8 || (!local && IPv4.Checksum(icmp) != 0))
                return;
            if (icmp[0] == 0 && BinaryPrimitives.ReadUInt16BigEndian(icmp.Slice(4)) == EchoIdentifier)
            {
                _echo.Replied = true;
                _echo.Sequence = BinaryPrimitives.ReadUInt16BigEndian(icmp.Slice(6));
                Changed(_echo);
            }
            else if (icmp[0] == 8 && destination != IPv4.Broadcast && (local || Address != 0))
            {
                byte[] frame = RentFrame(icmp.Length);
                Span<byte> reply = frame.AsSpan(Headroom, icmp.Length);
                icmp.CopyTo(reply);
                reply[0] = 0;
                reply[2] = 0;
                reply[3] = 0;
                BinaryPrimitives.WriteUInt16BigEndian(reply.Slice(2), IPv4.Checksum(reply));
                SendIPv4(frame, icmp.Length, destination, source, ProtocolIcmp);
            }
        }
    }
}

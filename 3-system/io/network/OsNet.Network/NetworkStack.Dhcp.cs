using System;
using System.Buffers.Binary;
using OsNet.Devices;

namespace OsNet.Network
{
    public sealed partial class NetworkStack
    {
        private const ushort DhcpClientPort = 68;
        private const ushort DhcpServerPort = 67;
        private const int DhcpMinimum = 240;

        /// <summary>The configuration DHCP gave (RFC 2131: DISCOVER, OFFER, REQUEST, ACK).</summary>
        public readonly record struct DhcpLease(uint Address, uint SubnetMask, uint Gateway, uint DnsServer);

        private const byte DhcpDiscover = 1, DhcpOffer = 2, DhcpRequest = 3, DhcpAck = 5, DhcpNak = 6;

        /// <summary>Gets an address by DHCP on the interface and configures the stack with it. Blocks until done.</summary>
        /// <returns>False if the interface is missing or no server answered in time.</returns>
        public bool ConfigureByDhcp(int timeoutMilliseconds = 3000) => ConfigureByDhcp(timeoutMilliseconds, 0, out _);

        /// <param name="previous">
        /// The address held before (a reload's hint, Remote-Diagnostics-Plan.md §3.5), asked for first in DHCP's INIT-REBOOT
        /// state (RFC 2131 §3.2, §4.3.2): a REQUEST with no server identifier, which the server acknowledges or refuses. On a
        /// refusal or no answer, discovery from scratch; 0 for none.
        /// </param>
        /// <param name="previousAcknowledged">Whether the server acknowledged <paramref name="previous"/>.</param>
        public bool ConfigureByDhcp(int timeoutMilliseconds, uint previous, out bool previousAcknowledged)
        {
            previousAcknowledged = false;
            INetworkInterface device = _interface;
            if (device == null)
                return false;
            UdpEndpoint endpoint = BindUdp(IPv4.Any, DhcpClientPort);
            if (endpoint == null)
                return false;
            try
            {
                uint transaction = (uint)Random.Shared.Next();
                byte[] ack = null;
                if (previous != 0)
                {
                    ack = DhcpExchange(endpoint, transaction, DhcpRequest, previous, server: 0, DhcpAck, timeoutMilliseconds, orType: DhcpNak);
                    ack = ack != null && MessageType(ack) == DhcpAck ? ack : null;
                    previousAcknowledged = ack != null;
                    transaction++;
                }
                if (ack == null)
                {
                    byte[] offer = DhcpExchange(endpoint, transaction, DhcpDiscover, requested: 0, server: 0, DhcpOffer, timeoutMilliseconds);
                    if (offer == null)
                        return false;
                    uint offered = BinaryPrimitives.ReadUInt32BigEndian(offer.AsSpan(16));
                    ack = DhcpExchange(endpoint, transaction, DhcpRequest, offered, DhcpOption(offer, 54), DhcpAck, timeoutMilliseconds);
                    if (ack == null)
                        return false;
                }
                DhcpLease lease = ParseLease(ack);
                Enter();
                try
                {
                    if (_interface != device)
                        return false;                   // detached meanwhile: the lease is for an interface we no longer use
                    (Address, SubnetMask, Gateway, DnsServer) = (lease.Address, lease.SubnetMask, lease.Gateway, lease.DnsServer);
                    return true;
                }
                finally
                {
                    Leave();
                }
            }
            finally
            {
                Close(endpoint);
            }
        }

        /// <summary>Sends one message and waits for the reply of <paramref name="expectedType"/> (or <paramref name="orType"/>, when not 0).</summary>
        private byte[] DhcpExchange(UdpEndpoint endpoint, uint transaction, byte messageType, uint requested, uint server, byte expectedType,
                                    int timeoutMilliseconds, byte orType = 0)
        {
            var message = new byte[300];
            message[0] = 1;                                     // BOOTREQUEST
            message[1] = 1;                                     // Ethernet
            message[2] = 6;
            BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), transaction);
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(10), 0x8000);     // reply by broadcast
            _mac.CopyTo(message, 28);
            BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(236), 0x6382_5363);   // magic cookie
            int o = DhcpMinimum;
            message[o++] = 53; message[o++] = 1; message[o++] = messageType;
            if (requested != 0)
            {
                message[o++] = 50; message[o++] = 4;
                BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(o), requested);
                o += 4;
            }
            if (server != 0)
            {
                message[o++] = 54; message[o++] = 4;
                BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(o), server);
                o += 4;
            }
            message[o++] = 55; message[o++] = 3; message[o++] = 1; message[o++] = 3; message[o++] = 6;   // mask, router, DNS
            message[o] = 255;

            if (SendUdp(endpoint, IPv4.Broadcast, DhcpServerPort, message) != 0)
                return null;
            long deadline = Now + timeoutMilliseconds;
            var reply = new byte[1500];
            while (true)
            {
                int seen = endpoint.Version;
                int length = ReceiveUdp(endpoint, reply, peek: false, out _, out _, out _);
                if (length >= 0)
                {
                    if (length >= DhcpMinimum && reply[0] == 2 && BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4)) == transaction
                        && BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(236)) == 0x6382_5363
                        && FindDhcpOption(reply.AsSpan(0, length), 53, out int offset, out int optionLength) && optionLength >= 1
                        && (reply[offset] == expectedType || (orType != 0 && reply[offset] == orType)))
                        return reply.AsSpan(0, length).ToArray();
                    continue;
                }
                long remaining = deadline - Now;
                if (remaining <= 0 || !endpoint.WaitForChange(seen, (int)remaining))
                    return null;
            }
        }

        private static byte MessageType(ReadOnlySpan<byte> message)
            => FindDhcpOption(message, 53, out int offset, out int length) && length >= 1 ? message[offset] : (byte)0;

        internal static DhcpLease ParseLease(ReadOnlySpan<byte> ack)
            => new DhcpLease(BinaryPrimitives.ReadUInt32BigEndian(ack.Slice(16)), DhcpOption(ack, 1), DhcpOption(ack, 3), DhcpOption(ack, 6));

        /// <summary>The first 4 bytes of option <paramref name="code"/> as an address, or 0.</summary>
        private static uint DhcpOption(ReadOnlySpan<byte> message, byte code)
            => FindDhcpOption(message, code, out int offset, out int length) && length >= 4
                ? BinaryPrimitives.ReadUInt32BigEndian(message.Slice(offset))
                : 0;

        /// <summary>Finds option <paramref name="code"/> after the magic cookie; its data lies wholly inside <paramref name="message"/>.</summary>
        internal static bool FindDhcpOption(ReadOnlySpan<byte> message, byte code, out int offset, out int length)
        {
            for (int o = DhcpMinimum; o < message.Length && message[o] != 255;)
            {
                if (message[o] == 0)
                {
                    o++;
                    continue;
                }
                if (o + 2 > message.Length || o + 2 + message[o + 1] > message.Length)
                    break;
                if (message[o] == code)
                {
                    offset = o + 2;
                    length = message[o + 1];
                    return true;
                }
                o += 2 + message[o + 1];
            }
            offset = length = 0;
            return false;
        }
    }
}

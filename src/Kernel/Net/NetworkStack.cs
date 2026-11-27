using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using OsNet.Kernel.Drivers.Network;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Net
{
    /// <summary>
    /// A small IPv4 stack over <see cref="VirtioNet"/>: Ethernet II, ARP (RFC 826), IPv4 (RFC 791, no fragments, no
    /// options), ICMP echo (RFC 792, answered and sent), UDP (RFC 768), and a DHCP client (RFC 2131) for the address.
    /// Frames are processed by a receive thread woken by the device's receive interrupt (polling every 10 ms
    /// without one), and at once by callers waiting for a reply (<see cref="Poll"/>).
    /// </summary>
    internal static class NetworkStack
    {
        private const ushort EtherTypeIPv4 = 0x0800;
        private const ushort EtherTypeArp = 0x0806;
        private const byte ProtocolIcmp = 1;
        private const byte ProtocolUdp = 17;
        private const int EthernetHeader = 14;
        private const int IPv4Header = 20;
        private const int UdpHeader = 8;
        private const ushort DhcpClientPort = 68;
        private const ushort DhcpServerPort = 67;

        private static readonly byte[] Broadcast = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
        private static readonly Dictionary<uint, byte[]> s_arpCache = new Dictionary<uint, byte[]>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        private static readonly byte[] s_frame = new byte[1600];
        /// <summary>Frames sent to our own address, delivered by the next <see cref="Poll"/>.</summary>
        private static readonly Queue<byte[]> s_loopback = new Queue<byte[]>();

        /// <summary>Counts polls that handled frames; waiters sleep until it moves (<see cref="WaitForActivity"/>).</summary>
        private static int s_activity;
        private static readonly unsafe WaitQueue* s_activityWaiters = (WaitQueue*)Memory.NativeHeap.AllocateZeroed((ulong)sizeof(WaitQueue));
        private static readonly unsafe SpinLock* s_activityLock = (SpinLock*)Memory.NativeHeap.AllocateZeroed((ulong)sizeof(SpinLock));

        private static ushort s_nextIdentification = 1;
        private const ushort EchoIdentifier = 0x05E7;
        private static ushort s_echoReplySequence;
        private static bool s_echoReplied;
        private static byte[] s_dhcpReply;

        public static bool IsAvailable => VirtioNet.Device != null;
        public static uint Address { get; private set; }
        public static uint SubnetMask { get; private set; }
        public static uint Gateway { get; private set; }
        public static uint DnsServer { get; private set; }

        public static string Format(uint address)
        {
            var text = new System.Text.StringBuilder(15);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                uint part = (address >> shift) & 0xFF;
                if (part >= 100)
                    text.Append((char)('0' + part / 100));
                if (part >= 10)
                    text.Append((char)('0' + part / 10 % 10));
                text.Append((char)('0' + part % 10));
                if (shift != 0)
                    text.Append('.');
            }
            return text.ToString();
        }

        /// <summary>Configures the network in the background at boot (DHCP), so boot does not wait for it.</summary>
        public static unsafe void StartConfiguration()
        {
            if (IsAvailable)
                Scheduler.Create(&Configure, null, joinable: false);
        }

        private static unsafe void Configure(void* argument)
        {
            if (ConfigureByDhcp())
                Diagnostics.Log.WriteLine("net: " + Format(Address) + " via DHCP, gateway " + Format(Gateway));
            else
                Diagnostics.Log.WriteLine("net: no DHCP answer");
            // The receiver: handles frames as they arrive, answering ARP requests and pings, and drives TCP's timers.
            while (true)
            {
                Poll();
                if (VirtioNet.Device.ReceiveInterrupts)
                    VirtioNet.Device.Received.Wait(10);
                else
                    Scheduler.Sleep(10);
            }
        }

        /// <summary>Changes whenever a poll handles frames: read it before checking a condition, then wait on it.</summary>
        public static int Activity => System.Threading.Volatile.Read(ref s_activity);

        /// <summary>
        /// Sleeps until frames have been handled since <paramref name="seen"/> (an earlier <see cref="Activity"/>)
        /// or <paramref name="milliseconds"/> pass. A waiter that checked its condition after reading
        /// <see cref="Activity"/> cannot miss the change that satisfies it.
        /// </summary>
        public static unsafe void WaitForActivity(int seen, ulong milliseconds)
        {
            ulong flags = s_activityLock->Acquire();
            if (s_activity == seen)
                Scheduler.BlockWithTimeout(s_activityWaiters, s_activityLock, milliseconds, WaitKind.Io);
            s_activityLock->Release(flags);
        }

        private static unsafe void SignalActivity()
        {
            ulong flags = s_activityLock->Acquire();
            s_activity++;
            Scheduler.WakeAll(s_activityWaiters);
            s_activityLock->Release(flags);
        }

        /// <summary>A dotted-quad IPv4 address, or false.</summary>
        public static bool TryParse(string text, out uint address)
        {
            address = 0;
            string[] parts = text.Split('.');
            if (parts.Length != 4)
                return false;
            foreach (string part in parts)
            {
                if (part.Length == 0 || part.Length > 3)
                    return false;
                uint value = 0;
                foreach (char c in part)
                {
                    if (c < '0' || c > '9')
                        return false;
                    value = value * 10 + (uint)(c - '0');
                }
                if (value > 255)
                    return false;
                address = address << 8 | value;
            }
            return true;
        }

        // ---- DHCP ----

        /// <summary>Gets an address by DHCP (DISCOVER, OFFER, REQUEST, ACK). Returns false on timeout.</summary>
        public static bool ConfigureByDhcp(ulong timeoutMilliseconds = 3000)
        {
            if (!IsAvailable)
                return false;
            uint transaction = (uint)Tsc.NanosecondsSinceBoot;
            byte[] offer = DhcpExchange(transaction, messageType: 1, requested: 0, server: 0, expectedType: 2, timeoutMilliseconds);
            if (offer == null)
                return false;
            uint offered = BinaryPrimitives.ReadUInt32BigEndian(offer.AsSpan(16));
            uint server = DhcpOption(offer, 54);
            byte[] ack = DhcpExchange(transaction, messageType: 3, requested: offered, server, expectedType: 5, timeoutMilliseconds);
            if (ack == null)
                return false;
            Address = BinaryPrimitives.ReadUInt32BigEndian(ack.AsSpan(16));
            SubnetMask = DhcpOption(ack, 1);
            Gateway = DhcpOption(ack, 3);
            DnsServer = DhcpOption(ack, 6);
            return true;
        }

        private static byte[] DhcpExchange(uint transaction, byte messageType, uint requested, uint server, byte expectedType, ulong timeoutMilliseconds)
        {
            var message = new byte[300];
            message[0] = 1;                                     // BOOTREQUEST
            message[1] = 1;                                     // Ethernet
            message[2] = 6;
            BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), transaction);
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(10), 0x8000);     // reply by broadcast
            VirtioNet.Device.Mac.CopyTo(message, 28);
            BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(236), 0x6382_5363);   // magic cookie
            int o = 240;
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

            lock (s_lock)
                s_dhcpReply = null;
            SendUdp(0xFFFF_FFFF, DhcpClientPort, DhcpServerPort, message, source: 0, Broadcast);
            ulong deadline = Tsc.NanosecondsSinceBoot + timeoutMilliseconds * 1_000_000;
            while (Tsc.NanosecondsSinceBoot < deadline)
            {
                int seen = Activity;
                Poll();
                byte[] reply;
                lock (s_lock)
                    reply = s_dhcpReply;
                if (reply != null && reply.Length >= 240 && BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4)) == transaction
                    && DhcpMessageType(reply) == expectedType)
                    return reply;
                WaitForActivity(seen, 10);
            }
            return null;
        }

        private static byte DhcpMessageType(byte[] message)
            => FindDhcpOption(message, 53, out int offset, out int length) && length >= 1 ? message[offset] : (byte)0;

        /// <summary>The first 4 bytes of DHCP option <paramref name="code"/> as an address, or 0.</summary>
        private static uint DhcpOption(byte[] message, byte code)
            => FindDhcpOption(message, code, out int offset, out int length) && length >= 4
                ? BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(offset))
                : 0;

        /// <summary>Finds option <paramref name="code"/> after the magic cookie; its data lies wholly inside <paramref name="message"/>.</summary>
        private static bool FindDhcpOption(byte[] message, byte code, out int offset, out int length)
        {
            for (int o = 240; o < message.Length && message[o] != 255;)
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

        // ---- ICMP echo ----

        /// <summary>Sends one echo request; returns the round trip in milliseconds, or -1 on timeout.</summary>
        public static long Ping(uint destination, ushort sequence, ulong timeoutMilliseconds = 1000)
        {
            if (!IsAvailable || Address == 0)
                return -1;
            var echo = new byte[8 + 32];
            echo[0] = 8;                                        // echo request
            BinaryPrimitives.WriteUInt16BigEndian(echo.AsSpan(4), EchoIdentifier);
            BinaryPrimitives.WriteUInt16BigEndian(echo.AsSpan(6), sequence);
            for (int i = 8; i < echo.Length; i++)
                echo[i] = (byte)('a' + i % 26);
            BinaryPrimitives.WriteUInt16BigEndian(echo.AsSpan(2), Checksum(echo));
            lock (s_lock)
                s_echoReplied = false;
            ulong started = Tsc.NanosecondsSinceBoot;
            if (!SendIPv4(destination, ProtocolIcmp, echo))
                return -1;
            ulong deadline = started + timeoutMilliseconds * 1_000_000;
            while (Tsc.NanosecondsSinceBoot < deadline)
            {
                int seen = Activity;
                Poll();
                lock (s_lock)
                {
                    if (s_echoReplied && s_echoReplySequence == sequence)
                        return (long)((Tsc.NanosecondsSinceBoot - started) / 1_000_000);
                }
                WaitForActivity(seen, 10);
            }
            return -1;
        }

        // ---- sending ----

        private static void SendUdp(uint destination, ushort sourcePort, ushort destinationPort, ReadOnlySpan<byte> payload, uint source, byte[] destinationMac)
        {
            var datagram = new byte[UdpHeader + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(0), sourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), destinationPort);
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);
            payload.CopyTo(datagram.AsSpan(UdpHeader));          // checksum 0: not computed (allowed for IPv4)
            SendIPv4Frame(destinationMac, source, destination, ProtocolUdp, datagram);
        }

        internal static bool SendIPv4(uint destination, byte protocol, ReadOnlySpan<byte> payload)
        {
            if (destination == Address && Address != 0)
            {
                // Queued, not handled here: the receive path answers by sending, which would recurse.
                byte[] frame = BuildIPv4Frame(VirtioNet.Device.Mac, Address, destination, protocol, payload);
                lock (s_lock)
                    s_loopback.Enqueue(frame);
                VirtioNet.Device.Received.Set();            // the receiver delivers it
                return true;
            }
            uint nextHop = (destination & SubnetMask) == (Address & SubnetMask) ? destination : Gateway;
            byte[] mac = Resolve(nextHop);
            if (mac == null)
                return false;
            SendIPv4Frame(mac, Address, destination, protocol, payload);
            return true;
        }

        private static void SendIPv4Frame(byte[] destinationMac, uint source, uint destination, byte protocol, ReadOnlySpan<byte> payload)
            => VirtioNet.Device.Send(BuildIPv4Frame(destinationMac, source, destination, protocol, payload));

        private static byte[] BuildIPv4Frame(byte[] destinationMac, uint source, uint destination, byte protocol, ReadOnlySpan<byte> payload)
        {
            var frame = new byte[EthernetHeader + IPv4Header + payload.Length];
            WriteEthernet(frame, destinationMac, EtherTypeIPv4);
            Span<byte> ip = frame.AsSpan(EthernetHeader);
            ip[0] = 0x45;                                       // version 4, 5-word header
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(2), (ushort)(IPv4Header + payload.Length));
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(4), s_nextIdentification++);
            ip[8] = 64;                                         // TTL
            ip[9] = protocol;
            BinaryPrimitives.WriteUInt32BigEndian(ip.Slice(12), source);
            BinaryPrimitives.WriteUInt32BigEndian(ip.Slice(16), destination);
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(10), Checksum(ip.Slice(0, IPv4Header)));
            payload.CopyTo(ip.Slice(IPv4Header));
            return frame;
        }

        private static void WriteEthernet(byte[] frame, byte[] destination, ushort etherType)
        {
            destination.CopyTo(frame, 0);
            VirtioNet.Device.Mac.CopyTo(frame, 6);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12), etherType);
        }

        // ---- ARP ----

        /// <summary>The hardware address of <paramref name="address"/> on the local network, asking by ARP if needed.</summary>
        private static byte[] Resolve(uint address)
        {
            lock (s_lock)
            {
                if (s_arpCache.TryGetValue(address, out byte[] known))
                    return known;
            }
            for (int attempt = 0; attempt < 3; attempt++)
            {
                SendArp(operation: 1, Broadcast, targetMac: new byte[6], address);
                ulong deadline = Tsc.NanosecondsSinceBoot + 300_000_000;
                while (Tsc.NanosecondsSinceBoot < deadline)
                {
                    Poll();
                    lock (s_lock)
                    {
                        if (s_arpCache.TryGetValue(address, out byte[] found))
                            return found;
                    }
                    Scheduler.Yield();
                }
            }
            return null;
        }

        private static void SendArp(ushort operation, byte[] destinationMac, byte[] targetMac, uint targetAddress)
        {
            var frame = new byte[EthernetHeader + 28];
            WriteEthernet(frame, destinationMac, EtherTypeArp);
            Span<byte> arp = frame.AsSpan(EthernetHeader);
            BinaryPrimitives.WriteUInt16BigEndian(arp, 1);                      // Ethernet
            BinaryPrimitives.WriteUInt16BigEndian(arp.Slice(2), EtherTypeIPv4);
            arp[4] = 6;
            arp[5] = 4;
            BinaryPrimitives.WriteUInt16BigEndian(arp.Slice(6), operation);
            VirtioNet.Device.Mac.CopyTo(arp.Slice(8));
            BinaryPrimitives.WriteUInt32BigEndian(arp.Slice(14), Address);
            targetMac.CopyTo(arp.Slice(18));
            BinaryPrimitives.WriteUInt32BigEndian(arp.Slice(24), targetAddress);
            VirtioNet.Device.Send(frame);
        }

        // ---- receiving ----

        /// <summary>Processes every frame that has arrived: answers ARP requests and pings, records replies.</summary>
        public static void Poll()
        {
            if (!IsAvailable)
                return;
            // One consumer at a time: frames handled concurrently on several CPUs would reach TCP out of order.
            // A caller that finds another poller at work leaves the frames to it.
            if (!s_pollLock.TryEnter())
                return;
            try
            {
                PollLocked();
            }
            finally
            {
                s_pollLock.Exit();
            }
        }

        private static readonly System.Threading.Lock s_pollLock = new System.Threading.Lock();

        private static void PollLocked()
        {
            Tcp.Tick();
            int handled = 0;
            try
            {
                while (true)
                {
                    if (!HandleNextFrame())
                        return;
                    handled++;
                }
            }
            finally
            {
                if (handled != 0)
                    SignalActivity();
            }
        }

        /// <summary>Handles one waiting frame (loopback first); false if there was none.</summary>
        private static bool HandleNextFrame()
        {
            byte[] frame;
            int length;
            lock (s_lock)
            {
                if (s_loopback.TryDequeue(out frame))
                {
                    length = frame.Length;
                }
                else
                {
                    length = VirtioNet.Device.TryReceive(s_frame);
                    if (length == 0)
                        return false;
                    frame = s_frame.AsSpan(0, length).ToArray();
                }
            }
            if (length < EthernetHeader)
                return true;
            ushort etherType = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(12));
            if (etherType == EtherTypeArp && length >= EthernetHeader + 28)
                HandleArp(frame.AsSpan(EthernetHeader, 28));
            else if (etherType == EtherTypeIPv4 && length >= EthernetHeader + IPv4Header)
                HandleIPv4(frame.AsSpan(EthernetHeader, length - EthernetHeader));
            return true;
        }

        private static void HandleArp(ReadOnlySpan<byte> arp)
        {
            ushort operation = BinaryPrimitives.ReadUInt16BigEndian(arp.Slice(6));
            byte[] senderMac = arp.Slice(8, 6).ToArray();
            uint senderAddress = BinaryPrimitives.ReadUInt32BigEndian(arp.Slice(14));
            uint targetAddress = BinaryPrimitives.ReadUInt32BigEndian(arp.Slice(24));
            lock (s_lock)
                s_arpCache[senderAddress] = senderMac;
            if (operation == 1 && Address != 0 && targetAddress == Address)
                SendArp(operation: 2, senderMac, senderMac, senderAddress);
        }

        private static void HandleIPv4(ReadOnlySpan<byte> packet)
        {
            int headerLength = (packet[0] & 0xF) * 4;
            int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2));
            if ((packet[0] >> 4) != 4 || headerLength < IPv4Header || totalLength > packet.Length || totalLength < headerLength)
                return;
            byte protocol = packet[9];
            uint source = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12));
            ReadOnlySpan<byte> payload = packet.Slice(headerLength, totalLength - headerLength);
            if (protocol == ProtocolIcmp && payload.Length >= 8)
                HandleIcmp(source, payload);
            else if (protocol == ProtocolUdp && payload.Length >= UdpHeader)
                HandleUdp(source, payload);
            else if (protocol == Tcp.Protocol && payload.Length >= Tcp.HeaderBytes)
                Tcp.OnSegment(source, BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16)), payload);
        }

        private static void HandleIcmp(uint source, ReadOnlySpan<byte> icmp)
        {
            if (icmp[0] == 0 && BinaryPrimitives.ReadUInt16BigEndian(icmp.Slice(4)) == EchoIdentifier)
            {
                lock (s_lock)
                {
                    s_echoReplied = true;
                    s_echoReplySequence = BinaryPrimitives.ReadUInt16BigEndian(icmp.Slice(6));
                }
            }
            else if (icmp[0] == 8 && Address != 0)
            {
                byte[] reply = icmp.ToArray();
                reply[0] = 0;
                reply[2] = 0;
                reply[3] = 0;
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), Checksum(reply));
                SendIPv4(source, ProtocolIcmp, reply);
            }
        }

        private static void HandleUdp(uint source, ReadOnlySpan<byte> datagram)
        {
            ushort sourcePort = BinaryPrimitives.ReadUInt16BigEndian(datagram);
            ushort destinationPort = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(2));
            int length = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(4)), datagram.Length);
            if (length < UdpHeader)
                return;
            byte[] payload = datagram.Slice(UdpHeader, length - UdpHeader).ToArray();
            if (destinationPort == DhcpClientPort)
            {
                lock (s_lock)
                    s_dhcpReply = payload;
                return;
            }
            UdpEndpoint endpoint;
            lock (s_lock)
                s_udpEndpoints.TryGetValue(destinationPort, out endpoint);
            endpoint?.Deliver(source, sourcePort, payload);
        }

        // ---- UDP endpoints (sockets) ----

        private const ushort FirstEphemeralPort = 49152;
        private static readonly Dictionary<ushort, UdpEndpoint> s_udpEndpoints = new Dictionary<ushort, UdpEndpoint>();
        private static ushort s_nextEphemeralPort = FirstEphemeralPort;

        /// <summary>A bound UDP port: received datagrams queue here until read.</summary>
        public sealed class UdpEndpoint
        {
            private const int MaxQueued = 64;
            private readonly Queue<(uint Address, ushort Port, byte[] Data)> _received = new Queue<(uint, ushort, byte[])>();

            public UdpEndpoint(ushort port) => Port = port;

            public ushort Port { get; }

            /// <summary>Counts arrivals, so edge-triggered readiness (socket event ports) can tell new data from old.</summary>
            public int Arrivals { get; private set; }

            public void Deliver(uint address, ushort port, byte[] data)
            {
                lock (_received)
                {
                    if (_received.Count == MaxQueued)
                        return;                 // dropped, as UDP may
                    _received.Enqueue((address, port, data));
                    Arrivals++;
                }
            }

            /// <summary>Bytes in the next datagram, or 0 if none is queued.</summary>
            public int NextLength
            {
                get
                {
                    lock (_received)
                        return _received.Count == 0 ? 0 : _received.Peek().Data.Length;
                }
            }

            /// <summary>Takes the next datagram, waiting up to <paramref name="timeoutMilliseconds"/> (negative: forever; 0: not at all).</summary>
            public bool TryReceive(int timeoutMilliseconds, out uint address, out ushort port, out byte[] data)
            {
                ulong deadline = timeoutMilliseconds < 0 ? ulong.MaxValue : Tsc.NanosecondsSinceBoot + (ulong)timeoutMilliseconds * 1_000_000;
                while (true)
                {
                    int seen = Activity;
                    Poll();
                    lock (_received)
                    {
                        if (_received.Count != 0)
                        {
                            (address, port, data) = _received.Dequeue();
                            return true;
                        }
                    }
                    if (Tsc.NanosecondsSinceBoot >= deadline)
                    {
                        (address, port, data) = (0, 0, null);
                        return false;
                    }
                    WaitForActivity(seen, Math.Min(10, (deadline - Tsc.NanosecondsSinceBoot) / 1_000_000 + 1));
                }
            }
        }

        /// <summary>Binds a UDP port (0: a free ephemeral one). Null if the port is taken.</summary>
        public static UdpEndpoint BindUdp(ushort port)
        {
            lock (s_lock)
            {
                if (port == 0)
                {
                    for (int tries = 0; tries < 16384 && s_udpEndpoints.ContainsKey(s_nextEphemeralPort); tries++)
                        s_nextEphemeralPort = s_nextEphemeralPort == ushort.MaxValue ? FirstEphemeralPort : (ushort)(s_nextEphemeralPort + 1);
                    port = s_nextEphemeralPort++;
                    if (s_nextEphemeralPort == 0)
                        s_nextEphemeralPort = FirstEphemeralPort;
                }
                if (s_udpEndpoints.ContainsKey(port))
                    return null;
                var endpoint = new UdpEndpoint(port);
                s_udpEndpoints.Add(port, endpoint);
                return endpoint;
            }
        }

        public static void UnbindUdp(UdpEndpoint endpoint)
        {
            lock (s_lock)
                s_udpEndpoints.Remove(endpoint.Port);
        }

        /// <summary>Sends one UDP datagram from our address; false if the next hop does not answer ARP.</summary>
        public static bool SendUdpTo(uint destination, ushort sourcePort, ushort destinationPort, ReadOnlySpan<byte> payload)
        {
            if (!IsAvailable || Address == 0)
                return false;
            var datagram = new byte[UdpHeader + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(0), sourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), destinationPort);
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);
            payload.CopyTo(datagram.AsSpan(UdpHeader));
            return SendIPv4(destination, ProtocolUdp, datagram);
        }

        /// <summary>The Internet checksum (RFC 1071) of <paramref name="data"/>, continuing from <paramref name="sum"/>.</summary>
        internal static ushort Checksum(ReadOnlySpan<byte> data, uint sum = 0)
        {
            for (int i = 0; i + 1 < data.Length; i += 2)
                sum += (uint)(data[i] << 8 | data[i + 1]);
            if ((data.Length & 1) != 0)
                sum += (uint)(data[data.Length - 1] << 8);
            while (sum >> 16 != 0)
                sum = (sum & 0xFFFF) + (sum >> 16);
            return (ushort)~sum;
        }
    }
}

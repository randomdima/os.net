using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using OsNet.Devices;

namespace OsNet.Network
{
    /// <summary>
    /// The IPv4 stack (OS-Plan.md §3.6): Ethernet II, ARP (RFC 826), IPv4 (RFC 791: no options sent, fragments dropped),
    /// ICMP echo (RFC 792), UDP (RFC 768), TCP (RFC 9293) and a DHCP client (RFC 2131), over one Ethernet interface plus
    /// loopback. Received frames are handled on the interface's receive thread; callers wait on their endpoints, which
    /// the stack signals when they change.
    /// </summary>
    /// <remarks>
    /// One lock guards all protocol state. Every operation ends in <see cref="Leave"/>, which delivers what was sent to
    /// a local address, signals the endpoints that changed (outside the lock), sends the acknowledgments the operation
    /// owes, and re-arms the timer. Sending never blocks: a frame for a neighbour not yet resolved waits for its ARP
    /// reply in a queue, and a full transmit ring drops the frame (TCP retransmits it).
    /// </remarks>
    public sealed partial class NetworkStack : IFrameReceiver
    {
        private const ushort EtherTypeIPv4 = 0x0800;
        private const ushort EtherTypeArp = 0x0806;
        private const byte ProtocolIcmp = 1;
        private const byte ProtocolTcp = 6;
        private const byte ProtocolUdp = 17;
        private const int EthernetHeader = 14;
        private const int IPv4Header = 20;
        /// <summary>Room for the Ethernet and IPv4 headers in front of every datagram's payload.</summary>
        private const int Headroom = EthernetHeader + IPv4Header;
        /// <summary>Datagrams to a local address are not framed for a wire, so they may be larger.</summary>
        private const int LoopbackMtu = 16384 + 40;
        private const int ArpAttempts = 3;
        private const int ArpRetryMilliseconds = 1000;
        private const int ArpQueueLimit = 32;

        private static readonly byte[] BroadcastMac = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };

        private readonly Lock _lock = new Lock();
        private readonly TimeProvider _time;
        private readonly ITimer _timer;
        private long _timerArmed = long.MaxValue;
        private long _timerWanted = long.MaxValue;

        private INetworkInterface _interface;
        private readonly byte[] _mac = new byte[6];
        private int _mtu = 1500;
        /// <summary>Inside a batch of received frames: acknowledgments and signals wait for its <see cref="Flush"/>.</summary>
        private bool _inBatch;

        private readonly List<NetEndpoint> _signals = new List<NetEndpoint>();
        private readonly Queue<(byte[] Buffer, int Length)> _loopback = new Queue<(byte[], int)>();
        private readonly List<TcpConnection> _acksOwed = new List<TcpConnection>();

        private readonly Dictionary<uint, byte[]> _arpCache = new Dictionary<uint, byte[]>();
        private readonly Dictionary<uint, PendingResolution> _arpPending = new Dictionary<uint, PendingResolution>();
        private ushort _nextIdentification = 1;

        private sealed class PendingResolution
        {
            public readonly Queue<(byte[] Buffer, int Length)> Frames = new Queue<(byte[], int)>();
            public int Attempts;
            public long NextAttempt;
        }

        public NetworkStack(TimeProvider time = null)
        {
            _time = time ?? TimeProvider.System;
            _timer = _time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _isnSecret = NewSecret();
        }

        public bool HasInterface => _interface != null;
        public uint Address { get; private set; }
        public uint SubnetMask { get; private set; }
        public uint Gateway { get; private set; }
        public uint DnsServer { get; private set; }
        public ReadOnlySpan<byte> MacAddress => _mac;

        /// <summary>The interface's MTU (1500 before one is attached).</summary>
        public int Mtu => _mtu;

        /// <summary>The loopback's MTU, as the stack sends to its own addresses.</summary>
        public static int LoopbackMaximum => LoopbackMtu;

        /// <summary>Frames dropped because the interface's transmit ring was full, or because ARP got no answer.</summary>
        public long Dropped { get; private set; }

        /// <summary>What TCP saw and did since boot, over every connection; read without the lock, so a snapshot may be torn.</summary>
        public TcpCounters Tcp { get; } = new TcpCounters();

        /// <summary>The interface's own counters (its driver's and the hardware's), or none; may ask the device, so slow.</summary>
        public IReadOnlyList<KeyValuePair<string, long>> InterfaceCounters()
            => _interface is INetworkCounters counters ? counters.ReadCounters() : [];

        /// <summary>Milliseconds on the stack's clock.</summary>
        internal long Now
        {
            get
            {
                long ticks = _time.GetTimestamp();
                long frequency = _time.TimestampFrequency;
                return ticks / frequency * 1000 + ticks % frequency * 1000 / frequency;
            }
        }

        /// <summary>Takes <paramref name="device"/> as the stack's interface; its frames start arriving at once.</summary>
        public void Attach(INetworkInterface device)
        {
            Enter();
            try
            {
                _interface = device;
                device.MacAddress.CopyTo(_mac);
                _mtu = device.Mtu;
            }
            finally
            {
                Leave();
            }
            device.Start(this);
        }

        /// <summary>Stops using <paramref name="device"/>; the configuration goes with it.</summary>
        public void Detach(INetworkInterface device)
        {
            device.Start(null);
            Enter();
            try
            {
                if (_interface != device)
                    return;
                _interface = null;
                _inBatch = false;
                Address = SubnetMask = Gateway = DnsServer = 0;
                _arpCache.Clear();
                foreach (PendingResolution pending in _arpPending.Values)
                    DropAll(pending.Frames);
                _arpPending.Clear();
            }
            finally
            {
                Leave();
            }
        }

        public void Configure(uint address, uint subnetMask, uint gateway, uint dnsServer)
        {
            Enter();
            try
            {
                Address = address;
                SubnetMask = subnetMask;
                Gateway = gateway;
                DnsServer = dnsServer;
            }
            finally
            {
                Leave();
            }
        }

        // ---- the lock and the work every operation finishes with ----

        private void Enter() => _lock.Enter();

        private void Leave()
        {
            try
            {
                while (true)
                {
                    while (_loopback.TryDequeue(out (byte[] Buffer, int Length) frame))
                    {
                        HandleFrame(frame.Buffer.AsSpan(0, frame.Length), local: true);
                        ArrayPool<byte>.Shared.Return(frame.Buffer);
                    }
                    if (_inBatch)
                        break;
                    if (_signals.Count != 0)
                    {
                        // Waiters first: they run while this thread sends the acknowledgments.
                        NetEndpoint[] signals = _signals.ToArray();
                        _signals.Clear();
                        foreach (NetEndpoint endpoint in signals)
                            endpoint.SignalPending = false;
                        _lock.Exit();
                        try
                        {
                            foreach (NetEndpoint endpoint in signals)
                                endpoint.Wake();
                        }
                        finally
                        {
                            _lock.Enter();
                        }
                        continue;
                    }
                    if (_acksOwed.Count == 0)
                        break;
                    SendOwedAcknowledgments();
                }
                if (_timerWanted < _timerArmed)
                {
                    _timerArmed = _timerWanted;
                    _timer.Change(TimeSpan.FromMilliseconds(Math.Max(_timerArmed - Now, 0)), Timeout.InfiniteTimeSpan);
                }
            }
            finally
            {
                _lock.Exit();
            }
        }

        /// <summary>Queues <paramref name="endpoint"/> to be signalled when the operation ends.</summary>
        private void Changed(NetEndpoint endpoint)
        {
            if (endpoint.SignalPending)
                return;
            endpoint.SignalPending = true;
            _signals.Add(endpoint);
        }

        /// <summary>Asks for the timer by <paramref name="deadline"/> (stack milliseconds).</summary>
        private void Schedule(long deadline)
        {
            if (deadline < _timerWanted)
                _timerWanted = deadline;
        }

        private void OnTimer()
        {
            Enter();
            try
            {
                long now = Now;
                _timerArmed = _timerWanted = long.MaxValue;
                RetryResolutions(now);
                TcpTimers(now);
            }
            finally
            {
                Leave();
            }
        }

        // ---- receiving (the interface's thread) ----

        void IFrameReceiver.Receive(ReadOnlySpan<byte> frame)
        {
            if (ReceiveStalled())
                return;
            Enter();
            try
            {
                _inBatch = true;
                HandleFrame(frame, local: false);
            }
            finally
            {
                Leave();
            }
        }

        void IFrameReceiver.Flush()
        {
            Enter();
            _inBatch = false;
            Leave();
        }

        /// <param name="local">Sent by this stack to itself: already checked, so checksums are neither set nor verified.</param>
        private void HandleFrame(ReadOnlySpan<byte> frame, bool local)
        {
            if (frame.Length < EthernetHeader)
                return;
            ReadOnlySpan<byte> destination = frame.Slice(0, 6);
            if (!local && !destination.SequenceEqual(_mac) && !destination.SequenceEqual(BroadcastMac))
                return;
            ushort etherType = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(12));
            if (etherType == EtherTypeArp && !local)
                HandleArp(frame.Slice(EthernetHeader));
            else if (etherType == EtherTypeIPv4)
                HandleIPv4(frame.Slice(EthernetHeader), local);
        }

        private void HandleIPv4(ReadOnlySpan<byte> packet, bool local)
        {
            if (packet.Length < IPv4Header)
                return;
            int headerLength = (packet[0] & 0xF) * 4;
            int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2));
            if (packet[0] >> 4 != 4 || headerLength < IPv4Header || totalLength > packet.Length || totalLength < headerLength)
                return;
            if (!local && IPv4.Checksum(packet.Slice(0, headerLength)) != 0)
                return;
            if ((BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6)) & 0x3FFF) != 0)
                return;                                 // a fragment (MF or an offset): not reassembled
            uint source = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12));
            uint destination = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16));
            if (!local && !AcceptsFromWire(destination))
                return;
            ReadOnlySpan<byte> payload = packet.Slice(headerLength, totalLength - headerLength);
            switch (packet[9])
            {
                case ProtocolIcmp:
                    HandleIcmp(source, destination, payload, local);
                    break;
                case ProtocolUdp:
                    HandleUdp(source, destination, payload, local);
                    break;
                case ProtocolTcp:
                    HandleTcp(source, destination, payload, local);
                    break;
            }
        }

        /// <summary>Ours, a broadcast, or anything while unconfigured (DHCP's replies).</summary>
        private bool AcceptsFromWire(uint destination)
            => Address == 0 || destination == Address || destination == IPv4.Broadcast
               || (SubnetMask != 0 && destination == (Address | ~SubnetMask));

        // ---- sending ----

        /// <summary>A buffer for a datagram of <paramref name="payloadLength"/> bytes, which start at <see cref="Headroom"/>.</summary>
        private static byte[] RentFrame(int payloadLength)
        {
            byte[] frame = ArrayPool<byte>.Shared.Rent(Headroom + payloadLength);
            frame.AsSpan(0, Headroom).Clear();
            return frame;
        }

        /// <summary>Whether a datagram to <paramref name="destination"/> stays inside this stack.</summary>
        private bool IsLocal(uint destination) => IPv4.IsLoopback(destination) || (destination == Address && Address != 0);

        /// <summary>The source address for datagrams to <paramref name="destination"/>.</summary>
        private uint SourceFor(uint destination) => IPv4.IsLoopback(destination) ? IPv4.Loopback : Address;

        /// <summary>The largest datagram towards <paramref name="destination"/>.</summary>
        private int MtuFor(uint destination) => IsLocal(destination) ? LoopbackMtu : _mtu;

        /// <summary>
        /// Completes the IPv4 header in front of the payload and sends the datagram: to this stack, to the interface, or
        /// into the queue of a neighbour being resolved. Takes ownership of <paramref name="frame"/>.
        /// </summary>
        /// <returns>False if there is no route (it is dropped).</returns>
        private bool SendIPv4(byte[] frame, int payloadLength, uint source, uint destination, byte protocol)
        {
            Span<byte> ip = frame.AsSpan(EthernetHeader, IPv4Header);
            ip[0] = 0x45;                                       // version 4, 5-word header
            ip[1] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(2), (ushort)(IPv4Header + payloadLength));
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(4), _nextIdentification++);
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(6), 0x4000);     // don't fragment
            ip[8] = 64;
            ip[9] = protocol;
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(10), 0);
            BinaryPrimitives.WriteUInt32BigEndian(ip.Slice(12), source);
            BinaryPrimitives.WriteUInt32BigEndian(ip.Slice(16), destination);
            int length = Headroom + payloadLength;
            if (IsLocal(destination))
            {
                WriteEthernet(frame, _mac, EtherTypeIPv4);
                _loopback.Enqueue((frame, length));
                return true;
            }
            BinaryPrimitives.WriteUInt16BigEndian(ip.Slice(10), IPv4.Checksum(ip));
            if (_interface == null)
                return Drop(frame);
            if (destination == IPv4.Broadcast || (SubnetMask != 0 && destination == (Address | ~SubnetMask)))
                return Transmit(frame, length, BroadcastMac);
            uint nextHop = SubnetMask != 0 && (destination & SubnetMask) == (Address & SubnetMask) ? destination : Gateway;
            if (nextHop == 0)
                return Drop(frame);
            if (_arpCache.TryGetValue(nextHop, out byte[] mac))
                return Transmit(frame, length, mac);
            Resolve(nextHop, frame, length);
            return true;
        }

        private bool Transmit(byte[] frame, int length, byte[] destinationMac)
        {
            WriteEthernet(frame, destinationMac, EtherTypeIPv4);
            if (!_interface.Send(frame.AsSpan(0, length)))
                Dropped++;
            ArrayPool<byte>.Shared.Return(frame);
            return true;
        }

        private bool Drop(byte[] frame)
        {
            Dropped++;
            ArrayPool<byte>.Shared.Return(frame);
            return false;
        }

        private void DropAll(Queue<(byte[] Buffer, int Length)> frames)
        {
            while (frames.TryDequeue(out (byte[] Buffer, int Length) frame))
                Drop(frame.Buffer);
        }

        private void WriteEthernet(Span<byte> frame, ReadOnlySpan<byte> destination, ushort etherType)
        {
            destination.CopyTo(frame);
            _mac.CopyTo(frame.Slice(6));
            BinaryPrimitives.WriteUInt16BigEndian(frame.Slice(12), etherType);
        }

        // ---- ARP ----

        /// <summary>Queues a frame for <paramref name="address"/> and asks who has it, unless a request is out already.</summary>
        private void Resolve(uint address, byte[] frame, int length)
        {
            if (!_arpPending.TryGetValue(address, out PendingResolution pending))
            {
                pending = new PendingResolution();
                _arpPending.Add(address, pending);
                SendArpRequest(address, pending);
            }
            if (pending.Frames.Count == ArpQueueLimit)
                Drop(pending.Frames.Dequeue().Buffer);
            pending.Frames.Enqueue((frame, length));
        }

        private void SendArpRequest(uint address, PendingResolution pending)
        {
            pending.Attempts++;
            pending.NextAttempt = Now + ArpRetryMilliseconds;
            Schedule(pending.NextAttempt);
            SendArp(operation: 1, BroadcastMac, new byte[6], address);
        }

        private void RetryResolutions(long now)
        {
            List<uint> failed = null;
            foreach ((uint address, PendingResolution pending) in _arpPending)
            {
                if (now < pending.NextAttempt)
                {
                    Schedule(pending.NextAttempt);
                    continue;
                }
                if (pending.Attempts < ArpAttempts)
                {
                    SendArpRequest(address, pending);
                    continue;
                }
                DropAll(pending.Frames);
                (failed ??= new List<uint>()).Add(address);
            }
            if (failed != null)
            {
                foreach (uint address in failed)
                    _arpPending.Remove(address);
            }
        }

        private void HandleArp(ReadOnlySpan<byte> arp)
        {
            if (arp.Length < 28 || BinaryPrimitives.ReadUInt16BigEndian(arp) != 1 || BinaryPrimitives.ReadUInt16BigEndian(arp.Slice(2)) != EtherTypeIPv4)
                return;
            ushort operation = BinaryPrimitives.ReadUInt16BigEndian(arp.Slice(6));
            byte[] senderMac = arp.Slice(8, 6).ToArray();
            uint senderAddress = BinaryPrimitives.ReadUInt32BigEndian(arp.Slice(14));
            uint targetAddress = BinaryPrimitives.ReadUInt32BigEndian(arp.Slice(24));
            if (operation == 2 && senderAddress != 0 && senderAddress == Gateway && Address != 0 && targetAddress == Address)
                GatewayAnswered();
            if (senderAddress != 0)
            {
                _arpCache[senderAddress] = senderMac;
                if (_arpPending.Remove(senderAddress, out PendingResolution pending))
                {
                    while (pending.Frames.TryDequeue(out (byte[] Buffer, int Length) frame))
                        Transmit(frame.Buffer, frame.Length, senderMac);
                }
            }
            if (operation == 1 && Address != 0 && targetAddress == Address)
                SendArp(operation: 2, senderMac, senderMac, senderAddress);
        }

        private void SendArp(ushort operation, byte[] destinationMac, byte[] targetMac, uint targetAddress)
        {
            if (_interface == null)
                return;
            Span<byte> frame = stackalloc byte[EthernetHeader + 28];
            WriteEthernet(frame, destinationMac, EtherTypeArp);
            Span<byte> arp = frame.Slice(EthernetHeader);
            BinaryPrimitives.WriteUInt16BigEndian(arp, 1);                      // Ethernet
            BinaryPrimitives.WriteUInt16BigEndian(arp.Slice(2), EtherTypeIPv4);
            arp[4] = 6;
            arp[5] = 4;
            BinaryPrimitives.WriteUInt16BigEndian(arp.Slice(6), operation);
            _mac.CopyTo(arp.Slice(8));
            BinaryPrimitives.WriteUInt32BigEndian(arp.Slice(14), Address);
            targetMac.CopyTo(arp.Slice(18));
            BinaryPrimitives.WriteUInt32BigEndian(arp.Slice(24), targetAddress);
            if (!_interface.Send(frame))
                Dropped++;
        }
    }
}

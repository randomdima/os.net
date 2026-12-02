using System.Buffers.Binary;
using OsNet.Devices;
using OsNet.Network;

namespace OsNet.Kernel.HostTests;

/// <summary>A clock that moves only when told; timers fire from <see cref="Advance"/>, on the caller's thread.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly List<ManualTimer> _timers = new();
    private long _now = 1_000_000;

    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    public void Advance(long milliseconds)
    {
        long end = _now + milliseconds;
        while (true)
        {
            ManualTimer next = _timers.Where(t => t.Due <= end).MinBy(t => t.Due);
            if (next == null)
                break;
            _now = Math.Max(_now, next.Due);
            next.Due = long.MaxValue;
            next.Callback(next.State);
        }
        _now = end;
    }

    internal sealed class ManualTimer(ManualTime time, TimerCallback callback, object state) : ITimer
    {
        public long Due = long.MaxValue;
        public TimerCallback Callback => callback;
        public object State => state;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : time._now + (long)dueTime.TotalMilliseconds;
            return true;
        }

        public void Dispose() => Due = long.MaxValue;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// Two interfaces joined by a cable that can lose, reorder and corrupt frames. Frames wait on the cable until
/// <see cref="Deliver"/>, so neither stack is re-entered from inside the other's send.
/// </summary>
internal sealed class Cable
{
    private readonly Random _random = new(1234);
    public double Loss;
    public double Reorder;
    /// <summary>Flips a byte in frames this predicate picks.</summary>
    public Func<byte[], bool> Corrupt;
    public readonly End A;
    public readonly End B;

    public Cable()
    {
        A = new End(this, 0x0A);
        B = new End(this, 0x0B);
        A.Peer = B;
        B.Peer = A;
    }

    /// <summary>Hands every frame on the cable to its receiver; returns how many arrived.</summary>
    public int Deliver()
    {
        int delivered = A.DeliverInbox() + B.DeliverInbox();
        return delivered;
    }

    internal sealed class End(Cable cable, byte id) : INetworkInterface
    {
        private readonly byte[] _mac = { 0x02, 0, 0, 0, 0, id };
        private readonly List<byte[]> _inbox = new();
        private IFrameReceiver _receiver;
        public End Peer;
        public int Sent;

        public ReadOnlySpan<byte> MacAddress => _mac;
        public int Mtu => 1500;
        public void Start(IFrameReceiver receiver) => _receiver = receiver;

        public bool Send(ReadOnlySpan<byte> frame)
        {
            Sent++;
            if (cable._random.NextDouble() < cable.Loss)
                return true;
            byte[] copy = frame.ToArray();
            if (cable.Corrupt != null && cable.Corrupt(copy))
                copy[^1] ^= 0x5A;
            if (Peer._inbox.Count != 0 && cable._random.NextDouble() < cable.Reorder)
                Peer._inbox.Insert(cable._random.Next(Peer._inbox.Count), copy);
            else
                Peer._inbox.Add(copy);
            return true;
        }

        public int DeliverInbox()
        {
            byte[][] frames = _inbox.ToArray();
            _inbox.Clear();
            foreach (byte[] frame in frames)
                _receiver?.Receive(frame);
            if (frames.Length != 0)
                _receiver?.Flush();
            return frames.Length;
        }
    }
}

public sealed class NetworkTests
{
    private const uint AddressA = 0x0A00_0001;
    private const uint AddressB = 0x0A00_0002;
    private const uint Mask = 0xFFFF_FF00;

    private readonly ManualTime _time = new();
    private readonly Cable _cable = new();
    private readonly NetworkStack _a;
    private readonly NetworkStack _b;

    public NetworkTests()
    {
        _a = new NetworkStack(_time);
        _b = new NetworkStack(_time);
        _a.Attach(_cable.A);
        _b.Attach(_cable.B);
        _a.Configure(AddressA, Mask, 0, 0);
        _b.Configure(AddressB, Mask, 0, 0);
    }

    /// <summary>Delivers frames until the cable is quiet, then lets time pass; until <paramref name="done"/> or the time is up.</summary>
    private void RunUntil(Func<bool> done, long maxMilliseconds = 600_000, long step = 50)
    {
        for (long waited = 0; !done(); )
        {
            if (_cable.Deliver() != 0)
                continue;
            Assert.True(waited < maxMilliseconds, "timed out");
            _time.Advance(step);
            waited += step;
        }
    }

    private (TcpConnection Client, TcpConnection Server) Connect(ushort port = 80)
    {
        TcpListener listener = _b.Listen(port, 4);
        TcpConnection client = _a.Connect(AddressB, port, out int error)!;
        Assert.Equal(0, error);
        TcpConnection server = null;
        RunUntil(() => (server ??= _b.Accept(listener)) != null && client.State == TcpState.Established);
        _b.Close(listener);
        return (client, server!);
    }

    private static byte[] Pattern(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Moves <paramref name="data"/> from one end to the other, writing and reading as space and data allow.</summary>
    private byte[] Transfer(NetworkStack sender, TcpConnection from, NetworkStack receiver, TcpConnection to, byte[] data, long maxMilliseconds = 600_000)
    {
        int sent = 0;
        var received = new MemoryStream();
        var buffer = new byte[8192];
        RunUntil(() =>
        {
            if (sent < data.Length)
            {
                int accepted = sender.Send(from, data.AsSpan(sent));
                Assert.True(accepted >= 0, $"send failed: {accepted}");
                sent += accepted;
            }
            int read;
            while ((read = receiver.Receive(to, buffer)) > 0)
                received.Write(buffer, 0, read);
            return received.Length == data.Length;
        }, maxMilliseconds);
        return received.ToArray();
    }

    [Fact]
    public void TcpTransfersBothWays()
    {
        (TcpConnection client, TcpConnection server) = Connect();
        byte[] request = Pattern(1024 * 1024, 1);
        Assert.Equal(request, Transfer(_a, client, _b, server, request));
        byte[] response = Pattern(300 * 1024, 2);
        Assert.Equal(response, Transfer(_b, server, _a, client, response));
        Assert.Equal(AddressB, client.RemoteAddress);
        Assert.Equal(AddressA, server.RemoteAddress);
        Assert.True(_b.Tcp.DataSegmentsIn >= request.Length / 1460);
        Assert.Equal((0L, 0L, 0L, 0L, 0L), (_b.Tcp.OutOfOrderIn, _b.Tcp.DuplicateIn, _a.Tcp.OutOfOrderIn, _a.Tcp.DuplicateIn, _b.Tcp.BeyondWindowBytesIn));
        Assert.Equal((0L, 0L, 0L, 0L), (_a.Tcp.TimeoutRetransmits, _a.Tcp.FastRetransmits, _a.Tcp.PausesIn, _b.Tcp.PausesIn));
    }

    /// <summary>A sender that goes quiet with the window open counts as a pause of the sender at the receiver.</summary>
    [Fact]
    public void TcpCountsTheSendersPauses()
    {
        (TcpConnection client, TcpConnection server) = Connect();
        Transfer(_a, client, _b, server, Pattern(4000, 6));
        _time.Advance(TcpCounters.PauseMilliseconds + 50);
        Transfer(_a, client, _b, server, Pattern(1000, 7));
        Assert.Equal(1, _b.Tcp.PausesIn);
        Assert.True(_b.Tcp.PausedMilliseconds >= TcpCounters.PauseMilliseconds);
        Assert.Equal(0, _b.Tcp.ClosedWindowsOut);
    }

    [Fact]
    public void TcpRecoversFromLossAndReordering()
    {
        (TcpConnection client, TcpConnection server) = Connect();
        _cable.Loss = 0.08;
        _cable.Reorder = 0.1;
        byte[] data = Pattern(256 * 1024, 3);
        Assert.Equal(data, Transfer(_a, client, _b, server, data));
        byte[] back = Pattern(64 * 1024, 4);
        Assert.Equal(back, Transfer(_b, server, _a, client, back));
        Assert.Equal(0, client.Error);
        Assert.True(_b.Tcp.OutOfOrderIn > 0, "the losses left gaps");
        Assert.True(_a.Tcp.TimeoutRetransmits + _a.Tcp.FastRetransmits > 0);
    }

    [Fact]
    public void TcpConnectsDespiteLostHandshakeSegments()
    {
        _cable.Loss = 0.3;
        (TcpConnection client, TcpConnection server) = Connect();
        Assert.Equal(TcpState.Established, client.State);
        Assert.Equal(TcpState.Established, server.State);
    }

    /// <summary>Corrupted segments fail their checksum and are dropped; retransmission still delivers the data intact.</summary>
    [Fact]
    public void TcpDropsCorruptedSegments()
    {
        (TcpConnection client, TcpConnection server) = Connect();
        int corrupted = 0;
        var random = new Random(99);
        _cable.Corrupt = frame => frame.Length > 100 && random.NextDouble() < 0.2 && ++corrupted > 0;
        byte[] data = Pattern(64 * 1024, 5);
        Assert.Equal(data, Transfer(_a, client, _b, server, data));
        Assert.True(corrupted > 4);
        Assert.True(_b.Tcp.ChecksumErrors + _a.Tcp.ChecksumErrors >= corrupted);
    }

    /// <summary>A peer that stops reading closes its window: our probes keep the connection alive however long (C18).</summary>
    [Fact]
    public void ZeroWindowProbesKeepTheConnection()
    {
        (TcpConnection client, TcpConnection server) = Connect();
        byte[] data = Pattern(400 * 1024, 6);
        int sent = 0;
        for (int i = 0; i < 200; i++)
        {
            sent += _a.Send(client, data.AsSpan(sent));
            _cable.Deliver();
            _time.Advance(10);
        }
        Assert.True(server.Available == TcpConnection.ReceiveBufferBytes, "the window is full");
        Assert.True(_b.Tcp.ClosedWindowsOut > 0);
        _time.Advance(10 * 60_000);
        _cable.Deliver();
        for (int i = 0; i < 100; i++)
        {
            _time.Advance(5_000);
            _cable.Deliver();
        }
        Assert.Equal(TcpState.Established, client.State);
        Assert.Equal(0, client.Error);
        var received = new MemoryStream();
        var buffer = new byte[16384];
        RunUntil(() =>
        {
            if (sent < data.Length)
                sent += _a.Send(client, data.AsSpan(sent));
            int read;
            while ((read = _b.Receive(server, buffer)) > 0)
                received.Write(buffer, 0, read);
            return received.Length == data.Length;
        });
        Assert.Equal(data, received.ToArray());
    }

    /// <summary>Orderly close: FIN-WAIT-2 and TIME-WAIT end on their timers (C19), and the peer sees end of stream.</summary>
    [Fact]
    public void CloseRunsThroughTimeWait()
    {
        (TcpConnection client, TcpConnection server) = Connect();
        _a.Close(client);
        RunUntil(() => server.IsAtEnd && client.State == TcpState.FinWait2);
        Assert.Equal(0, _b.Receive(server, new byte[16]));
        _b.Close(server);
        RunUntil(() => client.State == TcpState.TimeWait && server.State == TcpState.Closed);
        _time.Advance(11_000);
        Assert.Equal(TcpState.Closed, client.State);
    }

    /// <summary>An orphaned connection whose peer never sends its FIN does not stay in FIN-WAIT-2 forever (C19).</summary>
    [Fact]
    public void OrphanedFinWait2TimesOut()
    {
        (TcpConnection client, TcpConnection server) = Connect();
        _a.Close(client);
        RunUntil(() => client.State == TcpState.FinWait2);
        _time.Advance(61_000);
        Assert.Equal(TcpState.Closed, client.State);
        Assert.Equal(TcpState.CloseWait, server.State);
    }

    [Fact]
    public void ConnectingToAClosedPortIsRefused()
    {
        TcpConnection client = _a.Connect(AddressB, 81, out _)!;
        RunUntil(() => client.State == TcpState.Closed);
        Assert.Equal(Errno.ECONNREFUSED, client.Error);
    }

    [Fact]
    public void UnansweredConnectTimesOut()
    {
        _cable.Loss = 1;
        TcpConnection client = _a.Connect(AddressB, 80, out _)!;
        RunUntil(() => client.State == TcpState.Closed, maxMilliseconds: 600_000, step: 1000);
        Assert.Equal(Errno.ETIMEDOUT, client.Error);
    }

    [Fact]
    public void LoopbackTcpWithinOneStack()
    {
        TcpListener listener = _a.Listen(0, 1);
        TcpConnection client = _a.Connect(IPv4.Loopback, listener.LocalPort, out _)!;
        TcpConnection server = _a.Accept(listener)!;
        Assert.Equal(TcpState.Established, client.State);
        byte[] data = Pattern(200 * 1024, 7);
        Assert.Equal(data, Transfer(_a, client, _a, server, data));
        Assert.Equal(IPv4.Loopback, server.RemoteAddress);
        Assert.Equal(0, _cable.A.Sent);
    }

    /// <summary>A datagram peek copies without taking (C29); a short buffer truncates.</summary>
    [Fact]
    public void UdpPeeksAndTruncates()
    {
        UdpEndpoint receiver = _b.BindUdp(IPv4.Any, 5000)!;
        UdpEndpoint sender = _a.BindUdp(IPv4.Any, 0)!;
        Assert.Equal(0, _a.SendUdp(sender, AddressB, 5000, "hello, peek"u8));
        RunUntil(() => _b.NextDatagramLength(receiver) != 0);
        var buffer = new byte[64];
        Assert.Equal(11, _b.ReceiveUdp(receiver, buffer, peek: true, out uint from, out ushort port, out _));
        Assert.Equal(AddressA, from);
        Assert.Equal(sender.Port, port);
        Assert.Equal(11, _b.NextDatagramLength(receiver));
        Assert.Equal(5, _b.ReceiveUdp(receiver, buffer.AsSpan(0, 5), peek: false, out _, out _, out int whole));
        Assert.Equal(11, whole);
        Assert.Equal(-1, _b.ReceiveUdp(receiver, buffer, peek: false, out _, out _, out _));
        Assert.Null(_b.BindUdp(IPv4.Any, 5000));
    }

    [Fact]
    public void UdpDropsBadChecksums()
    {
        UdpEndpoint receiver = _b.BindUdp(IPv4.Any, 5000)!;
        UdpEndpoint sender = _a.BindUdp(IPv4.Any, 0)!;
        _cable.Corrupt = _ => true;
        _a.SendUdp(sender, AddressB, 5000, "corrupted"u8);
        _cable.Deliver();
        Assert.Equal(0, _b.NextDatagramLength(receiver));
    }

    /// <summary>The first send to a new neighbour waits for ARP without blocking, then goes out in order.</summary>
    [Fact]
    public void ArpQueuesUntilResolved()
    {
        UdpEndpoint receiver = _b.BindUdp(IPv4.Any, 5000)!;
        UdpEndpoint sender = _a.BindUdp(IPv4.Any, 0)!;
        for (int i = 0; i < 3; i++)
            Assert.Equal(0, _a.SendUdp(sender, AddressB, 5000, new[] { (byte)i }));
        Assert.Equal(1, _cable.A.Sent);         // the ARP request only
        RunUntil(() => _b.NextDatagramLength(receiver) != 0 && _cable.Deliver() == 0);
        var buffer = new byte[4];
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(1, _b.ReceiveUdp(receiver, buffer, peek: false, out _, out _, out _));
            Assert.Equal(i, buffer[0]);
        }
    }

    [Fact]
    public void ArpGivesUpOnSilence()
    {
        _cable.Loss = 1;
        UdpEndpoint sender = _a.BindUdp(IPv4.Any, 0)!;
        _a.SendUdp(sender, AddressB, 5000, "lost"u8);
        _time.Advance(5_000);
        Assert.Equal(3, _cable.A.Sent);
        Assert.True(_a.Dropped >= 1);
    }

    [Fact]
    public async Task WaitersWakeOnArrival()
    {
        UdpEndpoint receiver = _b.BindUdp(IPv4.Any, 5000)!;
        UdpEndpoint sender = _a.BindUdp(IPv4.Any, 0)!;
        int seen = receiver.Version;
        var waiter = Task.Run(() => receiver.WaitForChange(seen, 10_000));
        _a.SendUdp(sender, AddressB, 5000, "wake"u8);
        while (!waiter.IsCompleted)
        {
            _cable.Deliver();
            await Task.Delay(1);
        }
        Assert.True(await waiter);
        Assert.False(receiver.WaitForChange(receiver.Version, 10));
    }

    [Fact]
    public void Formats()
    {
        Assert.True(IPv4.TryParse("10.0.2.15", out uint address));
        Assert.Equal(0x0A00_020Fu, address);
        Assert.Equal("10.0.2.15", IPv4.Format(address));
        Assert.False(IPv4.TryParse("10.0.2", out _));
        Assert.False(IPv4.TryParse("10.0.2.256", out _));
        Assert.False(IPv4.TryParse("1.2.3.4.5", out _));
    }
}

public sealed class DnsTests
{
    private static byte[] Name(string name)
        => name.Split('.').SelectMany(label => new[] { (byte)label.Length }.Concat(System.Text.Encoding.ASCII.GetBytes(label))).Append((byte)0).ToArray();

    /// <summary>A reply to a query for <paramref name="question"/> carrying <paramref name="records"/> (owner, type, data).</summary>
    private static byte[] Reply(string question, int responseCode, params (byte[] Owner, ushort Type, byte[] Data)[] records)
    {
        var message = new List<byte> { 0x12, 0x34, 0x81, (byte)(0x80 | responseCode), 0, 1, 0, (byte)records.Length, 0, 0, 0, 0 };
        message.AddRange(Name(question));
        message.AddRange(new byte[] { 0, 1, 0, 1 });
        foreach ((byte[] owner, ushort type, byte[] data) in records)
        {
            message.AddRange(owner);
            var fixedPart = new byte[10];
            BinaryPrimitives.WriteUInt16BigEndian(fixedPart, type);
            BinaryPrimitives.WriteUInt16BigEndian(fixedPart.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt32BigEndian(fixedPart.AsSpan(4), 300);
            BinaryPrimitives.WriteUInt16BigEndian(fixedPart.AsSpan(8), (ushort)data.Length);
            message.AddRange(fixedPart);
            message.AddRange(data);
        }
        return message.ToArray();
    }

    private static readonly byte[] QuestionPointer = { 0xC0, 0x0C };

    [Fact]
    public void ParsesAddresses()
    {
        byte[] reply = Reply("echo.test", 0, (QuestionPointer, 1, new byte[] { 10, 0, 2, 2 }), (QuestionPointer, 1, new byte[] { 10, 0, 2, 3 }));
        Assert.Equal(DnsResolver.Status.Success, DnsResolver.ParseReply(reply, "echo.test", out string canonical, out uint[] addresses, out uint ttl));
        Assert.Equal("echo.test", canonical);
        Assert.Equal(new[] { 0x0A00_0202u, 0x0A00_0203u }, addresses);
        Assert.Equal(300u, ttl);
    }

    /// <summary>A chain of CNAMEs is followed to the name the address records belong to (C26).</summary>
    [Fact]
    public void FollowsCnameChains()
    {
        byte[] reply = Reply("www.test", 0,
            (QuestionPointer, 5, Name("edge.test")),
            (Name("edge.test"), 5, Name("host.test")),
            (Name("host.test"), 1, new byte[] { 192, 0, 2, 7 }));
        Assert.Equal(DnsResolver.Status.Success, DnsResolver.ParseReply(reply, "www.test", out string canonical, out uint[] addresses, out _));
        Assert.Equal("host.test", canonical);
        Assert.Equal(new[] { 0xC000_0207u }, addresses);
    }

    /// <summary>An alias whose target has no address here: success with no addresses, so the resolver asks for the target.</summary>
    [Fact]
    public void LeavesAnUnresolvedTargetToAnotherQuery()
    {
        byte[] reply = Reply("www.test", 0, (QuestionPointer, 5, Name("elsewhere.test")));
        Assert.Equal(DnsResolver.Status.Success, DnsResolver.ParseReply(reply, "www.test", out string canonical, out uint[] addresses, out _));
        Assert.Equal("elsewhere.test", canonical);
        Assert.Null(addresses);
    }

    [Fact]
    public void ReportsFailures()
    {
        Assert.Equal(DnsResolver.Status.NoName, DnsResolver.ParseReply(Reply("missing.test", 3), "missing.test", out _, out _, out _));
        Assert.Equal(DnsResolver.Status.TryAgain, DnsResolver.ParseReply(Reply("x.test", 2), "x.test", out _, out _, out _));
        byte[] truncated = Reply("echo.test", 0, (QuestionPointer, 1, new byte[] { 10, 0, 2, 2 }));
        Assert.Equal(DnsResolver.Status.Fail, DnsResolver.ParseReply(truncated.AsSpan(0, truncated.Length - 6), "echo.test", out _, out _, out _));
        byte[] loop = Reply("loop.test", 0, (new byte[] { 0xC0, 0x1B }, 5, new byte[] { 0xC0, 0x1B }));
        Assert.Equal(DnsResolver.Status.Fail, DnsResolver.ParseReply(loop, "loop.test", out _, out _, out _));
    }

    [Fact]
    public void BuildsQueries()
    {
        byte[] query = DnsResolver.BuildQuery("echo.osnet.test", 0x1234)!;
        Assert.Equal(new byte[] { 0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 }, query.Take(12));
        Assert.Equal(Name("echo.osnet.test").Concat(new byte[] { 0, 1, 0, 1 }), query.Skip(12));
        Assert.Null(DnsResolver.BuildQuery("bad..name", 1));
    }
}

public sealed class LoopbackConcurrencyTests
{
    /// <summary>A writer and a reader on their own threads, each sleeping on its endpoint when it cannot go on.</summary>
    [Fact]
    public async Task StreamsBetweenThreads()
    {
        var stack = new NetworkStack();
        TcpListener listener = stack.Listen(0, 1);
        TcpConnection client = stack.Connect(IPv4.Loopback, listener.LocalPort, out _);
        TcpConnection server = stack.Accept(listener);
        const int Total = 16 * 1024 * 1024;
        var writer = Task.Run(() =>
        {
            var chunk = new byte[65536];
            for (int sent = 0; sent < Total;)
            {
                int seen = client.Version;
                int accepted = stack.Send(client, chunk.AsSpan(0, Math.Min(chunk.Length, Total - sent)));
                Assert.True(accepted >= 0);
                sent += accepted;
                if (accepted == 0 && !client.WaitForChange(seen, 10_000))
                    throw new TimeoutException($"writer stalled at {sent}: window {client.PeerWindow}, in flight {client.SendInFlight}, buffered {client.SendBuffer.Count}");
            }
        });
        var reader = Task.Run(() =>
        {
            var buffer = new byte[65536];
            for (long received = 0; received < Total;)
            {
                int seen = server.Version;
                int read = stack.Receive(server, buffer);
                received += read;
                if (read == 0 && !server.WaitForChange(seen, 10_000))
                    throw new TimeoutException($"reader stalled at {received}: available {server.Available}");
            }
        });
        await Task.WhenAll(writer, reader);
    }
}

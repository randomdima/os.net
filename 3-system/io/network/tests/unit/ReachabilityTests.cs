using OsNet.Devices;
using OsNet.Network;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The stack's side of the network's supervision (Remote-Diagnostics-Plan.md A7): what proves the machine reachable, the
/// gateway's probe, the interface's reset and the receive stall the recovery tier uses.
/// </summary>
public sealed class ReachabilityTests
{
    private const uint Machine = 0x0A00_0001;
    private const uint Gateway = 0x0A00_0002;
    private const uint Mask = 0xFFFF_FF00;

    private readonly ManualTime _time = new();
    private readonly Cable _cable = new();
    private readonly ResettableEnd _machineEnd;
    private readonly NetworkStack _machine;
    private readonly NetworkStack _gateway;

    public ReachabilityTests()
    {
        _machine = new NetworkStack(_time);
        _gateway = new NetworkStack(_time);
        _machineEnd = new ResettableEnd(_cable.A);
        _machine.Attach(_machineEnd);
        _gateway.Attach(_cable.B);
        _machine.Configure(Machine, Mask, Gateway, 0);
        _gateway.Configure(Gateway, Mask, 0, 0);
    }

    private void DeliverAll()
    {
        while (_cable.Deliver() != 0)
        {
        }
    }

    [Fact]
    public void The_gateways_answer_to_a_probe_proves_the_machine_reachable()
    {
        Assert.Equal(-1, _machine.ReachableAt);
        _time.Advance(1234);
        Assert.True(_machine.ProbeGateway());
        DeliverAll();
        Assert.Equal(_machine.NowMilliseconds, _machine.ReachableAt);
        Assert.Equal(1, _machine.ProbesSent);
        Assert.Equal(-1, _gateway.ReachableAt);             // the probe is from a host, not from its own gateway (it has none)
        Assert.False(_gateway.ProbeGateway());
    }

    /// <summary>What only arrives proves nothing: it keeps arriving when the machine's sending is broken.</summary>
    [Fact]
    public void Only_the_gateways_reply_is_proof_not_its_requests_or_datagrams()
    {
        UdpEndpoint sender = _gateway.BindUdp(IPv4.Any, 0)!;
        _gateway.SendUdp(sender, 0x0A00_0003, 5000, "nobody"u8);   // its ARP request, a broadcast the machine sees
        _gateway.SendUdp(sender, Machine, 5000, "to you"u8);      // its ARP request for the machine, then the datagram
        DeliverAll();
        Assert.Equal(-1, _machine.ReachableAt);
    }

    [Fact]
    public void A_receive_stall_drops_frames_until_the_interface_is_reset()
    {
        _machine.StallReceive(_machine.NowMilliseconds, survivesReset: false);
        _machine.ProbeGateway();
        DeliverAll();
        Assert.Equal(-1, _machine.ReachableAt);
        Assert.Equal(1, _machine.StalledFrames);

        Assert.True(_machine.ResetInterface());
        Assert.Equal(1, _machineEnd.Resets);
        Assert.Equal(1, _machine.InterfaceResets);
        _machine.ProbeGateway();
        DeliverAll();
        Assert.Equal(_machine.NowMilliseconds, _machine.ReachableAt);
    }

    [Fact]
    public void A_stall_that_stays_outlives_the_reset()
    {
        _machine.StallReceive(_machine.NowMilliseconds + 1000, survivesReset: true);
        _machine.ProbeGateway();
        DeliverAll();
        long proof = _machine.ReachableAt;
        Assert.Equal(_machine.NowMilliseconds, proof);
        _time.Advance(1000);
        _machine.ResetInterface();
        _machine.ProbeGateway();
        DeliverAll();
        Assert.Equal(proof, _machine.ReachableAt);
        Assert.Equal(1, _machine.StalledFrames);
    }

    /// <summary>A cable's end with a hardware reset, as the RTL8125 has.</summary>
    private sealed class ResettableEnd(Cable.End end) : INetworkInterface, INetworkReset
    {
        public int Resets;
        public ReadOnlySpan<byte> MacAddress => end.MacAddress;
        public int Mtu => end.Mtu;
        public void Start(IFrameReceiver receiver) => end.Start(receiver);
        public bool Send(ReadOnlySpan<byte> frame) => end.Send(frame);
        public void RequestReset() => Resets++;
    }
}

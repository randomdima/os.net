using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OsNet.Devices;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Realtek;
using Xunit;

namespace OsNet.Tests;

/// <summary>
/// The RTL8125 driver's hardware-free parts (Hardware-Plan.md H3): variant identification, the rings' ownership bits
/// and wrap-around, padding, and the chip's setup and service rounds against <see cref="FakeRtl8125"/>, a model of the
/// registers rge(4) drives and of the chip's side of the rings. Bus addresses are the test memory's own addresses.
/// </summary>
public sealed unsafe class Rtl8125Tests : IDisposable
{
    private const int Count = 8, BufferBytes = 2048;
    private static readonly byte[] TestMac = [0x02, 0x00, 0x5e, 0x10, 0x20, 0x30];

    private readonly byte* _rxDescriptors = Allocate(Count * Rtl8125ReceiveRing.DescriptorBytes);
    private readonly byte* _txDescriptors = Allocate(Count * Rtl8125TransmitRing.DescriptorBytes);
    private readonly byte* _rxBuffers = Allocate(Count * BufferBytes);
    private readonly byte* _txBuffers = Allocate(Count * BufferBytes);

    private static byte* Allocate(int bytes)
    {
        byte* memory = (byte*)NativeMemory.AlignedAlloc((nuint)bytes, 256);
        new Span<byte>(memory, bytes).Clear();
        return memory;
    }

    public void Dispose()
    {
        NativeMemory.AlignedFree(_rxDescriptors);
        NativeMemory.AlignedFree(_txDescriptors);
        NativeMemory.AlignedFree(_rxBuffers);
        NativeMemory.AlignedFree(_txBuffers);
    }

    private Rtl8125ReceiveRing ReceiveRing() => new(_rxDescriptors, (ulong)_rxDescriptors, _rxBuffers, (ulong)_rxBuffers, Count, BufferBytes);
    private Rtl8125TransmitRing TransmitRing() => new(_txDescriptors, (ulong)_txDescriptors, _txBuffers, (ulong)_txBuffers, Count, BufferBytes);

    // ---- identification, link and padding ----

    [Theory]
    [InlineData(0x60900000u, Rtl8125Variant.Rtl8125A, 0x609u)]
    [InlineData(0x64100000u | 0x03000700u, Rtl8125Variant.Rtl8125B, 0x641u)]
    [InlineData(0x68800000u, Rtl8125Variant.Rtl8125D1, 0x688u)]
    [InlineData(0x68900000u, Rtl8125Variant.Rtl8125D2, 0x689u)]
    [InlineData(0x64a00000u, Rtl8125Variant.Rtl8126, 0x64au)]
    [InlineData(0x6c900000u, Rtl8125Variant.Rtl8127, 0x6c9u)]
    [InlineData(0x54000000u, Rtl8125Variant.Unknown, 0x540u)]
    public void TheVariantComesFromTxConfigsRevisionBits(uint txConfig, Rtl8125Variant variant, uint version)
    {
        Assert.Equal(variant, Rtl8125Variants.Identify(txConfig));
        Assert.Equal(version, Rtl8125Variants.MacVersion(txConfig));
        Assert.Equal(variant is >= Rtl8125Variant.Rtl8125A and <= Rtl8125Variant.Rtl8125D2, variant.IsSupported());
    }

    [Fact]
    public void ClauseTwentyTwoRegistersMapIntoThePhysOcpWindow()
    {
        Assert.Equal(0xa400, Rtl8125Chip.PhyRegister(0));
        Assert.Equal(0xa408, Rtl8125Chip.PhyRegister(4));
        Assert.Equal(0xa412, Rtl8125Chip.PhyRegister(9));
    }

    [Fact]
    public void LinkStatusDecodesThePhyStatusRegister()
    {
        Assert.False(LinkStatus.FromPhyStatus(0x0400).Up);                  // a speed without the link bit
        LinkStatus fast = LinkStatus.FromPhyStatus(0x0402 | 0x0020 | 0x0040);
        Assert.Equal(new LinkStatus(true, 2500, true, true, true), fast);
        Assert.Equal("link up, 2500 Mb/s, full duplex, flow control rx/tx", fast.ToString());
        Assert.Equal("link up, 100 Mb/s, half duplex", LinkStatus.FromPhyStatus(0x000a).ToString());
        Assert.Equal("link down", LinkStatus.FromPhyStatus(0).ToString());
    }

    [Fact]
    public void ShortFramesArePaddedAndPtpUdpOnlyOnTheAAndB()
    {
        Assert.Equal(60, Rtl8125Padding.PaddedLength(new byte[42], Rtl8125Variant.Rtl8125B));
        Assert.Equal(1514, Rtl8125Padding.PaddedLength(new byte[1514], Rtl8125Variant.Rtl8125B));
        byte[] ptp = UdpFrame(319, 10);                                      // 14 + 20 + 8 + 10 = 52 bytes, 18 of UDP
        Assert.Equal(52 + 47 - 18, Rtl8125Padding.PaddedLength(ptp, Rtl8125Variant.Rtl8125B));
        Assert.Equal(52 + 47 - 18, Rtl8125Padding.PaddedLength(ptp, Rtl8125Variant.Rtl8125A));
        Assert.Equal(60, Rtl8125Padding.PaddedLength(ptp, Rtl8125Variant.Rtl8125D1));
        Assert.Equal(60, Rtl8125Padding.PaddedLength(UdpFrame(53, 10), Rtl8125Variant.Rtl8125B));
        Assert.Equal(72 + 47 - 38, Rtl8125Padding.PaddedLength(UdpFrame(320, 30), Rtl8125Variant.Rtl8125B));
        Assert.Equal(14 + 20 + 8 + 39, Rtl8125Padding.PaddedLength(UdpFrame(320, 39), Rtl8125Variant.Rtl8125B));
    }

    private static byte[] UdpFrame(ushort port, int data)
    {
        var frame = new byte[14 + 20 + 8 + data];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12), 0x0800);
        frame[14] = 0x45;
        frame[14 + 9] = 17;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(14 + 20 + 2), port);
        return frame;
    }

    // ---- the rings ----

    [Fact]
    public void ReceiveRingHandsEveryDescriptorToTheChipWithEndOfRingOnTheLast()
    {
        var ring = ReceiveRing();
        ring.Reset();
        for (int i = 0; i < Count; i++)
        {
            uint status = ring.Status(i);
            Assert.Equal(Rtl8125ReceiveRing.Own, status & Rtl8125ReceiveRing.Own);
            Assert.Equal((uint)BufferBytes, status & Rtl8125ReceiveRing.FragmentLength);
            Assert.Equal(i == Count - 1, (status & Rtl8125ReceiveRing.EndOfRing) != 0);
            Assert.Equal((ulong)_rxBuffers + (ulong)(i * BufferBytes), *(ulong*)(_rxDescriptors + i * 32 + 16));
        }
        Assert.Equal(0, ring.Drain(new Frames()));                          // the chip owns them all
    }

    [Fact]
    public void ReceiveRingDeliversInOrderWithoutTheFcsAndWraps()
    {
        var ring = ReceiveRing();
        ring.Reset();
        var device = new ChipSide(_rxDescriptors, _txDescriptors, Count);
        var frames = new Frames();
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 5; i++)
                Assert.True(device.Receive(Frame((byte)(round * 5 + i), 64 + i)));
            Assert.Equal(5, ring.Drain(frames));
        }
        Assert.Equal(Enumerable.Range(0, 15).Select(i => (byte)i), frames.Received.Select(f => f[0]));
        Assert.Equal(64 + 4, frames.Received[^1].Length);                   // as sent: the 4 FCS bytes the chip counts are cut
        Assert.Equal(15 % Count, ring.Next);
        for (int i = 0; i < Count; i++)
            Assert.NotEqual(0u, ring.Status(i) & Rtl8125ReceiveRing.Own);  // every one back with the chip
    }

    [Fact]
    public void ReceiveRingRefillsWhatItTookSoAFullRingKeepsFlowing()
    {
        var ring = ReceiveRing();
        ring.Reset();
        var device = new ChipSide(_rxDescriptors, _txDescriptors, Count);
        for (int i = 0; i < Count; i++)
            Assert.True(device.Receive(Frame((byte)i, 100)));
        Assert.False(device.Receive(Frame(99, 100)));                       // full: the chip has nowhere to put it
        var frames = new Frames();
        Assert.Equal(Count, ring.Drain(frames));
        Assert.True(device.Receive(Frame(42, 100)));
        Assert.Equal(1, ring.Drain(frames));
        Assert.Equal(42, frames.Received[^1][0]);
    }

    [Fact]
    public void ReceiveRingDropsErrorsRuntsAndFramesThatSpanDescriptors()
    {
        var ring = ReceiveRing();
        ring.Reset();
        var device = new ChipSide(_rxDescriptors, _txDescriptors, Count);
        device.Receive(Frame(1, 100), error: true);
        device.Receive(new byte[10]);                                       // shorter than an Ethernet header
        device.ReceiveSpanning(Frame(2, 3000), BufferBytes);
        device.Receive(Frame(3, 100));
        var frames = new Frames();
        Assert.Equal(5, ring.Drain(frames));
        Assert.Equal(new[] { 3 }, frames.Received.Select(f => (int)f[0]));
        Assert.Equal(1, ring.Errors);
        Assert.Equal(1, ring.Runts);
        Assert.Equal(1, ring.TooLong);
        Assert.Equal(1, ring.Frames);
    }

    [Fact]
    public void TransmitRingHandsFramesOverAndReclaimsThemInOrderAcrossTheWrap()
    {
        var ring = TransmitRing();
        ring.Reset();
        Assert.Equal(Rtl8125TransmitRing.EndOfRing, ring.Status(Count - 1));
        var device = new ChipSide(_rxDescriptors, _txDescriptors, Count);
        var sent = new List<byte[]>();
        for (int i = 0; i < 3 * Count; i++)
        {
            byte[] frame = Frame((byte)i, 42);
            Assert.True(ring.TryEnqueue(frame, Rtl8125Padding.PaddedLength(frame, Rtl8125Variant.Rtl8125B)));
            int index = i % Count;
            uint status = ring.Status(index);
            Assert.Equal(Rtl8125TransmitRing.Own | Rtl8125TransmitRing.StartOfFrame | Rtl8125TransmitRing.EndOfFrame | 60u
                | (index == Count - 1 ? Rtl8125TransmitRing.EndOfRing : 0), status);
            sent.AddRange(device.Transmit());
            Assert.Equal(1, ring.Reclaim());
        }
        Assert.Equal(3 * Count, sent.Count);
        Assert.All(sent, f => Assert.Equal(60, f.Length));
        Assert.All(sent, f => Assert.True(f.AsSpan(42).IndexOfAnyExcept((byte)0) < 0));
        Assert.Equal(Enumerable.Range(0, 3 * Count).Select(i => (byte)i), sent.Select(f => f[0]));
    }

    [Fact]
    public void TransmitRingRefusesWhenFullAndReclaimsOnlyWhatTheChipReleased()
    {
        var ring = TransmitRing();
        ring.Reset();
        var device = new ChipSide(_rxDescriptors, _txDescriptors, Count);
        for (int i = 0; i < Count; i++)
            Assert.True(ring.TryEnqueue(Frame((byte)i, 100), 100));
        Assert.False(ring.TryEnqueue(Frame(99, 100), 100));
        Assert.Equal(0, ring.Reclaim());                                    // still the chip's
        Assert.Equal(3, device.Transmit(limit: 3, error: true).Count);
        Assert.Equal(3, ring.Reclaim());
        Assert.Equal(3, ring.Errors);
        Assert.Equal(Count - 3, ring.InFlight);
        Assert.True(ring.TryEnqueue(Frame(100, 100), 100));
    }

    // ---- the chip and the port against the model ----

    [Fact]
    public void TheStationAddressComesFromTheBackupRegistersUnlessTheyAreEmpty()
    {
        var fake = new FakeRtl8125(0x64100000);
        fake.SetMac(registers: [0x02, 1, 2, 3, 4, 5], backup: TestMac);
        Assert.Equal(TestMac, new Rtl8125Chip(fake, _ => { }).ReadMacAddress());
        Assert.Equal(TestMac, fake.MacRegisters());

        fake.SetMac(registers: [0x02, 1, 2, 3, 4, 5], backup: new byte[6]);
        Assert.Equal(new byte[] { 0x02, 1, 2, 3, 4, 5 }, new Rtl8125Chip(fake, _ => { }).ReadMacAddress());
    }

    [Theory]
    [InlineData(0x60900000u, 0x41000700u)]
    [InlineData(0x64100000u, 0x41000c00u)]
    [InlineData(0x68900000u, 0x41200c00u)]
    public void StartProgramsTheRingsFiltersNegotiationAndInterrupts(uint txConfig, uint rxConfig)
    {
        var fake = new FakeRtl8125(txConfig);
        fake.PhySram[0x801e] = 0x0b99;
        var chip = new Rtl8125Chip(fake, _ => { });
        var configuration = new FakeConfiguration { [0x70c] = 0x3f00_00ff };
        Assert.Null(chip.Start(TestMac, 0x1_2345_6700, 0x1_2345_8900, configuration));

        Assert.Equal(0x2345_6700u, fake.Read32(Rtl8125Chip.RxDescriptorsLow));
        Assert.Equal(1u, fake.Read32(Rtl8125Chip.RxDescriptorsHigh));
        Assert.Equal(0x2345_8900u, fake.Read32(Rtl8125Chip.TxDescriptorsLow));
        Assert.Equal(1u, fake.Read32(Rtl8125Chip.TxDescriptorsHigh));
        Assert.Equal(rxConfig | Rtl8125Chip.RxAcceptMine | Rtl8125Chip.RxAcceptBroadcast | Rtl8125Chip.RxAcceptMulticast, fake.Read32(Rtl8125Chip.RxConfig));
        Assert.Equal(0x03000700u, fake.Read32(Rtl8125Chip.TxConfig));
        Assert.Equal(Rtl8125Chip.CommandTxEnable | Rtl8125Chip.CommandRxEnable, fake.Read8(Rtl8125Chip.Command));
        Assert.Equal(Rtl8125Chip.Interrupts, fake.Read32(Rtl8125Chip.InterruptMask));
        Assert.Equal(0x2700_00ffu, configuration[0x70c]);
        Assert.Equal(TestMac, fake.MacRegisters());
        Assert.Equal(0, fake.Read8(Rtl8125Chip.EepromCommand) & Rtl8125Chip.EepromWriteConfig);   // configuration locked again
        Assert.Equal(0x0de0, fake.Phy[0xa408]);                             // 10/100 both duplexes, pause, asymmetric pause
        Assert.Equal(0x0300, fake.Phy[0xa412]);                             // 1000 both duplexes
        Assert.Equal(0x0080, fake.Phy[0xa5d4] & 0x0080);                    // 2.5G
        Assert.Equal(0x1000, fake.Phy[0xa400] & 0x1000);                    // autonegotiation, its reset done
        Assert.Equal(0, fake.Mac[0xfc26]);                                  // the MAC MCU's breakpoints off, no patch
        Assert.Equal(0x0b99, chip.PhyCodeVersion);
        Assert.Equal(0, chip.PatchModeTimeouts);
        Assert.True(fake.Resets >= 2);
    }

    [Fact]
    public void AnUnsupportedVariantIsRefusedBeforeAnythingIsWritten()
    {
        var fake = new FakeRtl8125(0x64900000);
        var chip = new Rtl8125Chip(fake, _ => { });
        Assert.Equal(Rtl8125Variant.Rtl8126, chip.Variant);
        Assert.Throws<NotSupportedException>(() => chip.Start(TestMac, 0, 0, new FakeConfiguration()));
        Assert.Equal(0, fake.Writes);
    }

    private (FakeRtl8125 Fake, Rtl8125Port Port, RecordingLogger Log) StartedPort(uint txConfig = 0x64100000)
    {
        var fake = new FakeRtl8125(txConfig);
        var log = new RecordingLogger();
        var port = new Rtl8125Port(new Rtl8125Chip(fake, _ => { }), ReceiveRing(), TransmitRing(), new FakeConfiguration(), "rtl8125 test", log);
        Assert.Null(port.Start(TestMac));
        fake.Attach(_rxDescriptors, _txDescriptors, Count);
        return (fake, port, log);
    }

    [Fact]
    public void LinkChangesArriveByInterruptAndByThePoll()
    {
        var (fake, port, log) = StartedPort();
        Assert.False(port.LinkUp);
        Assert.False(port.Send(Frame(1, 60)));                              // no link: dropped, as rge purges
        Assert.Equal(1, port.DroppedNoLink);

        fake.SetPhyStatus(0x0402 | 0x0001, interrupt: true);
        port.Service(null, 0);
        Assert.True(port.LinkUp);
        Assert.Equal("rtl8125 test: link up, 2500 Mb/s, full duplex", log.Lines[^1]);
        Assert.Equal(Rtl8125Chip.Interrupts, fake.Read32(Rtl8125Chip.InterruptMask));   // enabled again after the round
        Assert.Equal(0u, fake.Read32(Rtl8125Chip.InterruptStatus));                     // acknowledged

        fake.SetPhyStatus(0, interrupt: false);                             // a change the interrupt missed
        port.Service(null, 500);
        Assert.True(port.LinkUp);
        port.Service(null, 1000);
        Assert.False(port.LinkUp);
        Assert.Equal("rtl8125 test: link down", log.Lines[^1]);
    }

    [Fact]
    public void FramesGoOutPaddedAndComeInThroughServiceRounds()
    {
        var (fake, port, _) = StartedPort();
        fake.SetPhyStatus(0x0012 | 0x0001, interrupt: true);
        port.Service(null, 0);

        Assert.True(port.Send(Frame(7, 42)));
        Assert.Single(fake.Sent);
        Assert.Equal(60, fake.Sent[0].Length);
        Assert.Equal(1, port.Transmit.InFlight);
        var frames = new Frames();
        port.Service(frames, 10);
        Assert.Equal(0, port.Transmit.InFlight);

        for (int i = 0; i < 3 * Count; i++)
        {
            Assert.True(fake.Receive(Frame((byte)i, 200)));
            if (i % 3 == 2)
                port.Service(frames, 20 + i);
        }
        Assert.Equal(Enumerable.Range(0, 3 * Count).Select(i => (byte)i), frames.Received.Select(f => f[0]));
        Assert.Equal(Count, frames.Flushes);
        Assert.Equal(3 * Count, port.FramesReceived);
    }

    [Fact]
    public void AStalledTransmitterOrASystemErrorRestartsTheChip()
    {
        var (fake, port, log) = StartedPort();
        fake.SetPhyStatus(0x0012 | 0x0001, interrupt: true);
        port.Service(null, 0);
        fake.HoldTransmit = true;
        Assert.True(port.Send(Frame(1, 100)));
        port.Service(null, 100);
        port.Service(null, 100 + Rtl8125Port.TransmitTimeoutMilliseconds - 1);
        Assert.Equal(0, port.Restarts);
        int resets = fake.Resets;
        port.Service(null, 100 + Rtl8125Port.TransmitTimeoutMilliseconds);
        Assert.Equal(1, port.Restarts);
        Assert.True(fake.Resets > resets);
        Assert.Equal(0, port.Transmit.InFlight);
        Assert.Contains(log.Lines, l => l.Contains("transmit timeout", StringComparison.Ordinal));

        fake.Raise(Rtl8125Chip.InterruptSystemError);
        port.Service(null, 10_000);
        Assert.Equal(2, port.Restarts);
        Assert.Equal(Rtl8125Chip.Interrupts, fake.Read32(Rtl8125Chip.InterruptMask));
    }

    /// <summary>A reset asked from another thread (the network's supervision, A7) happens in the next service round.</summary>
    [Fact]
    public void ARequestedResetRestartsTheChipInTheNextRound()
    {
        var (fake, port, log) = StartedPort();
        fake.SetPhyStatus(0x0012 | 0x0001, interrupt: true);
        port.Service(null, 0);
        Assert.True(port.LinkUp);
        int resets = fake.Resets;
        port.RequestReset();
        Assert.Equal(0, port.Restarts);
        port.Service(null, 10);
        Assert.Equal(1, port.Restarts);
        Assert.True(fake.Resets > resets);
        Assert.False(port.LinkUp);                                          // negotiated again
        Assert.Equal(Rtl8125Chip.Interrupts, fake.Read32(Rtl8125Chip.InterruptMask));
        Assert.Contains(log.Lines, l => l.Contains("reset requested", StringComparison.Ordinal));
        port.Service(null, 2000);
        Assert.True(port.LinkUp);
        Assert.Equal(1, port.Restarts);
    }

    /// <summary>The tally block comes back by DMA as rge reads it, and the status bits for frames the chip could not take are counted.</summary>
    [Fact]
    public void TheChipsTallyAndLostFrameStatusAreCounted()
    {
        var (fake, port, _) = StartedPort();
        BinaryPrimitives.WriteUInt64LittleEndian(fake.Tally, 1111);           // tx ok
        BinaryPrimitives.WriteUInt64LittleEndian(fake.Tally.AsSpan(8), 2222);  // rx ok
        BinaryPrimitives.WriteUInt32LittleEndian(fake.Tally.AsSpan(24), 3);    // rx errors
        BinaryPrimitives.WriteUInt16LittleEndian(fake.Tally.AsSpan(28), 44);   // missed
        BinaryPrimitives.WriteUInt64LittleEndian(fake.Tally.AsSpan(48), 55);   // broadcast
        BinaryPrimitives.WriteUInt16LittleEndian(fake.Tally.AsSpan(62), 6);    // underrun
        byte* dump = Allocate(Rtl8125Tally.Bytes);
        try
        {
            Rtl8125Tally tally = port.ReadTally(dump, (ulong)dump) ?? throw new Xunit.Sdk.XunitException("no tally");
            Assert.Equal((1111ul, 2222ul, 3u, (ushort)44, 55ul, (ushort)6), (tally.TxOk, tally.RxOk, tally.RxErrors, tally.RxMissed, tally.RxBroadcast, tally.TxUnderrun));
            Assert.Equal(0u, fake.Read32(Rtl8125Chip.TallyLow) & Rtl8125Chip.TallyDump);
        }
        finally
        {
            NativeMemory.AlignedFree(dump);
        }

        fake.Raise(Rtl8125Chip.InterruptRxUnavailable | Rtl8125Chip.InterruptRxFifoOverflow | Rtl8125Chip.InterruptRxOk);
        port.Service(null, 0);
        Assert.Equal((1, 1, 0), (port.RxUnavailable, port.RxFifoOverflows, port.RxErrorInterrupts));
    }

    // ---- helpers ----

    private static byte[] Frame(byte first, int length)
    {
        var frame = new byte[length];
        frame[0] = first;
        for (int i = 1; i < length; i++)
            frame[i] = (byte)(i * 7);
        return frame;
    }

    private sealed class Frames : IFrameReceiver
    {
        public readonly List<byte[]> Received = [];
        public int Flushes;
        public void Receive(ReadOnlySpan<byte> frame) => Received.Add(frame.ToArray());
        public void Flush() => Flushes++;
    }

    private sealed class FakeConfiguration : Dictionary<int, uint>, IPciConfiguration
    {
        public uint Read32(int offset) => TryGetValue(offset, out uint value) ? value : 0;
        public void Write32(int offset, uint value) => this[offset] = value;
    }

    private sealed class RecordingLogger : ILogger
    {
        public readonly List<string> Lines = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}

/// <summary>
/// The chip's side of the rings (what an RTL8125 does with descriptors the driver handed it): bus addresses are the
/// CPU's, so it reads and writes buffers through them.
/// </summary>
internal sealed unsafe class ChipSide(byte* rxDescriptors, byte* txDescriptors, int count)
{
    private int _rxNext, _txNext;

    public void Restart()
    {
        _rxNext = 0;
        _txNext = 0;
    }

    /// <returns>False if the next receive descriptor is not the chip's: the ring is full.</returns>
    public bool Receive(ReadOnlySpan<byte> frame, bool error = false)
    {
        byte* descriptor = rxDescriptors + _rxNext * 32;
        uint status = *(uint*)(descriptor + 28);
        if ((status & Rtl8125ReceiveRing.Own) == 0)
            return false;
        frame.CopyTo(new Span<byte>((byte*)*(ulong*)(descriptor + 16), frame.Length));
        Complete(descriptor, status, Rtl8125ReceiveRing.StartOfFrame | Rtl8125ReceiveRing.EndOfFrame | (error ? Rtl8125ReceiveRing.ErrorSummary : 0), frame.Length + 4);
        return true;
    }

    /// <summary>A frame over buffers of <paramref name="bufferBytes"/>, first to last descriptor.</summary>
    public void ReceiveSpanning(ReadOnlySpan<byte> frame, int bufferBytes)
    {
        for (int offset = 0; offset < frame.Length; offset += bufferBytes)
        {
            byte* descriptor = rxDescriptors + _rxNext * 32;
            uint status = *(uint*)(descriptor + 28);
            int part = Math.Min(bufferBytes, frame.Length - offset);
            uint flags = (offset == 0 ? Rtl8125ReceiveRing.StartOfFrame : 0) | (offset + part == frame.Length ? Rtl8125ReceiveRing.EndOfFrame : 0);
            Complete(descriptor, status, flags, part);
        }
    }

    private void Complete(byte* descriptor, uint status, uint flags, int length)
    {
        Volatile.Write(ref *(uint*)(descriptor + 28), status & Rtl8125ReceiveRing.EndOfRing | flags | (uint)length);
        _rxNext = (_rxNext + 1) % count;
    }

    /// <summary>Sends what the driver handed over, in order, and gives the descriptors back.</summary>
    public List<byte[]> Transmit(int limit = int.MaxValue, bool error = false)
    {
        var sent = new List<byte[]>();
        while (sent.Count < limit)
        {
            byte* descriptor = txDescriptors + _txNext * 32;
            uint status = Volatile.Read(ref *(uint*)descriptor);
            if ((status & Rtl8125TransmitRing.Own) == 0)
                break;
            int length = (int)(status & 0xffff);
            sent.Add(new ReadOnlySpan<byte>((byte*)*(ulong*)(descriptor + 8), length).ToArray());
            Volatile.Write(ref *(uint*)descriptor, status & ~Rtl8125TransmitRing.Own | (error ? Rtl8125TransmitRing.TransmitError : 0));
            _txNext = (_txNext + 1) % count;
        }
        return sent;
    }
}

/// <summary>
/// A model of an RTL8125's registers as rge(4) uses them: the MAC, PHY, PCIe-PHY and CSI indirect registers with their
/// busy-flag handshakes, a reset that completes at once, FIFOs and TWI ready, PHY SRAM through 0xa436/0xa438 with
/// auto-increment, the PHY's patch-mode flag following its request, write-one-to-clear interrupt status, and the rings
/// through <see cref="ChipSide"/> once attached: TxStart sends, <see cref="Receive"/> fills.
/// </summary>
internal sealed unsafe class FakeRtl8125 : IRegisterSpace
{
    private readonly byte[] _space = new byte[0x10000];
    public readonly Dictionary<ushort, ushort> Mac = [];
    public readonly Dictionary<ushort, ushort> Phy = [];
    public readonly Dictionary<ushort, ushort> PhySram = [];
    private readonly Dictionary<ushort, ushort> _ephy = [];
    private readonly Dictionary<uint, uint> _csi = [];
    private ushort _macAddress, _phyAddress, _ephyAddress, _sramIndex;
    private ChipSide _rings;
    public readonly List<byte[]> Sent = [];
    public int Resets, Writes;
    /// <summary>What a tally dump writes (<c>struct rge_stats</c>).</summary>
    public readonly byte[] Tally = new byte[Rtl8125Tally.Bytes];
    public bool HoldTransmit;

    public FakeRtl8125(uint txConfig)
    {
        Store(Rtl8125Chip.TxConfig, 4, txConfig);
        Store(Rtl8125Chip.McuCommand, 1, 0x30);                         // FIFOs empty
        Store(Rtl8125Chip.InterruptModeration, 2, 0x0103);
        Store(Rtl8125Chip.TwiCommand, 2, 0x0200);
        Phy[0xa420] = 3;                                                // the PHY powered on
    }

    public void SetMac(byte[] registers, byte[] backup)
    {
        registers.CopyTo(_space, (int)Rtl8125Chip.Mac0);
        backup.CopyTo(_space, (int)Rtl8125Chip.BackupMac0);
    }

    public byte[] MacRegisters() => _space.AsSpan((int)Rtl8125Chip.Mac0, 6).ToArray();

    public void Attach(byte* rxDescriptors, byte* txDescriptors, int count) => _rings = new ChipSide(rxDescriptors, txDescriptors, count);

    public bool Receive(byte[] frame)
    {
        if (!_rings.Receive(frame))
            return false;
        Raise(Rtl8125Chip.InterruptRxOk);
        return true;
    }

    public void SetPhyStatus(ushort status, bool interrupt)
    {
        Store(Rtl8125Chip.PhyStatus, 2, status);
        if (interrupt)
            Raise(Rtl8125Chip.InterruptLinkChange);
    }

    public void Raise(uint bits) => Store(Rtl8125Chip.InterruptStatus, 4, Load(Rtl8125Chip.InterruptStatus, 4) | bits);

    private uint Load(uint offset, int width) => width switch
    {
        1 => _space[offset],
        2 => BinaryPrimitives.ReadUInt16LittleEndian(_space.AsSpan((int)offset)),
        _ => BinaryPrimitives.ReadUInt32LittleEndian(_space.AsSpan((int)offset)),
    };

    private void Store(uint offset, int width, uint value)
    {
        switch (width)
        {
            case 1: _space[offset] = (byte)value; break;
            case 2: BinaryPrimitives.WriteUInt16LittleEndian(_space.AsSpan((int)offset), (ushort)value); break;
            default: BinaryPrimitives.WriteUInt32LittleEndian(_space.AsSpan((int)offset), value); break;
        }
    }

    public byte Read8(uint offset) => (byte)Load(offset, 1);
    public ushort Read16(uint offset) => (ushort)Load(offset, 2);
    public uint Read32(uint offset) => Load(offset, 4);
    public void Write8(uint offset, byte value) => Write(offset, 1, value);
    public void Write16(uint offset, ushort value) => Write(offset, 2, value);
    public void Write32(uint offset, uint value) => Write(offset, 4, value);

    private void Write(uint offset, int width, uint value)
    {
        Writes++;
        switch (offset)
        {
            case Rtl8125Chip.Command when (value & Rtl8125Chip.CommandReset) != 0:
                Resets++;
                _rings?.Restart();
                Store(offset, 1, value & ~(uint)Rtl8125Chip.CommandReset);
                return;
            case Rtl8125Chip.InterruptStatus:
                Store(offset, 4, Load(offset, 4) & ~value);
                return;
            case Rtl8125Chip.TallyLow when (value & Rtl8125Chip.TallyDump) != 0:
                ulong address = (ulong)Load(Rtl8125Chip.TallyHigh, 4) << 32 | (value & ~Rtl8125Chip.TallyDump);
                Tally.CopyTo(new Span<byte>((byte*)address, Rtl8125Tally.Bytes));
                Store(offset, 4, value & ~Rtl8125Chip.TallyDump);
                return;
            case Rtl8125Chip.TxStart:
                if (_rings != null && !HoldTransmit)
                {
                    Sent.AddRange(_rings.Transmit());
                    Raise(Rtl8125Chip.InterruptTxOk);
                }
                return;
            case Rtl8125Chip.MacOcp:
                OcpAccess(value, Mac, ref _macAddress, handshake: false);
                return;
            case Rtl8125Chip.PhyOcp:
                PhyAccess(value);
                return;
            case Rtl8125Chip.PcieOcp:
                OcpAccess(value, _ephy, ref _ephyAddress, handshake: true, addressMask: 0x7f, shift: 0);
                return;
            case Rtl8125Chip.CsiAddress:
                CsiAccess(value);
                return;
        }
        Store(offset, width, value);
    }

    /// <summary>A write (busy set) stores and comes back not busy; an address alone is a read whose data comes back flagged busy where the chip does.</summary>
    private void OcpAccess(uint value, Dictionary<ushort, ushort> space, ref ushort address, bool handshake, uint addressMask = 0x7fff, int shift = 1)
    {
        address = (ushort)(((value >> 16) & addressMask) << shift);
        if ((value & Rtl8125Chip.OcpBusy) != 0)
        {
            space[address] = (ushort)value;
            Store(handshake ? Rtl8125Chip.PcieOcp : Rtl8125Chip.MacOcp, 4, (uint)(ushort)value);
        }
        else
        {
            uint data = space.GetValueOrDefault(address);
            Store(handshake ? Rtl8125Chip.PcieOcp : Rtl8125Chip.MacOcp, 4, data | (handshake ? Rtl8125Chip.OcpBusy : 0));
        }
    }

    private void PhyAccess(uint value)
    {
        _phyAddress = (ushort)(((value >> 16) & 0x7fff) << 1);
        ushort data = (ushort)value;
        if ((value & Rtl8125Chip.OcpBusy) != 0)
        {
            switch (_phyAddress)
            {
                case 0xa400:
                    data &= 0x7fff;                                     // the PHY's reset completes at once
                    break;
                case 0xa436:
                    _sramIndex = data;
                    break;
                case 0xa438:
                    PhySram[_sramIndex++] = data;
                    break;
                case 0xb820:
                    Phy[0xb800] = (ushort)((data & 0x0010) != 0 ? 0x0040 : 0);
                    break;
            }
            Phy[_phyAddress] = data;
            Store(Rtl8125Chip.PhyOcp, 4, data);
        }
        else
        {
            ushort read = _phyAddress == 0xa438 ? PhySram.GetValueOrDefault(_sramIndex) : Phy.GetValueOrDefault(_phyAddress);
            Store(Rtl8125Chip.PhyOcp, 4, read | Rtl8125Chip.OcpBusy);
        }
    }

    private void CsiAccess(uint value)
    {
        uint register = value & 0xfff;
        if ((value & Rtl8125Chip.OcpBusy) != 0)
        {
            _csi[register] = Load(Rtl8125Chip.CsiData, 4);
            Store(Rtl8125Chip.CsiAddress, 4, value & ~Rtl8125Chip.OcpBusy);
        }
        else
        {
            Store(Rtl8125Chip.CsiData, 4, _csi.GetValueOrDefault(register));
            Store(Rtl8125Chip.CsiAddress, 4, value | Rtl8125Chip.OcpBusy);
        }
    }
}

using System.Runtime.InteropServices;
using OsNet.Devices;
using OsNet.Drivers.Input;
using OsNet.Drivers.Usb;
using Xunit;

namespace OsNet.Tests;

/// <summary>
/// The xHCI driver's hardware-free parts (Hardware-Plan.md H2): its rings against the cycle-bit rules of xHCI 1.2 §4.9,
/// the contexts it writes, USB descriptors and hub status, and HID boot reports into the input sink.
/// </summary>
public sealed unsafe class UsbTests : IDisposable
{
    private const ulong Bus = 0x1_2345_0000;
    private readonly byte* _memory = (byte*)NativeMemory.AlignedAlloc(4096, 64);

    public UsbTests() => new Span<byte>(_memory, 4096).Clear();

    public void Dispose() => NativeMemory.AlignedFree(_memory);

    private sealed class RecordingSink : IInputSink
    {
        public readonly List<string> Events = [];
        public void Key(ushort usage, bool down) => Events.Add($"key {usage:x2} {(down ? "down" : "up")}");
        public void PointerAbsolute(float x, float y) => Events.Add($"abs {x} {y}");
        public void PointerRelative(int dx, int dy) => Events.Add($"rel {dx} {dy}");
        public void Button(PointerButton button, bool down) => Events.Add($"button {button} {(down ? "down" : "up")}");
        public void Wheel(int dx, int dy) => Events.Add($"wheel {dx} {dy}");
    }

    [Fact]
    public void ProducerRingWrapsThroughItsLinkAndTogglesTheCycle()
    {
        var ring = new TrbRing(_memory, Bus, 4);
        Assert.Equal(Trb.Link, ring.Read(3).Type);
        Assert.Equal(Bus, ring.Read(3).Parameter);
        Assert.Equal(Bus | 1, ring.EnqueuePointer);

        Span<ulong> addresses = stackalloc ulong[2];
        ring.Enqueue([new Trb(1, 0, Trb.TypeBits(Trb.Normal)), new Trb(2, 0, Trb.TypeBits(Trb.Normal))], addresses);
        Assert.Equal([Bus, Bus + 16], addresses.ToArray());
        Assert.Equal(Trb.Cycle, ring.Read(0).Control & Trb.Cycle);
        Assert.Equal(Trb.Cycle, ring.Read(1).Control & Trb.Cycle);

        ring.Enqueue([new Trb(3, 0, Trb.TypeBits(Trb.Normal))]);
        Assert.Equal(Trb.Cycle, ring.Read(3).Control & Trb.Cycle);         // the link, handed over with the old cycle
        Assert.Equal(Bus, ring.EnqueuePointer);                          // back at the start, cycle now clear

        ring.Enqueue([new Trb(4, 0, Trb.TypeBits(Trb.Normal))]);
        Assert.Equal(4UL, ring.Read(0).Parameter);
        Assert.Equal(0u, ring.Read(0).Control & Trb.Cycle);
        Assert.Equal(Trb.ToggleCycle, ring.Read(3).Control & Trb.ToggleCycle);
    }

    [Fact]
    public void EventRingTakesOnlyEventsOfItsCycleAndWraps()
    {
        var events = new EventRing(_memory, Bus, 2);
        Assert.False(events.TryDequeue(out _));
        WriteEvent(0, 10, cycle: true);
        WriteEvent(1, 11, cycle: true);
        Assert.True(events.TryDequeue(out Trb first));
        Assert.Equal(10UL, first.Parameter);
        Assert.True(events.TryDequeue(out _));
        Assert.Equal(Bus, events.DequeuePointer);
        Assert.False(events.TryDequeue(out _));                         // the old events, now of the wrong cycle
        WriteEvent(0, 12, cycle: false);
        Assert.True(events.TryDequeue(out Trb wrapped));
        Assert.Equal(12UL, wrapped.Parameter);
        Assert.Equal(Bus + 16, events.DequeuePointer);
    }

    private void WriteEvent(int index, ulong parameter, bool cycle)
    {
        byte* at = _memory + index * Trb.Bytes;
        *(ulong*)at = parameter;
        *(uint*)(at + 12) = Trb.TypeBits(Trb.TransferEvent) | (cycle ? Trb.Cycle : 0);
    }

    [Fact]
    public void EventFieldsDecode()
    {
        var trb = new Trb(0x1000, (uint)Trb.ShortPacket << 24 | 5, Trb.TypeBits(Trb.TransferEvent) | 3u << 16 | 7u << 24);
        Assert.Equal(Trb.TransferEvent, trb.Type);
        Assert.Equal(Trb.ShortPacket, trb.CompletionCode);
        Assert.Equal(5, trb.Remaining);
        Assert.Equal(3, trb.EndpointIndex);
        Assert.Equal(7, trb.SlotId);
    }

    [Fact]
    public void SlotAndEndpointContextsCarryTheirFields()
    {
        var bytes = new byte[InputContext.Bytes(64)];
        var input = new InputContext(bytes, 64);
        input.SetAdd(0b1001);
        input.SetSlot(new SlotInfo(0x21, UsbSpeed.Full, 3, 3) { TtHubSlot = 2, TtPort = 1, IsHub = false });
        input.SetEndpoint(3, new EndpointInfo(EndpointInfo.InterruptIn, 8, InputContext.InterruptInterval(UsbSpeed.Full, 10), 0x1_0000_4000) { AverageTrbLength = 8, MaxPayloadPerInterval = 8 });

        Assert.Equal(0b1001u, input.Get(0, 1));
        Assert.Equal(0x21u | 1u << 20 | 3u << 27, input.Get(1, 0));
        Assert.Equal(3u << 16, input.Get(1, 1));
        Assert.Equal(2u | 1u << 8, input.Get(1, 2));
        Assert.Equal(6u << 16, input.Get(4, 0));                         // 10 ms: 80 microframes, 2^6
        Assert.Equal(3u << 1 | 7u << 3 | 8u << 16, input.Get(4, 1));
        Assert.Equal(0x4001u, input.Get(4, 2));
        Assert.Equal(1u, input.Get(4, 3));
        Assert.Equal(8u | 8u << 16, input.Get(4, 4));
    }

    [Theory]
    [InlineData(UsbSpeed.Low, 10, 6)]
    [InlineData(UsbSpeed.Full, 1, 3)]
    [InlineData(UsbSpeed.Full, 255, 10)]
    [InlineData(UsbSpeed.High, 4, 3)]
    [InlineData(UsbSpeed.High, 1, 0)]
    public void InterruptIntervalsBecomePowersOfTwoMicroframes(UsbSpeed speed, byte interval, int expected)
        => Assert.Equal(expected, InputContext.InterruptInterval(speed, interval));

    /// <summary>A receiver shaped like a combined keyboard and mouse: boot keyboard, boot mouse, a vendor interface, HID descriptors between.</summary>
    private static byte[] ReceiverConfiguration()
    {
        byte[] Interface(byte number, byte cls, byte subclass, byte protocol) => [9, 4, number, 0, 1, cls, subclass, protocol, 0];
        byte[] Hid() => [9, 0x21, 0x11, 0x01, 0, 1, 0x22, 0x40, 0];
        byte[] Endpoint(byte address, ushort packet, byte interval) => [7, 5, address, 3, (byte)packet, (byte)(packet >> 8), interval];
        var body = new List<byte>();
        body.AddRange(Interface(0, 3, 1, 1)); body.AddRange(Hid()); body.AddRange(Endpoint(0x81, 8, 8));
        body.AddRange(Interface(1, 3, 1, 2)); body.AddRange(Hid()); body.AddRange(Endpoint(0x82, 8, 2));
        body.AddRange(Interface(2, 3, 0, 0)); body.AddRange(Hid()); body.AddRange(Endpoint(0x83, 32, 2));
        int total = 9 + body.Count;
        return [9, 2, (byte)total, (byte)(total >> 8), 3, 1, 0, 0xA0, 50, .. body];
    }

    [Fact]
    public void ConfigurationGroupsEndpointsUnderTheirInterfaces()
    {
        byte[] bytes = ReceiverConfiguration();
        Assert.Equal(bytes.Length, ConfigurationDescriptor.TotalLength(bytes.AsSpan(0, 9)));
        Assert.True(ConfigurationDescriptor.TryParse(bytes, out ConfigurationDescriptor configuration));
        Assert.Equal(1, configuration.Value);
        Assert.Equal(3, configuration.Interfaces.Count);
        Assert.True(configuration.Interfaces[0].IsBootKeyboard);
        Assert.True(configuration.Interfaces[1].IsBootMouse);
        Assert.False(configuration.Interfaces[2].IsBootKeyboard || configuration.Interfaces[2].IsBootMouse);
        EndpointDescriptor mouse = Assert.Single(configuration.Interfaces[1].Endpoints);
        Assert.True(mouse.IsIn && mouse.IsInterrupt);
        Assert.Equal(5, mouse.ContextIndex);
        Assert.Equal(8, mouse.PacketBytes);
        Assert.Equal(64, configuration.Interfaces[1].ReportDescriptorLength);
        Assert.Equal("interface 1: 03.01.02 HID; 82 interrupt in 8 B, interval 2; report descriptor 64 B", configuration.Interfaces[1].ToString());
    }

    /// <summary>A USB stick's one interface (bulk-only SCSI), as the shell lists a device it has no driver for.</summary>
    [Fact]
    public void AMassStorageInterfaceDescribesItself()
    {
        byte[] bytes = [9, 2, 32, 0, 1, 1, 0, 0x80, 50, 9, 4, 0, 0, 2, 8, 6, 0x50, 0, 7, 5, 0x81, 2, 0, 2, 0, 7, 5, 0x02, 2, 0, 2, 0];
        Assert.True(ConfigurationDescriptor.TryParse(bytes, out ConfigurationDescriptor configuration));
        InterfaceDescriptor stick = Assert.Single(configuration.Interfaces);
        Assert.Equal(0, stick.ReportDescriptorLength);
        Assert.Equal("interface 0: 08.06.50 mass storage; 81 bulk in 512 B, 02 bulk out 512 B", stick.ToString());
    }

    [Fact]
    public void ATruncatedConfigurationKeepsWhatIsWhole()
    {
        byte[] bytes = ReceiverConfiguration();
        Assert.True(ConfigurationDescriptor.TryParse(bytes.AsSpan(0, 9 + 9 + 9 + 3), out ConfigurationDescriptor configuration));
        Assert.Empty(Assert.Single(configuration.Interfaces).Endpoints);
        Assert.False(ConfigurationDescriptor.TryParse(new byte[] { 9, 1, 0, 0, 0, 0, 0, 0, 0 }, out _));
    }

    [Fact]
    public void DeviceAndHubDescriptorsDecode()
    {
        byte[] device = [18, 1, 0x00, 0x02, 9, 0, 1, 64, 0x09, 0x04, 0xAA, 0x55, 0, 1, 0, 0, 0, 1];
        Assert.True(DeviceDescriptor.TryParse(device, out DeviceDescriptor d));
        Assert.Equal((DeviceDescriptor.ClassHub, (ushort)0x0409, (ushort)0x55AA, 64), (d.Class, d.VendorId, d.ProductId, d.ControlPacketBytes(UsbSpeed.High)));
        Assert.True(DeviceDescriptor.TryParse([18, 1, 0x20, 0x03, 0, 0, 0, 9], out DeviceDescriptor super));
        Assert.Equal(512, super.ControlPacketBytes(UsbSpeed.Super));

        Assert.True(HubDescriptor.TryParse([9, 0x29, 4, 0x69, 0x00, 50, 100, 0, 0xFF], out HubDescriptor hub));
        Assert.Equal((4, 3, 100), (hub.Ports, hub.ThinkTime, hub.PowerGoodMilliseconds));

        HubPortStatus status = HubPortStatus.Parse([0x03, 0x05, 0x11, 0x00]);
        Assert.True(status.Connected && status.Enabled);
        Assert.Equal(UsbSpeed.High, status.Speed);
        Assert.Equal(0x11, status.Change);
        Assert.Equal(UsbSpeed.Low, HubPortStatus.Parse([0x03, 0x03, 0, 0]).Speed);
    }

    [Fact]
    public void SetupPacketsPackLittleEndian()
    {
        SetupPacket get = SetupPacket.Descriptor(SetupPacket.DescriptorConfiguration, 9);
        Assert.Equal(0x0009_0000_0200_0680UL, get.Packed);
        Assert.True(get.IsIn);
    }

    [Fact]
    public void BootKeyboardReportsChangesOnly()
    {
        var sink = new RecordingSink();
        var keyboard = new BootKeyboard(sink);
        keyboard.Report([0, 0, 0x04, 0, 0, 0, 0, 0]);                   // A
        keyboard.Report([0x02, 0, 0x04, 0, 0, 0, 0, 0]);                // left Shift joins
        keyboard.Report([0x02, 0, 0x04, 0x05, 0, 0, 0, 0]);             // B joins
        keyboard.Report([0x02, 0, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01]); // rollover: says nothing
        keyboard.Report([0, 0, 0x05, 0, 0, 0, 0, 0]);                   // Shift and A up
        keyboard.Report([0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal(["key 04 down", "key e1 down", "key 05 down", "key e1 up", "key 04 up", "key 05 up"], sink.Events);
    }

    [Fact]
    public void BootMouseMovesBeforeItsButtons()
    {
        var sink = new RecordingSink();
        var mouse = new BootMouse(sink);
        mouse.Report([0x01, 5, 0xFE]);
        mouse.Report([0x01, 0, 0, 0x01]);
        mouse.Report([0x00, 0, 0, 0]);
        Assert.Equal(["rel 5 -2", "button Left down", "wheel 0 -1", "button Left up"], sink.Events);
    }
}

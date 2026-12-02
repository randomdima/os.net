using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace OsNet.Drivers.Usb
{
    /// <summary>A USB speed, as xHCI's port speed IDs number them by default (xHCI 1.2 §7.2.2.1.1).</summary>
    public enum UsbSpeed : byte
    {
        Unknown = 0,
        Full = 1,
        Low = 2,
        High = 3,
        Super = 4,
        SuperPlus = 5,
    }

    /// <summary>A standard device request's setup packet (USB 2.0 §9.3) and the requests the drivers make.</summary>
    internal readonly record struct SetupPacket(byte RequestType, byte Request, ushort Value, ushort Index, ushort Length)
    {
        public const byte DeviceToHost = 0x80;
        public const byte Class = 0x20;
        public const byte ToInterface = 0x01, ToOther = 0x03;
        public const byte GetStatus = 0, ClearFeature = 1, SetFeature = 3, GetDescriptor = 6, SetConfiguration = 9;
        public const byte HidSetReport = 0x09, HidSetIdle = 0x0A, HidSetProtocol = 0x0B;
        /// <summary>SET_REPORT's report type, in wValue's high byte (HID 1.11 §7.2.2).</summary>
        public const byte HidReportOutput = 2;
        public const byte HubSetDepth = 12;
        public const byte DescriptorDevice = 1, DescriptorConfiguration = 2, DescriptorHub = 0x29, DescriptorSuperSpeedHub = 0x2A;
        public const byte DescriptorHid = 0x21, DescriptorHidReport = 0x22;

        public ulong Packed => RequestType | (ulong)Request << 8 | (ulong)Value << 16 | (ulong)Index << 32 | (ulong)Length << 48;

        public bool IsIn => (RequestType & DeviceToHost) != 0;

        /// <summary>GET_DESCRIPTOR; a class descriptor of an interface (a HID report descriptor) names it in <paramref name="recipientIndex"/>.</summary>
        public static SetupPacket Descriptor(byte type, ushort length, byte requestType = DeviceToHost, byte index = 0, ushort recipientIndex = 0)
            => new(requestType, GetDescriptor, (ushort)(type << 8 | index), recipientIndex, length);
    }

    /// <summary>The device descriptor's fields the drivers use (USB 2.0 §9.6.1).</summary>
    public readonly record struct DeviceDescriptor(ushort UsbVersion, byte Class, byte Subclass, byte Protocol, byte MaxPacketSize0,
        ushort VendorId, ushort ProductId)
    {
        public const byte ClassHub = 9;

        /// <summary>The first 8 bytes are enough for <see cref="MaxPacketSize0"/>; the IDs need all 18.</summary>
        public static bool TryParse(ReadOnlySpan<byte> bytes, out DeviceDescriptor descriptor)
        {
            descriptor = default;
            if (bytes.Length < 8 || bytes[1] != SetupPacket.DescriptorDevice)
                return false;
            bool full = bytes.Length >= 18;
            descriptor = new DeviceDescriptor(BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]), bytes[4], bytes[5], bytes[6], bytes[7],
                full ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]) : (ushort)0, full ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]) : (ushort)0);
            return true;
        }

        /// <summary>Endpoint 0's packet size in bytes: SuperSpeed devices give it as a power of two (USB 3.2 §9.6.1).</summary>
        public int ControlPacketBytes(UsbSpeed speed) => speed >= UsbSpeed.Super ? 1 << Math.Min((int)MaxPacketSize0, 15) : MaxPacketSize0;
    }

    /// <summary>An endpoint descriptor's fields (USB 2.0 §9.6.6).</summary>
    public readonly record struct EndpointDescriptor(byte Address, byte Attributes, ushort MaxPacketSize, byte Interval)
    {
        public bool IsIn => (Address & 0x80) != 0;
        public int Number => Address & 0x0F;
        public bool IsInterrupt => (Attributes & 0x03) == 3;

        /// <summary>The bytes of one packet (bits 10:0); bits 12:11 are high-speed's extra transactions per microframe.</summary>
        public int PacketBytes => MaxPacketSize & 0x7FF;

        /// <summary>The device context index xHCI gives this endpoint: twice its number, plus one for IN.</summary>
        public int ContextIndex => Number * 2 + (IsIn ? 1 : 0);

        /// <summary>For the log: <c>81 interrupt in 8 B, interval 10</c>.</summary>
        public override string ToString()
            => $"{Address:x2} {(Attributes & 3) switch { 0 => "control", 1 => "isochronous", 2 => "bulk", _ => "interrupt" }} {(IsIn ? "in" : "out")} {PacketBytes} B"
               + ((Attributes & 3) is 1 or 3 ? $", interval {Interval}" : "");
    }

    /// <summary>An interface (one alternate setting) and its endpoints (USB 2.0 §9.6.5).</summary>
    public sealed record InterfaceDescriptor(byte Number, byte AlternateSetting, byte Class, byte Subclass, byte Protocol, IReadOnlyList<EndpointDescriptor> Endpoints)
    {
        public const byte ClassHid = 3, ClassHub = 9;
        public const byte HidSubclassBoot = 1, HidProtocolKeyboard = 1, HidProtocolMouse = 2;

        public bool IsBootKeyboard => Class == ClassHid && Subclass == HidSubclassBoot && Protocol == HidProtocolKeyboard;
        public bool IsBootMouse => Class == ClassHid && Subclass == HidSubclassBoot && Protocol == HidProtocolMouse;

        /// <summary>A HID interface's report descriptor length, from its HID descriptor (HID 1.11 §6.2.1); 0 when it has none.</summary>
        public ushort ReportDescriptorLength { get; init; }

        /// <summary>The class's name (usb.org's defined class codes), for the log; null for one os.net does not name.</summary>
        public string ClassName => Class switch
        {
            0x01 => "audio",
            0x02 => "communications",
            0x03 => "HID",
            0x05 => "physical",
            0x06 => "image",
            0x07 => "printer",
            0x08 => "mass storage",
            0x09 => "hub",
            0x0A => "CDC data",
            0x0B => "smart card",
            0x0D => "content security",
            0x0E => "video",
            0x0F => "personal healthcare",
            0x10 => "audio/video",
            0x11 => "billboard",
            0x12 => "USB Type-C bridge",
            0xDC => "diagnostic",
            0xE0 => "wireless controller",
            0xEF => "miscellaneous",
            0xFE => "application specific",
            0xFF => "vendor specific",
            _ => null,
        };

        /// <summary>For the log and the shell: <c>interface 0: 08.06.50 mass storage; 81 bulk in 512 B, 02 bulk out 512 B</c>.</summary>
        public override string ToString()
            => $"interface {Number}{(AlternateSetting != 0 ? $" alternate {AlternateSetting}" : "")}: {Class:x2}.{Subclass:x2}.{Protocol:x2}"
               + (ClassName != null ? " " + ClassName : "")
               + (Endpoints.Count != 0 ? "; " + string.Join(", ", Endpoints) : "; no endpoints")
               + (ReportDescriptorLength != 0 ? $"; report descriptor {ReportDescriptorLength} B" : "");
    }

    /// <summary>A configuration descriptor with its interfaces, as GET_DESCRIPTOR returns them (USB 2.0 §9.6.3).</summary>
    public sealed record ConfigurationDescriptor(byte Value, IReadOnlyList<InterfaceDescriptor> Interfaces)
    {
        /// <summary>wTotalLength: how much to ask for once the first 9 bytes are known; 0 if they are not a configuration.</summary>
        public static int TotalLength(ReadOnlySpan<byte> header)
            => header.Length >= 4 && header[1] == SetupPacket.DescriptorConfiguration ? BinaryPrimitives.ReadUInt16LittleEndian(header[2..]) : 0;

        /// <summary>Reads the descriptors in order: endpoints belong to the interface before them; other kinds are skipped.</summary>
        public static bool TryParse(ReadOnlySpan<byte> bytes, out ConfigurationDescriptor configuration)
        {
            configuration = null;
            if (bytes.Length < 9 || bytes[1] != SetupPacket.DescriptorConfiguration)
                return false;
            var interfaces = new List<InterfaceDescriptor>();
            List<EndpointDescriptor> endpoints = null;
            byte number = 0, alternate = 0, cls = 0, subclass = 0, protocol = 0;
            ushort reportLength = 0;
            int total = Math.Min(bytes.Length, TotalLength(bytes));
            for (int offset = bytes[0]; offset + 2 <= total;)
            {
                int length = bytes[offset];
                if (length < 2 || offset + length > total)
                    break;
                ReadOnlySpan<byte> d = bytes.Slice(offset, length);
                if (d[1] == 4 && length >= 9)
                {
                    Flush();
                    (number, alternate, cls, subclass, protocol) = (d[2], d[3], d[5], d[6], d[7]);
                    reportLength = 0;
                    endpoints = [];
                }
                else if (d[1] == 5 && length >= 7 && endpoints != null)
                    endpoints.Add(new EndpointDescriptor(d[2], d[3], BinaryPrimitives.ReadUInt16LittleEndian(d[4..]), d[6]));
                else if (d[1] == SetupPacket.DescriptorHid && endpoints != null)
                    reportLength = HidReportLength(d);
                offset += length;
            }
            Flush();
            configuration = new ConfigurationDescriptor(bytes[5], interfaces);
            return true;

            void Flush()
            {
                if (endpoints != null)
                    interfaces.Add(new InterfaceDescriptor(number, alternate, cls, subclass, protocol, endpoints) { ReportDescriptorLength = reportLength });
            }
        }

        /// <summary>
        /// The HID descriptor's (HID 1.11 §6.2.1) report descriptor length: after bcdHID, bCountryCode and bNumDescriptors
        /// come (type, length) pairs of class descriptors, the report descriptor among them.
        /// </summary>
        private static ushort HidReportLength(ReadOnlySpan<byte> hid)
        {
            int count = hid.Length >= 6 ? hid[5] : 0;
            for (int i = 0, at = 6; i < count && at + 3 <= hid.Length; i++, at += 3)
            {
                if (hid[at] == SetupPacket.DescriptorHidReport)
                    return BinaryPrimitives.ReadUInt16LittleEndian(hid[(at + 1)..]);
            }
            return 0;
        }
    }

    /// <summary>A USB 2.0 hub descriptor's fields (USB 2.0 §11.23.2.1).</summary>
    public readonly record struct HubDescriptor(byte Ports, ushort Characteristics, byte PowerOnToPowerGood)
    {
        public static bool TryParse(ReadOnlySpan<byte> bytes, out HubDescriptor hub)
        {
            hub = default;
            if (bytes.Length < 7 || bytes[1] is not (SetupPacket.DescriptorHub or SetupPacket.DescriptorSuperSpeedHub))
                return false;
            hub = new HubDescriptor(bytes[2], BinaryPrimitives.ReadUInt16LittleEndian(bytes[3..]), bytes[5]);
            return true;
        }

        /// <summary>TT think time (wHubCharacteristics bits 6:5), as the slot context's TTT field takes it.</summary>
        public int ThinkTime => (Characteristics >> 5) & 3;

        /// <summary>Milliseconds from powering a port until it is usable (bPwrOn2PwrGood is in 2 ms units).</summary>
        public int PowerGoodMilliseconds => PowerOnToPowerGood * 2;
    }

    /// <summary>A USB 2.0 hub port's status and change bits (USB 2.0 §11.24.2.7).</summary>
    public readonly record struct HubPortStatus(ushort Status, ushort Change)
    {
        public const ushort FeatureConnection = 0, FeatureEnable = 1, FeatureReset = 4, FeaturePower = 8;
        public const ushort ChangeConnection = 16, ChangeEnable = 17, ChangeSuspend = 18, ChangeOverCurrent = 19, ChangeReset = 20;

        public bool Connected => (Status & 1) != 0;
        public bool Enabled => (Status & 2) != 0;
        public bool Resetting => (Status & 0x10) != 0;
        public UsbSpeed Speed => (Status & 0x200) != 0 ? UsbSpeed.Low : (Status & 0x400) != 0 ? UsbSpeed.High : UsbSpeed.Full;

        public static HubPortStatus Parse(ReadOnlySpan<byte> bytes)
            => new(BinaryPrimitives.ReadUInt16LittleEndian(bytes), BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]));
    }
}

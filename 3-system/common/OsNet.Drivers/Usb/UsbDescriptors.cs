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
        public const byte HidSetIdle = 0x0A, HidSetProtocol = 0x0B;
        public const byte HubSetDepth = 12;
        public const byte DescriptorDevice = 1, DescriptorConfiguration = 2, DescriptorHub = 0x29, DescriptorSuperSpeedHub = 0x2A;

        public ulong Packed => RequestType | (ulong)Request << 8 | (ulong)Value << 16 | (ulong)Index << 32 | (ulong)Length << 48;

        public bool IsIn => (RequestType & DeviceToHost) != 0;

        public static SetupPacket Descriptor(byte type, ushort length, byte requestType = DeviceToHost, byte index = 0)
            => new(requestType, GetDescriptor, (ushort)(type << 8 | index), 0, length);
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
    }

    /// <summary>An interface (one alternate setting) and its endpoints (USB 2.0 §9.6.5).</summary>
    public sealed record InterfaceDescriptor(byte Number, byte AlternateSetting, byte Class, byte Subclass, byte Protocol, IReadOnlyList<EndpointDescriptor> Endpoints)
    {
        public const byte ClassHid = 3, ClassHub = 9;
        public const byte HidSubclassBoot = 1, HidProtocolKeyboard = 1, HidProtocolMouse = 2;

        public bool IsBootKeyboard => Class == ClassHid && Subclass == HidSubclassBoot && Protocol == HidProtocolKeyboard;
        public bool IsBootMouse => Class == ClassHid && Subclass == HidSubclassBoot && Protocol == HidProtocolMouse;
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
                    endpoints = [];
                }
                else if (d[1] == 5 && length >= 7 && endpoints != null)
                    endpoints.Add(new EndpointDescriptor(d[2], d[3], BinaryPrimitives.ReadUInt16LittleEndian(d[4..]), d[6]));
                offset += length;
            }
            Flush();
            configuration = new ConfigurationDescriptor(bytes[5], interfaces);
            return true;

            void Flush()
            {
                if (endpoints != null)
                    interfaces.Add(new InterfaceDescriptor(number, alternate, cls, subclass, protocol, endpoints));
            }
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

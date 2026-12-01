using System;
using System.Buffers.Binary;

namespace OsNet.Drivers.Usb
{
    /// <summary>What the slot context says about a device (xHCI 1.2 §6.2.2): where it hangs, how fast it is, and whether it is a hub.</summary>
    internal readonly record struct SlotInfo(uint RouteString, UsbSpeed Speed, int RootPort, int ContextEntries)
    {
        public bool IsHub { get; init; }
        public int HubPorts { get; init; }
        public int ThinkTime { get; init; }

        /// <summary>The high-speed hub whose transaction translator serves a low- or full-speed device; 0 if none.</summary>
        public int TtHubSlot { get; init; }
        public int TtPort { get; init; }
    }

    /// <summary>What an endpoint context says (xHCI 1.2 §6.2.3).</summary>
    internal readonly record struct EndpointInfo(int Type, int MaxPacketSize, int Interval, ulong DequeuePointer)
    {
        public const int Control = 4, InterruptIn = 7;

        public int MaxBurst { get; init; }
        public int AverageTrbLength { get; init; }
        public int MaxPayloadPerInterval { get; init; }
    }

    /// <summary>
    /// Writes input contexts (xHCI 1.2 §6.2.5): the input control context, then the slot context, then endpoint contexts
    /// by device context index, each <see cref="ContextBytes"/> long (32, or 64 when HCCPARAMS1.CSZ is set).
    /// </summary>
    internal readonly ref struct InputContext(Span<byte> memory, int contextBytes)
    {
        public const int Entries = 33;
        private readonly Span<byte> _memory = memory;

        public int ContextBytes => contextBytes;

        public static int Bytes(int contextBytes) => Entries * contextBytes;

        public void Clear() => _memory[..Bytes(contextBytes)].Clear();

        /// <summary>The Add Context flags: bit 0 the slot, bit i device context index i.</summary>
        public void SetAdd(uint flags) => Put(0, 1, flags);

        public void SetSlot(SlotInfo slot)
        {
            const int at = 1;
            Put(at, 0, slot.RouteString & 0xFFFFF | (uint)slot.Speed << 20 | (slot.IsHub ? 1u << 26 : 0) | (uint)slot.ContextEntries << 27);
            Put(at, 1, (uint)slot.RootPort << 16 | (uint)slot.HubPorts << 24);
            Put(at, 2, (uint)slot.TtHubSlot | (uint)slot.TtPort << 8 | (uint)slot.ThinkTime << 16);
            Put(at, 3, 0);
        }

        /// <summary>Device context index <paramref name="index"/>'s endpoint context; error count 3, the dequeue cycle set.</summary>
        public void SetEndpoint(int index, EndpointInfo endpoint)
        {
            int at = 1 + index;
            Put(at, 0, (uint)endpoint.Interval << 16 | (uint)(endpoint.MaxPayloadPerInterval >> 16) << 24);
            Put(at, 1, 3u << 1 | (uint)endpoint.Type << 3 | (uint)endpoint.MaxBurst << 8 | (uint)endpoint.MaxPacketSize << 16);
            Put(at, 2, (uint)endpoint.DequeuePointer | 1);
            Put(at, 3, (uint)(endpoint.DequeuePointer >> 32));
            Put(at, 4, (uint)endpoint.AverageTrbLength | (uint)(endpoint.MaxPayloadPerInterval & 0xFFFF) << 16);
        }

        public uint Get(int context, int word) => BinaryPrimitives.ReadUInt32LittleEndian(_memory[(context * contextBytes + word * 4)..]);

        private void Put(int context, int word, uint value)
            => BinaryPrimitives.WriteUInt32LittleEndian(_memory[(context * contextBytes + word * 4)..], value);

        /// <summary>
        /// xHCI's Interval for an interrupt endpoint (Table 6-12): 2^Interval × 125 µs. Low and full speed give bInterval in
        /// frames (1–255 ms), high and SuperSpeed as an exponent of microframes (1–16).
        /// </summary>
        public static int InterruptInterval(UsbSpeed speed, byte interval)
        {
            if (speed is UsbSpeed.Low or UsbSpeed.Full)
            {
                int microframes = Math.Max(1, (int)interval) * 8;
                int exponent = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)microframes);
                return Math.Clamp(exponent, 3, 10);
            }
            return Math.Clamp(interval - 1, 0, 15);
        }
    }
}

using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace OsNet.Network
{
    /// <summary>IPv4 addresses as host-order integers (10.0.2.15 is 0x0A00020F), and the Internet checksum.</summary>
    public static class IPv4
    {
        public const uint Any = 0;
        public const uint Broadcast = 0xFFFF_FFFF;
        public const uint Loopback = 0x7F00_0001;

        public static bool IsLoopback(uint address) => address >> 24 == 127;

        public static string Format(uint address) => $"{address >> 24}.{(address >> 16) & 0xFF}.{(address >> 8) & 0xFF}.{address & 0xFF}";

        /// <summary>A dotted quad, or false.</summary>
        public static bool TryParse(ReadOnlySpan<char> text, out uint address)
        {
            address = 0;
            int parts = 0;
            while (true)
            {
                int dot = text.IndexOf('.');
                ReadOnlySpan<char> part = dot < 0 ? text : text.Slice(0, dot);
                if (part.Length is 0 or > 3 || !uint.TryParse(part, System.Globalization.NumberStyles.None, null, out uint value) || value > 255)
                    return false;
                address = address << 8 | value;
                parts++;
                if (dot < 0)
                    return parts == 4;
                if (parts == 4)
                    return false;
                text = text.Slice(dot + 1);
            }
        }

        /// <summary>The ones'-complement sum (RFC 1071) of <paramref name="data"/> added to <paramref name="sum"/>, not yet folded or inverted.</summary>
        internal static ulong Sum(ReadOnlySpan<byte> data, ulong sum = 0)
        {
            // 32-bit big-endian words into a 64-bit accumulator: carries are kept and folded at the end.
            ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(data);
            foreach (uint word in words)
                sum += BinaryPrimitives.ReverseEndianness(word);
            int i = words.Length * 4;
            if (i + 1 < data.Length)
            {
                sum += (uint)(data[i] << 8 | data[i + 1]);
                i += 2;
            }
            if (i < data.Length)
                sum += (uint)(data[i] << 8);
            return sum;
        }

        /// <summary>Folds and inverts a <see cref="Sum"/>: the checksum to store, or 0 when verifying a correct one.</summary>
        internal static ushort Fold(ulong sum)
        {
            while (sum >> 16 != 0)
                sum = (sum & 0xFFFF) + (sum >> 16);
            return (ushort)~sum;
        }

        internal static ushort Checksum(ReadOnlySpan<byte> data) => Fold(Sum(data));

        /// <summary>The pseudo-header's share of a UDP or TCP checksum (RFC 768, RFC 9293 3.1).</summary>
        internal static ulong PseudoHeaderSum(uint source, uint destination, byte protocol, int length)
            => (ulong)(source >> 16) + (source & 0xFFFF) + (destination >> 16) + (destination & 0xFFFF) + protocol + (uint)length;
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>The pipeline format's primitives (GPU-Pipeline-Format.md §2): little-endian integers, a 32-bit count before every array, string and byte run.</summary>
    internal sealed class FormatWriter
    {
        private readonly List<byte> _bytes = new List<byte>();

        public int Position => _bytes.Count;

        public void U8(byte value) => _bytes.Add(value);

        public void U16(ushort value)
        {
            _bytes.Add((byte)value);
            _bytes.Add((byte)(value >> 8));
        }

        public void U32(uint value)
        {
            for (int i = 0; i < 4; i++)
                _bytes.Add((byte)(value >> (8 * i)));
        }

        public void F32(float value) => U32(BitConverter.SingleToUInt32Bits(value));

        public void Bool(bool value) => U8(value ? (byte)1 : (byte)0);

        public void Bytes(ReadOnlySpan<byte> value)
        {
            U32((uint)value.Length);
            Raw(value);
        }

        public void Raw(ReadOnlySpan<byte> value)
        {
            foreach (byte b in value)
                _bytes.Add(b);
        }

        public void String(string value) => Bytes(Encoding.UTF8.GetBytes(value ?? ""));

        public void PatchU32(int position, uint value)
        {
            for (int i = 0; i < 4; i++)
                _bytes[position + i] = (byte)(value >> (8 * i));
        }

        public byte[] ToArray() => _bytes.ToArray();
    }

    /// <summary>Reads what <see cref="FormatWriter"/> writes; any read past the end is a <see cref="FormatException"/>.</summary>
    internal ref struct FormatReader
    {
        private readonly ReadOnlySpan<byte> _bytes;
        private int _position;

        public FormatReader(ReadOnlySpan<byte> bytes)
        {
            _bytes = bytes;
            _position = 0;
        }

        public int Position => _position;
        public int Remaining => _bytes.Length - _position;

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public float F32() => BitConverter.UInt32BitsToSingle(U32());

        public bool Bool()
        {
            byte value = U8();
            if (value > 1)
                throw new FormatException($"a boolean of {value} at offset {_position - 1}");
            return value == 1;
        }

        public ReadOnlySpan<byte> Bytes() => Take(Count(1));
        public string String() => Encoding.UTF8.GetString(Bytes());

        /// <summary>An array's count, checked against what is left at <paramref name="minimumBytesEach"/> per element.</summary>
        public int Count(int minimumBytesEach)
        {
            uint count = U32();
            if (count > (uint)(Remaining / Math.Max(minimumBytesEach, 1)))
                throw new FormatException($"a count of {count} at offset {_position - 4} runs past the end");
            return (int)count;
        }

        public ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > Remaining)
                throw new FormatException($"{length} bytes at offset {_position} run past the end ({_bytes.Length})");
            ReadOnlySpan<byte> span = _bytes.Slice(_position, length);
            _position += length;
            return span;
        }

        public void Seek(int position)
        {
            if (position < 0 || position > _bytes.Length)
                throw new FormatException($"offset {position} is outside the {_bytes.Length} bytes");
            _position = position;
        }
    }
}

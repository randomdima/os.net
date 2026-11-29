using System;

namespace OsNet.Kernel.Execution.Caching
{
    /// <summary>A cache image that fails its checks: wrong key, checksum or structure. The engine compiles instead.</summary>
    internal sealed class CacheFormatException : Exception
    {
        public CacheFormatException(string message) : base(message) { }
    }

    /// <summary>Something compiled code refers to that the cache cannot name (a reflection stub, an unknown address).</summary>
    internal sealed class NotEncodableException : Exception
    {
        public NotEncodableException(string message) : base(message) { }
    }

    /// <summary>A growable byte buffer with the cache's variable-length integers (LEB128).</summary>
    /// <remarks>
    /// In native memory, not the GC heap: an export runs to megabytes, perhaps when the host stops with the heap nearly
    /// full, and a large array there may not fit. <see cref="Dispose"/> frees it.
    /// </remarks>
    internal sealed unsafe class ByteWriter : IDisposable
    {
        private byte* _bytes;
        private int _capacity;
        private int _length;

        public ByteWriter(int capacity = 256)
        {
            _capacity = Math.Max(capacity, 16);
            _bytes = (byte*)Memory.NativeHeap.Allocate((ulong)_capacity);
        }

        public int Length => _length;

        public void Byte(byte value)
        {
            Reserve(1);
            _bytes[_length++] = value;
        }

        public void Unsigned(ulong value)
        {
            while (value >= 0x80)
            {
                Byte((byte)(value | 0x80));
                value >>= 7;
            }
            Byte((byte)value);
        }

        public void Signed(long value) => Unsigned((ulong)((value << 1) ^ (value >> 63)));

        public void Bytes(ReadOnlySpan<byte> bytes)
        {
            Reserve(bytes.Length);
            bytes.CopyTo(new Span<byte>(_bytes + _length, bytes.Length));
            _length += bytes.Length;
        }

        public void Bytes(byte* bytes, int count) => Bytes(new ReadOnlySpan<byte>(bytes, count));

        /// <summary>A length-prefixed UTF-8 string.</summary>
        public void String(string text)
        {
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(text);
            Unsigned((ulong)utf8.Length);
            Bytes(utf8);
        }

        public void Append(ByteWriter other) => Bytes(other.AsSpan());

        public ReadOnlySpan<byte> AsSpan() => new ReadOnlySpan<byte>(_bytes, _length);

        public Span<byte> AsWritableSpan() => new Span<byte>(_bytes, _length);

        public void Clear() => _length = 0;

        public void Dispose()
        {
            if (_bytes != null)
                Memory.NativeHeap.Free(_bytes);
            _bytes = null;
            _capacity = _length = 0;
        }

        private void Reserve(int count)
        {
            if (_length + count <= _capacity)
                return;
            int capacity = Math.Max(_capacity * 2, _length + count);
            var grown = (byte*)Memory.NativeHeap.Allocate((ulong)capacity);
            Buffer.MemoryCopy(_bytes, grown, capacity, _length);
            Memory.NativeHeap.Free(_bytes);
            _bytes = grown;
            _capacity = capacity;
        }
    }

    /// <summary>Reads what <see cref="ByteWriter"/> wrote, within bounds: running past the end is a format error.</summary>
    internal unsafe struct ByteReader
    {
        private readonly byte* _start;
        private readonly int _length;
        private int _position;

        public ByteReader(byte* start, int length, int position = 0)
        {
            _start = start;
            _length = length;
            _position = position;
        }

        public int Position
        {
            get => _position;
            set => _position = value >= 0 && value <= _length ? value : throw new CacheFormatException("position out of range");
        }

        public bool AtEnd => _position == _length;

        public byte Byte()
        {
            if (_position >= _length)
                throw new CacheFormatException("truncated");
            return _start[_position++];
        }

        public ulong Unsigned()
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                byte b = Byte();
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                    return value;
            }
            throw new CacheFormatException("integer too long");
        }

        /// <summary>An unsigned integer that must not exceed <paramref name="limit"/>.</summary>
        public int Count(int limit)
        {
            ulong value = Unsigned();
            return value <= (ulong)limit ? (int)value : throw new CacheFormatException("count " + value.ToString() + " over " + limit.ToString() + " at " + _position.ToString());
        }

        public long Signed()
        {
            ulong value = Unsigned();
            return (long)(value >> 1) ^ -(long)(value & 1);
        }

        public byte* Bytes(int count)
        {
            if (count < 0 || count > _length - _position)
                throw new CacheFormatException("truncated");
            byte* at = _start + _position;
            _position += count;
            return at;
        }

        public string String()
        {
            int length = Count(_length);
            return System.Text.Encoding.UTF8.GetString(Bytes(length), length);
        }
    }

    /// <summary>FNV-1a over 64-bit words, then the tail bytes: a checksum against corruption, not an adversary.</summary>
    internal static unsafe class Fnv
    {
        private const ulong Offset = 0xCBF29CE484222325;
        private const ulong Prime = 0x100000001B3;

        public static ulong Hash(byte* bytes, int count, ulong hash = Offset)
        {
            int i = 0;
            for (; i + 8 <= count; i += 8)
                hash = (hash ^ *(ulong*)(bytes + i)) * Prime;
            for (; i < count; i++)
                hash = (hash ^ bytes[i]) * Prime;
            return hash;
        }

        public static ulong Hash(ReadOnlySpan<byte> bytes)
        {
            fixed (byte* start = bytes)
                return Hash(start, bytes.Length);
        }
    }
}

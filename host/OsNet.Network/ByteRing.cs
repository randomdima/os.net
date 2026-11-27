using System;

namespace OsNet.Network
{
    /// <summary>
    /// A byte FIFO over a circular buffer that grows by doubling up to a fixed capacity: TCP's send and receive buffers.
    /// Not thread-safe; the network stack's lock guards it.
    /// </summary>
    internal sealed class ByteRing(int capacity)
    {
        private const int InitialSize = 4096;

        private byte[] _buffer = Array.Empty<byte>();
        private int _head;
        private int _count;

        public int Capacity => capacity;
        public int Count => _count;
        public int Free => capacity - _count;

        /// <summary>Appends as much of <paramref name="source"/> as fits; returns how much.</summary>
        public int Write(ReadOnlySpan<byte> source)
        {
            int length = Math.Min(source.Length, Free);
            if (length == 0)
                return 0;
            EnsureSize(_count + length);
            int tail = (_head + _count) % _buffer.Length;
            int first = Math.Min(length, _buffer.Length - tail);
            source.Slice(0, first).CopyTo(_buffer.AsSpan(tail));
            source.Slice(first, length - first).CopyTo(_buffer);
            _count += length;
            return length;
        }

        /// <summary>Copies bytes starting <paramref name="offset"/> bytes in, without taking them.</summary>
        public int Peek(int offset, Span<byte> destination)
        {
            int length = Math.Min(destination.Length, _count - offset);
            if (length <= 0)
                return 0;
            int start = (_head + offset) % _buffer.Length;
            int first = Math.Min(length, _buffer.Length - start);
            _buffer.AsSpan(start, first).CopyTo(destination);
            _buffer.AsSpan(0, length - first).CopyTo(destination.Slice(first));
            return length;
        }

        public int Read(Span<byte> destination)
        {
            int length = Peek(0, destination);
            Skip(length);
            return length;
        }

        public void Skip(int length)
        {
            length = Math.Min(length, _count);
            _count -= length;
            _head = _count == 0 ? 0 : (_head + length) % _buffer.Length;
        }

        private void EnsureSize(int needed)
        {
            if (needed <= _buffer.Length)
                return;
            int size = Math.Max(_buffer.Length, InitialSize);
            while (size < needed)
                size *= 2;
            var grown = new byte[Math.Min(size, Math.Max(capacity, needed))];
            Peek(0, grown);
            _buffer = grown;
            _head = 0;
        }
    }
}

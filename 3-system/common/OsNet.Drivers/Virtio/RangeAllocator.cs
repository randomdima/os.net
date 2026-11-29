using System;
using System.Collections.Generic;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// First-fit allocation of ranges in an address space the driver manages (virtio-gpu's host-visible region, where
    /// the guest picks each blob's offset): free ranges sorted by offset, merged when freed. Not thread-safe.
    /// </summary>
    public sealed class RangeAllocator
    {
        public const ulong None = ulong.MaxValue;

        private readonly List<(ulong Offset, ulong Length)> _free = new List<(ulong, ulong)>();
        private readonly ulong _alignment;

        /// <param name="alignment">A power of two; every range starts and ends on it.</param>
        public RangeAllocator(ulong size, ulong alignment)
        {
            if (alignment == 0 || (alignment & (alignment - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(alignment));
            _alignment = alignment;
            Size = size & ~(alignment - 1);
            if (Size != 0)
                _free.Add((0, Size));
            FreeBytes = Size;
        }

        public ulong Size { get; }
        public ulong FreeBytes { get; private set; }

        /// <summary>The offset of <paramref name="length"/> bytes (rounded up to the alignment), or <see cref="None"/> if no free range holds them.</summary>
        public ulong Allocate(ulong length)
        {
            if (length == 0 || length > Size)
                return None;
            length = Round(length);
            for (int i = 0; i < _free.Count; i++)
            {
                (ulong offset, ulong free) = _free[i];
                if (free < length)
                    continue;
                if (free == length)
                    _free.RemoveAt(i);
                else
                    _free[i] = (offset + length, free - length);
                FreeBytes -= length;
                return offset;
            }
            return None;
        }

        /// <summary>Returns a range <see cref="Allocate"/> gave out.</summary>
        /// <exception cref="ArgumentException">It overlaps free space or leaves the region: a double free.</exception>
        public void Free(ulong offset, ulong length)
        {
            length = Round(length);
            if (offset % _alignment != 0 || offset > Size || length > Size - offset)
                throw new ArgumentException("range outside the region", nameof(offset));
            int index = 0;
            while (index < _free.Count && _free[index].Offset < offset)
                index++;
            if ((index > 0 && _free[index - 1].Offset + _free[index - 1].Length > offset)
                || (index < _free.Count && offset + length > _free[index].Offset))
                throw new ArgumentException("range is free already", nameof(offset));
            bool mergeBefore = index > 0 && _free[index - 1].Offset + _free[index - 1].Length == offset;
            bool mergeAfter = index < _free.Count && offset + length == _free[index].Offset;
            if (mergeBefore && mergeAfter)
            {
                _free[index - 1] = (_free[index - 1].Offset, _free[index - 1].Length + length + _free[index].Length);
                _free.RemoveAt(index);
            }
            else if (mergeBefore)
            {
                _free[index - 1] = (_free[index - 1].Offset, _free[index - 1].Length + length);
            }
            else if (mergeAfter)
            {
                _free[index] = (offset, length + _free[index].Length);
            }
            else
            {
                _free.Insert(index, (offset, length));
            }
            FreeBytes += length;
        }

        private ulong Round(ulong length) => (length + _alignment - 1) & ~(_alignment - 1);
    }
}

using System;
using System.Collections.Generic;

namespace OsNet.Drivers.Hardware
{
    /// <summary>
    /// First-fit allocation of ranges in an address space the driver manages (virtio-gpu's host-visible region, where
    /// the guest picks each blob's offset; an integrated GPU's carve-out and its GART): free ranges sorted by offset,
    /// merged when freed. Not thread-safe.
    /// </summary>
    public sealed class RangeAllocator
    {
        public const ulong None = ulong.MaxValue;

        private readonly List<(ulong Offset, ulong Length)> _free = new List<(ulong, ulong)>();
        private readonly ulong _alignment;

        /// <param name="alignment">A power of two; every range starts and ends on it.</param>
        public RangeAllocator(ulong size, ulong alignment)
        {
            if (!IsPowerOfTwo(alignment))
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
        public ulong Allocate(ulong length) => Allocate(length, _alignment, fromTop: false);

        /// <summary>
        /// The offset of <paramref name="length"/> bytes starting on <paramref name="alignment"/> (a power of two, at
        /// least the allocator's), taken from the lowest free range that holds them, or from the highest with
        /// <paramref name="fromTop"/> (at that range's highest aligned offset); <see cref="None"/> if none does.
        /// </summary>
        public ulong Allocate(ulong length, ulong alignment, bool fromTop)
        {
            if (length == 0 || length > Size || !IsPowerOfTwo(alignment) || alignment < _alignment)
                return None;
            length = Round(length);
            for (int n = 0; n < _free.Count; n++)
            {
                int i = fromTop ? _free.Count - 1 - n : n;
                (ulong offset, ulong free) = _free[i];
                if (free < length)
                    continue;
                ulong start = fromTop ? (offset + free - length) & ~(alignment - 1) : (offset + alignment - 1) & ~(alignment - 1);
                if (start < offset || start + length > offset + free)
                    continue;
                Take(i, start, length);
                return start;
            }
            return None;
        }

        /// <summary>Takes [<paramref name="offset"/>, + <paramref name="length"/>) out of the free space, rounded out to the alignment: memory something else owns.</summary>
        /// <exception cref="ArgumentException">Part of it is not free.</exception>
        public void Reserve(ulong offset, ulong length)
        {
            ulong end = Round(offset + length);
            offset &= ~(_alignment - 1);
            int i = _free.FindIndex(f => f.Offset <= offset && end <= f.Offset + f.Length);
            if (length == 0 || end > Size || i < 0)
                throw new ArgumentException("range is not free", nameof(offset));
            Take(i, offset, end - offset);
        }

        /// <summary>Returns a range <see cref="Allocate(ulong)"/> gave out.</summary>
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

        /// <summary>Splits free range <paramref name="index"/> around the taken [<paramref name="start"/>, + <paramref name="length"/>), which lies inside it.</summary>
        private void Take(int index, ulong start, ulong length)
        {
            (ulong offset, ulong free) = _free[index];
            ulong after = offset + free - (start + length);
            _free.RemoveAt(index);
            if (after != 0)
                _free.Insert(index, (start + length, after));
            if (start != offset)
                _free.Insert(index, (offset, start - offset));
            FreeBytes -= length;
        }

        private ulong Round(ulong length) => (length + _alignment - 1) & ~(_alignment - 1);

        private static bool IsPowerOfTwo(ulong value) => value != 0 && (value & (value - 1)) == 0;
    }
}

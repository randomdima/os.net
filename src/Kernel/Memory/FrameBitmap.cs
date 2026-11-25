namespace OsNet.Kernel.Memory
{
    /// <summary>
    /// Physical frame allocation state: one bit per 4 KiB frame, set = in use.
    /// </summary>
    /// <remarks>
    /// Pure logic over caller-provided storage, shared with the host unit tests. Not thread-safe: callers
    /// serialise access (single CPU with interrupt handlers that never allocate, until M6).
    /// </remarks>
    internal unsafe struct FrameBitmap
    {
        private const int BitsPerWord = 64;

        private ulong* _words;
        private ulong _frameCount;
        private ulong _freeCount;
        /// <summary>Word index where the next single-frame search starts (next fit).</summary>
        private ulong _searchWord;

        public ulong FrameCount => _frameCount;
        public ulong FreeCount => _freeCount;

        public static ulong StorageBytes(ulong frameCount) => WordCount(frameCount) * sizeof(ulong);

        /// <summary>Takes ownership of <paramref name="words"/> (<see cref="StorageBytes"/> long); every frame starts in use.</summary>
        public void Initialize(ulong* words, ulong frameCount)
        {
            _words = words;
            _frameCount = frameCount;
            _freeCount = 0;
            _searchWord = 0;
            ulong count = WordCount(frameCount);
            for (ulong i = 0; i < count; i++)
                words[i] = ulong.MaxValue;
        }

        public void MarkFree(ulong first, ulong count)
        {
            for (ulong frame = first; frame < first + count && frame < _frameCount; frame++)
            {
                if (IsUsed(frame))
                {
                    Clear(frame);
                    _freeCount++;
                }
            }
        }

        public void MarkUsed(ulong first, ulong count)
        {
            for (ulong frame = first; frame < first + count && frame < _frameCount; frame++)
            {
                if (!IsUsed(frame))
                {
                    Set(frame);
                    _freeCount--;
                }
            }
        }

        public bool IsFree(ulong frame) => frame < _frameCount && !IsUsed(frame);

        public bool TryAllocate(out ulong frame)
        {
            ulong wordCount = WordCount(_frameCount);
            for (ulong scanned = 0; scanned < wordCount; scanned++)
            {
                ulong wordIndex = (_searchWord + scanned) % wordCount;
                ulong word = _words[wordIndex];
                if (word == ulong.MaxValue)
                    continue;

                int bit = LowestClearBit(word);
                ulong candidate = wordIndex * BitsPerWord + (ulong)bit;
                if (candidate >= _frameCount)
                    continue;

                Set(candidate);
                _freeCount--;
                _searchWord = wordIndex;
                frame = candidate;
                return true;
            }
            frame = 0;
            return false;
        }

        /// <summary>Allocates <paramref name="count"/> physically contiguous frames whose first frame index is a multiple of <paramref name="alignmentFrames"/>.</summary>
        public bool TryAllocateContiguous(ulong count, ulong alignmentFrames, out ulong first)
        {
            first = 0;
            if (count == 0 || alignmentFrames == 0)
                return false;

            for (ulong start = 0; start + count <= _frameCount; start += alignmentFrames)
            {
                ulong used = FirstUsedInRange(start, count);
                if (used == ulong.MaxValue)
                {
                    MarkUsed(start, count);
                    first = start;
                    return true;
                }
                // Skip past the blocking frame, staying aligned.
                ulong next = (used + 1 + alignmentFrames - 1) / alignmentFrames * alignmentFrames;
                start = next - alignmentFrames;
            }
            return false;
        }

        /// <returns>False if the frame is out of range or already free (a double free).</returns>
        public bool Free(ulong frame)
        {
            if (frame >= _frameCount || !IsUsed(frame))
                return false;
            Clear(frame);
            _freeCount++;
            ulong wordIndex = frame / BitsPerWord;
            if (wordIndex < _searchWord)
                _searchWord = wordIndex;
            return true;
        }

        private ulong FirstUsedInRange(ulong start, ulong count)
        {
            for (ulong frame = start; frame < start + count; frame++)
            {
                if (IsUsed(frame))
                    return frame;
            }
            return ulong.MaxValue;
        }

        private bool IsUsed(ulong frame) => (_words[frame / BitsPerWord] & (1UL << (int)(frame % BitsPerWord))) != 0;
        private void Set(ulong frame) => _words[frame / BitsPerWord] |= 1UL << (int)(frame % BitsPerWord);
        private void Clear(ulong frame) => _words[frame / BitsPerWord] &= ~(1UL << (int)(frame % BitsPerWord));

        private static ulong WordCount(ulong frameCount) => (frameCount + BitsPerWord - 1) / BitsPerWord;

        private static int LowestClearBit(ulong word)
        {
            ulong free = ~word;
            int bit = 0;
            while ((free & 1) == 0)
            {
                free >>= 1;
                bit++;
            }
            return bit;
        }
    }
}

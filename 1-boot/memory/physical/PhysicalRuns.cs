using System;

namespace OsNet.Kernel.Memory
{
    /// <summary>A virtual-to-physical translation and what the physical side holds, for <see cref="PhysicalRuns"/>.</summary>
    internal interface IPageTranslation
    {
        /// <returns>The physical address <paramref name="virtualAddress"/> maps to, or <see cref="ulong.MaxValue"/> if unmapped.</returns>
        ulong Translate(ulong virtualAddress);

        /// <summary>Whether the frame at <paramref name="physical"/> is RAM the frame allocator manages (not a device's memory, not the image's).</summary>
        bool IsRam(ulong physical);
    }

    /// <summary>
    /// The physical memory behind a virtual range, as runs of contiguous (physical, length): what a device is given to
    /// reach memory the CPU allocated elsewhere, such as a pinned GC array (<c>OsNetCap_PhysicalRuns</c>, OS-Plan.md D72).
    /// </summary>
    internal static class PhysicalRuns
    {
        private const ulong PageSize = 4096;

        /// <summary>
        /// Walks [<paramref name="address"/>, + <paramref name="bytes"/>) a page at a time, merging pages that are
        /// physically adjacent; run <c>i</c> goes to <paramref name="runs"/>[2i] (physical) and [2i + 1] (bytes) while it
        /// fits. The first run starts at <paramref name="address"/>'s own offset in its page, the last ends at the range's end.
        /// </summary>
        /// <returns>How many runs the range has (more than <paramref name="runs"/> holds: ask again with room); -1 when the
        /// range is empty or wraps, or any of its pages is unmapped or is not RAM.</returns>
        public static int Collect<T>(ref T translation, ulong address, ulong bytes, Span<ulong> runs) where T : struct, IPageTranslation
        {
            ulong end = address + bytes;
            if (bytes == 0 || end < address)
                return -1;
            int count = 0;
            ulong start = 0, length = 0;
            for (ulong at = address; at < end;)
            {
                ulong next = (at & ~(PageSize - 1)) + PageSize;
                ulong chunk = (next < end ? next : end) - at;
                ulong physical = translation.Translate(at);
                if (physical == ulong.MaxValue || !translation.IsRam(physical & ~(PageSize - 1)))
                    return -1;
                if (length != 0 && start + length == physical)
                {
                    length += chunk;
                }
                else
                {
                    if (length != 0)
                        Store(runs, count++, start, length);
                    start = physical;
                    length = chunk;
                }
                at += chunk;
            }
            Store(runs, count++, start, length);
            return count;
        }

        private static void Store(Span<ulong> runs, int index, ulong physical, ulong length)
        {
            if (2 * index + 1 < runs.Length)
            {
                runs[2 * index] = physical;
                runs[2 * index + 1] = length;
            }
        }
    }
}

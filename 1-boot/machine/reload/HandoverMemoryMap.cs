using System;
using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Reload
{
    /// <summary>A range the reload hands over in a type of its own: the image and its modules, or the handover's structures.</summary>
    internal struct MemoryClaim
    {
        public ulong Base;
        public ulong Length;
        public MemmapType Type;
    }

    /// <summary>
    /// The memory map a reloaded nucleus gets (Remote-Diagnostics-Plan.md §4): firmware's map as the first boot got it,
    /// with all the RAM the old nucleus used free again, except what the reload claims. Pure logic, shared with the host
    /// unit tests.
    /// </summary>
    /// <remarks>
    /// The old map's usable, bootloader-reclaimable and executable-and-modules entries are all RAM the bootloader or a
    /// nucleus gave out: they become usable, then each claim is cut out of them. Every other entry (reserved, ACPI,
    /// framebuffer, bad memory) is firmware's and passes unchanged. As Limine guarantees: sorted by base, usable and
    /// bootloader-reclaimable entries 4 KiB aligned and overlapping nothing; adjacent entries of a RAM type are merged.
    /// The sum of the three RAM types therefore stays the same from boot to boot (<see cref="RamBytes"/>).
    /// </remarks>
    internal static class HandoverMemoryMap
    {
        private const ulong PageBytes = 4096;

        public static bool IsRam(MemmapType type)
            => type == MemmapType.Usable || type == MemmapType.BootloaderReclaimable || type == MemmapType.ExecutableAndModules;

        /// <returns>The new map's entry count in <paramref name="result"/>, or -1 with <paramref name="error"/> set.</returns>
        public static int Build(ReadOnlySpan<MemmapEntry> original, ReadOnlySpan<MemoryClaim> claims, Span<MemmapEntry> result, out string error)
        {
            error = null;
            int count = 0;
            foreach (MemmapEntry entry in original)
            {
                MemmapEntry converted = entry;
                if (IsRam(entry.Type))
                {
                    ulong start = AlignUp(entry.Base), end = AlignDown(entry.Base + entry.Length);
                    if (end <= start)
                        continue;
                    converted = new MemmapEntry { Base = start, Length = end - start, Type = MemmapType.Usable };
                }
                if (converted.Length == 0)
                    continue;
                if (count == result.Length)
                    return Full(out error);
                result[count++] = converted;
            }
            Sort(result.Slice(0, count));
            count = Merge(result.Slice(0, count));

            foreach (MemoryClaim claim in claims)
            {
                if (claim.Length == 0)
                    continue;
                ulong claimEnd = claim.Base + AlignUp(claim.Length);
                int index = -1;
                for (int i = 0; i < count; i++)
                {
                    if (result[i].Type == MemmapType.Usable && claim.Base >= result[i].Base && claimEnd <= result[i].Base + result[i].Length)
                    {
                        index = i;
                        break;
                    }
                }
                if (index < 0 || claim.Base % PageBytes != 0)
                {
                    error = "a handed-over range is not within free RAM";
                    return -1;
                }
                MemmapEntry around = result[index];
                ulong aroundEnd = around.Base + around.Length;
                int pieces = (claim.Base > around.Base ? 1 : 0) + (claimEnd < aroundEnd ? 1 : 0);
                if (count + pieces > result.Length)
                    return Full(out error);
                result.Slice(index + 1, count - index - 1).CopyTo(result.Slice(index + 1 + pieces));
                count += pieces;
                int at = index;
                if (claim.Base > around.Base)
                    result[at++] = new MemmapEntry { Base = around.Base, Length = claim.Base - around.Base, Type = MemmapType.Usable };
                result[at++] = new MemmapEntry { Base = claim.Base, Length = claimEnd - claim.Base, Type = claim.Type };
                if (claimEnd < aroundEnd)
                    result[at] = new MemmapEntry { Base = claimEnd, Length = aroundEnd - claimEnd, Type = MemmapType.Usable };
            }
            return Merge(result.Slice(0, count));
        }

        /// <summary>RAM the map hands out in any form: usable, bootloader-reclaimable, executable and modules.</summary>
        public static ulong RamBytes(ReadOnlySpan<MemmapEntry> map)
        {
            ulong total = 0;
            foreach (MemmapEntry entry in map)
            {
                if (IsRam(entry.Type))
                    total += entry.Length;
            }
            return total;
        }

        private static int Full(out string error)
        {
            error = "the memory map has too many entries";
            return -1;
        }

        private static void Sort(Span<MemmapEntry> entries)
        {
            for (int i = 1; i < entries.Length; i++)
            {
                MemmapEntry key = entries[i];
                int j = i - 1;
                for (; j >= 0 && entries[j].Base > key.Base; j--)
                    entries[j + 1] = entries[j];
                entries[j + 1] = key;
            }
        }

        /// <summary>Joins adjacent entries of the same RAM type; returns the count left.</summary>
        private static int Merge(Span<MemmapEntry> entries)
        {
            int count = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                if (count > 0 && IsRam(entries[i].Type) && entries[count - 1].Type == entries[i].Type
                    && entries[count - 1].Base + entries[count - 1].Length == entries[i].Base)
                {
                    entries[count - 1].Length += entries[i].Length;
                    continue;
                }
                entries[count++] = entries[i];
            }
            return count;
        }

        private static ulong AlignUp(ulong value) => (value + PageBytes - 1) & ~(PageBytes - 1);
        private static ulong AlignDown(ulong value) => value & ~(PageBytes - 1);
    }
}

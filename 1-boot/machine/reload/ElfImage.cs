namespace OsNet.Kernel.Reload
{
    /// <summary>A nucleus executable's loadable segments, as Limine loads them: physically contiguous, one offset for all.</summary>
    internal unsafe struct ElfLayout
    {
        public const int MaxSegments = 8;

        public ulong Entry;
        /// <summary>The lowest segment's page: Limine's <c>virtual_base</c>, loaded at the image's physical base.</summary>
        public ulong VirtualBase;
        /// <summary>The page after the highest segment's last byte.</summary>
        public ulong VirtualEnd;
        public int SegmentCount;
        public fixed ulong FileOffset[MaxSegments];
        public fixed ulong Virtual[MaxSegments];
        public fixed ulong FileBytes[MaxSegments];
        public fixed ulong MemoryBytes[MaxSegments];
        /// <summary><c>p_flags</c>: <see cref="ElfImage.Executable"/>, <see cref="ElfImage.Writable"/>, <see cref="ElfImage.Readable"/>.</summary>
        public fixed uint Flags[MaxSegments];

        public ulong ImageBytes => VirtualEnd - VirtualBase;
    }

    /// <summary>
    /// Checks a nucleus ELF before a reload (Remote-Diagnostics-Plan.md §3.6, layer 1) and loads its segments. Pure logic,
    /// shared with the host unit tests.
    /// </summary>
    /// <remarks>
    /// Only what Limine loads for os.net's nucleus is accepted: a little-endian x86-64 ELF64 executable whose PT_LOAD
    /// segments lie in the top 2 GiB (Limine's higher-half rule), page-congruent with their file offsets and not
    /// overlapping, with the entry point in an executable segment.
    /// </remarks>
    internal static unsafe class ElfImage
    {
        public const uint Executable = 1, Writable = 2, Readable = 4;
        public const ulong HigherHalfBase = 0xFFFF_FFFF_8000_0000;

        private const ulong PageBytes = 4096;
        private const uint ProgramLoad = 1;
        private const ushort TypeExecutable = 2;
        private const ushort MachineX86_64 = 62;
        private const int HeaderBytes = 64;
        private const int ProgramHeaderBytes = 56;
        /// <summary>No nucleus is near this; a bound keeps a corrupt size from asking for all memory.</summary>
        private const ulong MaxImageBytes = 1UL << 30;

        /// <returns>Null when the file is a loadable nucleus, filling <paramref name="layout"/>; otherwise why not.</returns>
        public static string Parse(byte* file, ulong size, ElfLayout* layout)
        {
            *layout = default;
            if (size < HeaderBytes || file[0] != 0x7F || file[1] != (byte)'E' || file[2] != (byte)'L' || file[3] != (byte)'F')
                return "not an ELF file";
            if (file[4] != 2 || file[5] != 1 || file[6] != 1)
                return "not a little-endian ELF64 file of version 1";
            if (*(ushort*)(file + 16) != TypeExecutable || *(ushort*)(file + 18) != MachineX86_64)
                return "not an x86-64 executable";
            ulong programHeaders = *(ulong*)(file + 32);
            ushort entrySize = *(ushort*)(file + 54);
            ushort count = *(ushort*)(file + 56);
            if (entrySize != ProgramHeaderBytes || programHeaders > size || (ulong)count * ProgramHeaderBytes > size - programHeaders)
                return "program headers outside the file";
            layout->Entry = *(ulong*)(file + 24);
            layout->VirtualBase = ulong.MaxValue;
            for (int i = 0; i < count; i++)
            {
                byte* header = file + programHeaders + (ulong)i * ProgramHeaderBytes;
                if (*(uint*)header != ProgramLoad)
                    continue;
                ulong offset = *(ulong*)(header + 8);
                ulong address = *(ulong*)(header + 16);
                ulong fileBytes = *(ulong*)(header + 32);
                ulong memoryBytes = *(ulong*)(header + 40);
                if (memoryBytes == 0)
                    continue;
                if (layout->SegmentCount == ElfLayout.MaxSegments)
                    return "too many loadable segments";
                if (offset > size || fileBytes > size - offset)
                    return "a segment lies outside the file";
                if (fileBytes > memoryBytes || address < HigherHalfBase || memoryBytes > ulong.MaxValue - address)
                    return "a segment's sizes or address are impossible";
                if (address % PageBytes != offset % PageBytes)
                    return "a segment is not page-congruent with its file offset";
                int n = layout->SegmentCount++;
                layout->FileOffset[n] = offset;
                layout->Virtual[n] = address;
                layout->FileBytes[n] = fileBytes;
                layout->MemoryBytes[n] = memoryBytes;
                layout->Flags[n] = *(uint*)(header + 4);
                ulong start = address & ~(PageBytes - 1);
                ulong end = AlignUp(address + memoryBytes);
                if (start < layout->VirtualBase)
                    layout->VirtualBase = start;
                if (end > layout->VirtualEnd)
                    layout->VirtualEnd = end;
            }
            if (layout->SegmentCount == 0)
                return "no loadable segment";
            if (layout->ImageBytes > MaxImageBytes)
                return "the image is larger than 1 GiB";
            for (int a = 0; a < layout->SegmentCount; a++)
            {
                for (int b = a + 1; b < layout->SegmentCount; b++)
                {
                    if (layout->Virtual[a] < layout->Virtual[b] + layout->MemoryBytes[b] && layout->Virtual[b] < layout->Virtual[a] + layout->MemoryBytes[a])
                        return "segments overlap";
                }
            }
            for (int s = 0; s < layout->SegmentCount; s++)
            {
                if ((layout->Flags[s] & Executable) != 0 && layout->Entry >= layout->Virtual[s] && layout->Entry < layout->Virtual[s] + layout->MemoryBytes[s])
                    return null;
            }
            return "the entry point is not in an executable segment";
        }

        /// <summary>Copies each segment's file bytes to its place in <paramref name="image"/>, which holds <see cref="ElfLayout.ImageBytes"/> zeroed bytes.</summary>
        public static void Load(byte* file, ElfLayout* layout, byte* image)
        {
            for (int s = 0; s < layout->SegmentCount; s++)
            {
                new System.ReadOnlySpan<byte>(file + layout->FileOffset[s], (int)layout->FileBytes[s])
                    .CopyTo(new System.Span<byte>(image + (layout->Virtual[s] - layout->VirtualBase), (int)layout->FileBytes[s]));
            }
        }

        private static ulong AlignUp(ulong value) => (value + PageBytes - 1) & ~(PageBytes - 1);
    }
}

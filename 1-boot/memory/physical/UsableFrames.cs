using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Memory
{
    /// <summary>The frames of Limine's memory map that are RAM the frame allocator may hand out: its usable entries only.</summary>
    /// <remarks>
    /// The bitmap spans address 0 to the end of the highest usable entry, so it also covers the holes between entries
    /// (the PCI window below 4 GiB, firmware's reserved and ACPI ranges, the framebuffer): those frames stay in use, and
    /// are not counted as memory. Pure logic, shared with the host unit tests.
    /// </remarks>
    internal static unsafe class UsableFrames
    {
        /// <summary>Frames from address 0 to the end of the highest usable entry: what the bitmap must cover.</summary>
        public static ulong Span(MemmapResponse* memmap, ulong frameSize)
        {
            ulong highestUsableEnd = 0;
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type == MemmapType.Usable && entry->Base + entry->Length > highestUsableEnd)
                    highestUsableEnd = entry->Base + entry->Length;
            }
            return highestUsableEnd / frameSize;
        }

        /// <summary>Marks the whole frames of every usable entry free in <paramref name="frames"/>.</summary>
        /// <returns>How many frames that freed, each counted once where entries overlap.</returns>
        public static ulong MarkFree(ref FrameBitmap frames, MemmapResponse* memmap, ulong frameSize)
        {
            ulong freeBefore = frames.FreeCount;
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type != MemmapType.Usable)
                    continue;
                ulong first = (entry->Base + frameSize - 1) / frameSize;
                ulong end = (entry->Base + entry->Length) / frameSize;
                if (end > first)
                    frames.MarkFree(first, end - first);
            }
            return frames.FreeCount - freeBefore;
        }
    }
}

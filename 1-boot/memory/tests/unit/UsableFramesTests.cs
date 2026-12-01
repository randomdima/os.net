using System.Runtime.InteropServices;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.HostTests;

/// <summary>Which frames of a memory map the allocator counts and hands out: usable entries only, never the holes or firmware's ranges.</summary>
public sealed unsafe class UsableFramesTests : IDisposable
{
    private const ulong FrameSize = 4096;

    private readonly List<nint> _allocations = [];

    public void Dispose()
    {
        foreach (nint allocation in _allocations)
            NativeMemory.Free((void*)allocation);
    }

    private void* Allocate(ulong bytes)
    {
        void* block = NativeMemory.AllocZeroed((nuint)bytes);
        _allocations.Add((nint)block);
        return block;
    }

    private MemmapResponse* Map(params (ulong Base, ulong End, MemmapType Type)[] entries)
    {
        var response = (MemmapResponse*)Allocate((ulong)sizeof(MemmapResponse));
        var pointers = (MemmapEntry**)Allocate((ulong)(entries.Length * sizeof(MemmapEntry*)));
        var records = (MemmapEntry*)Allocate((ulong)(entries.Length * sizeof(MemmapEntry)));
        for (int i = 0; i < entries.Length; i++)
        {
            records[i] = new MemmapEntry { Base = entries[i].Base, Length = entries[i].End - entries[i].Base, Type = entries[i].Type };
            pointers[i] = &records[i];
        }
        response->EntryCount = (ulong)entries.Length;
        response->Entries = pointers;
        return response;
    }

    private FrameBitmap Bitmap(MemmapResponse* map)
    {
        ulong span = UsableFrames.Span(map, FrameSize);
        var bitmap = new FrameBitmap();
        bitmap.Initialize((ulong*)Allocate(FrameBitmap.StorageBytes(span)), span);
        return bitmap;
    }

    /// <summary>
    /// Shaped like a UEFI machine with 24 GiB: low memory, firmware's ranges and an iGPU carve-out below the PCI window,
    /// the framebuffer and MMIO in the window, the rest of RAM remapped above 4 GiB.
    /// </summary>
    [Fact]
    public void CountsUsableEntriesOnlyNotTheSpanWithItsHoles()
    {
        MemmapResponse* map = Map(
            (0x1000, 0x9F000, MemmapType.Usable),
            (0x9F000, 0x100000, MemmapType.Reserved),
            (0x100000, 0x8000_0000, MemmapType.Usable),
            (0x8000_0000, 0x8010_0000, MemmapType.AcpiReclaimable),
            (0x8010_0000, 0x8040_0000, MemmapType.AcpiNvs),
            (0x8040_0000, 0x8100_0000, MemmapType.BootloaderReclaimable),
            (0x8100_0000, 0x8400_0000, MemmapType.ExecutableAndModules),
            (0x8400_0000, 0xA000_0000, MemmapType.Reserved),
            (0xE100_0000, 0xE1E1_0000, MemmapType.Framebuffer),
            (0xFEC0_0000, 0x1_0000_0000, MemmapType.Reserved),
            (0x1_0000_0000, 0x5_A000_0000, MemmapType.Usable));
        FrameBitmap bitmap = Bitmap(map);

        ulong usable = UsableFrames.MarkFree(ref bitmap, map, FrameSize);

        const ulong expected = (0x9F000 - 0x1000 + 0x8000_0000 - 0x100000 + 0x5_A000_0000 - 0x1_0000_0000) / FrameSize;
        Assert.Equal(expected, usable);
        Assert.Equal(expected, bitmap.FreeCount);
        Assert.Equal(0x5_A000_0000 / FrameSize, bitmap.FrameCount);
        Assert.True(usable < bitmap.FrameCount, "the span includes the holes");
        foreach (ulong address in new ulong[] { 0, 0x9F000, 0x8000_0000, 0x8010_0000, 0x8040_0000, 0x8100_0000, 0x8400_0000, 0xC000_0000, 0xE100_0000, 0xFEC0_0000, 0xFFFF_F000 })
            Assert.False(bitmap.IsFree(address / FrameSize), $"frame at {address:x} is not usable RAM");
        foreach (ulong address in new ulong[] { 0x1000, 0x100000, 0x7FFF_F000, 0x1_0000_0000, 0x5_9FFF_F000 })
            Assert.True(bitmap.IsFree(address / FrameSize), $"frame at {address:x} is usable RAM");
    }

    [Fact]
    public void ExcludesPartialFramesAndCountsOverlapsOnce()
    {
        MemmapResponse* map = Map(
            (0x10_0800, 0x10_3800, MemmapType.Usable),
            (0x20_0000, 0x20_4000, MemmapType.Usable),
            (0x20_2000, 0x20_6000, MemmapType.Usable));
        FrameBitmap bitmap = Bitmap(map);

        ulong usable = UsableFrames.MarkFree(ref bitmap, map, FrameSize);

        Assert.Equal(2UL + 6UL, usable);
        Assert.False(bitmap.IsFree(0x10_0000 / FrameSize));
        Assert.False(bitmap.IsFree(0x10_3000 / FrameSize));
    }
}

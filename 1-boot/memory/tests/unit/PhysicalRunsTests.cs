using OsNet.Kernel.Memory;

namespace OsNet.Kernel.HostTests;

/// <summary>A virtual range's physical runs (<c>OsNetCap_PhysicalRuns</c>): adjacent pages merged, holes and non-RAM refused.</summary>
public sealed class PhysicalRunsTests
{
    private const ulong Page = 4096;
    private const ulong Base = 0x0000_1000_0020_0000;

    /// <summary>Pages of [<see cref="Base"/>, ...) mapped to the given frames; frames at or above <c>Device</c> are not RAM.</summary>
    private struct Pages(ulong[] frames) : IPageTranslation
    {
        public const ulong Device = 0xF000_0000;

        public readonly ulong Translate(ulong virtualAddress)
        {
            ulong index = (virtualAddress - Base) / Page;
            return virtualAddress < Base || index >= (ulong)frames.Length || frames[index] == 0 ? ulong.MaxValue : frames[index] + virtualAddress % Page;
        }

        public readonly bool IsRam(ulong physical) => physical < Device;
    }

    [Fact]
    public void AdjacentPagesMergeAndAGapStartsARun()
    {
        var pages = new Pages([0x10_0000, 0x10_1000, 0x10_2000, 0x40_0000, 0x40_1000, 0x20_0000]);
        ulong[] runs = new ulong[8];
        Assert.Equal(3, PhysicalRuns.Collect(ref pages, Base, 6 * Page, runs));
        Assert.Equal([0x10_0000, 3 * Page, 0x40_0000, 2 * Page, 0x20_0000, Page, 0, 0], runs);
    }

    [Fact]
    public void AnUnalignedRangeStartsAndEndsInsideItsPages()
    {
        var pages = new Pages([0x10_0000, 0x10_1000, 0x30_0000]);
        ulong[] runs = new ulong[4];
        Assert.Equal(2, PhysicalRuns.Collect(ref pages, Base + 0x800, 2 * Page, runs));
        Assert.Equal([0x10_0800, 2 * Page - 0x800, 0x30_0000, 0x800], runs);
    }

    [Fact]
    public void TooLittleRoomStillCountsEveryRun()
    {
        var pages = new Pages([0x10_0000, 0x30_0000, 0x50_0000]);
        ulong[] runs = new ulong[2];
        Assert.Equal(3, PhysicalRuns.Collect(ref pages, Base, 3 * Page, runs));
        Assert.Equal([0x10_0000, Page], runs);
        Assert.Equal(3, PhysicalRuns.Collect(ref pages, Base, 3 * Page, []));
    }

    [Fact]
    public void AnUnmappedPageOrDeviceMemoryRefusesTheRange()
    {
        var hole = new Pages([0x10_0000, 0, 0x10_2000]);
        Assert.Equal(-1, PhysicalRuns.Collect(ref hole, Base, 3 * Page, new ulong[6]));
        Assert.Equal(1, PhysicalRuns.Collect(ref hole, Base, Page, new ulong[2]));
        var device = new Pages([0x10_0000, Pages.Device]);
        Assert.Equal(-1, PhysicalRuns.Collect(ref device, Base, 2 * Page, new ulong[4]));
        Assert.Equal(-1, PhysicalRuns.Collect(ref device, Base, 0, new ulong[4]));
        Assert.Equal(-1, PhysicalRuns.Collect(ref device, ulong.MaxValue - Page + 1, 2 * Page, new ulong[4]));
    }
}

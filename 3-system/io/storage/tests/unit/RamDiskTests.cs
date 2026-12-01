using System.Runtime.InteropServices;
using OsNet.Drivers.Hardware;
using Xunit;

namespace OsNet.Kernel.HostTests;

/// <summary>The RAM disk over a boot module's bytes (Hardware-Plan.md H4), here over native memory.</summary>
public sealed unsafe class RamDiskTests : IDisposable
{
    private const int Sectors = 8;
    private readonly byte* _memory = (byte*)NativeMemory.AllocZeroed(Sectors * 512 + 100);

    public void Dispose() => NativeMemory.Free(_memory);

    [Fact]
    public void WritesLandInTheImageAndReadBack()
    {
        var disk = new RamDisk(_memory, Sectors * 512 + 100);
        Assert.Equal((ulong)Sectors, disk.SectorCount);
        byte[] written = Enumerable.Range(0, 1024).Select(i => (byte)i).ToArray();
        disk.Write(3, written);
        Assert.Equal(written[0], _memory[3 * 512]);
        Assert.Equal(written[1023], _memory[5 * 512 - 1]);
        var read = new byte[1024];
        disk.Read(3, read);
        Assert.Equal(written, read);
    }

    [Fact]
    public void RefusesWhatIsNotWholeSectorsInside()
    {
        var disk = new RamDisk(_memory, Sectors * 512 + 100);
        Assert.Throws<ArgumentOutOfRangeException>(() => disk.Read(Sectors, new byte[512]));
        Assert.Throws<ArgumentOutOfRangeException>(() => disk.Write(Sectors - 1, new byte[1024]));
        Assert.Throws<ArgumentOutOfRangeException>(() => disk.Read(ulong.MaxValue, new byte[512]));
        Assert.Throws<ArgumentException>(() => disk.Write(0, new byte[100]));
        disk.Read(Sectors - 1, new byte[512]);
        disk.Read(Sectors, Span<byte>.Empty);
    }
}

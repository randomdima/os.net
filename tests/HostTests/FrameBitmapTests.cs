using System.Runtime.InteropServices;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.HostTests;

public sealed unsafe class FrameBitmapTests : IDisposable
{
    private const ulong FrameCount = 1000;   // deliberately not a multiple of 64

    private readonly ulong* _storage = (ulong*)NativeMemory.AllocZeroed((nuint)FrameBitmap.StorageBytes(FrameCount));
    private FrameBitmap _bitmap;

    public FrameBitmapTests() => _bitmap.Initialize(_storage, FrameCount);

    public void Dispose() => NativeMemory.Free(_storage);

    [Fact]
    public void StartsFullyUsed()
    {
        Assert.Equal(0UL, _bitmap.FreeCount);
        Assert.False(_bitmap.TryAllocate(out _));
    }

    [Fact]
    public void AllocatesOnlyFreedFramesAndEachOnce()
    {
        _bitmap.MarkFree(100, 10);
        var seen = new HashSet<ulong>();
        while (_bitmap.TryAllocate(out ulong frame))
        {
            Assert.InRange(frame, 100UL, 109UL);
            Assert.True(seen.Add(frame), $"frame {frame} handed out twice");
        }
        Assert.Equal(10, seen.Count);
        Assert.Equal(0UL, _bitmap.FreeCount);
    }

    [Fact]
    public void NeverAllocatesBeyondFrameCount()
    {
        _bitmap.MarkFree(0, FrameCount + 50);
        Assert.Equal(FrameCount, _bitmap.FreeCount);
        ulong count = 0;
        while (_bitmap.TryAllocate(out ulong frame))
        {
            Assert.True(frame < FrameCount);
            count++;
        }
        Assert.Equal(FrameCount, count);
    }

    [Fact]
    public void FreeRejectsDoubleFreeAndOutOfRange()
    {
        _bitmap.MarkFree(10, 1);
        Assert.True(_bitmap.TryAllocate(out ulong frame));
        Assert.True(_bitmap.Free(frame));
        Assert.False(_bitmap.Free(frame));
        Assert.False(_bitmap.Free(FrameCount));
    }

    [Fact]
    public void FreedFrameIsReusedAfterSearchHintMovedPast()
    {
        _bitmap.MarkFree(0, 200);
        _bitmap.MarkUsed(0, 1);
        for (int i = 0; i < 150; i++)
            Assert.True(_bitmap.TryAllocate(out _));
        Assert.True(_bitmap.Free(5));
        Assert.True(_bitmap.TryAllocate(out ulong frame));
        Assert.True(frame == 5 || frame >= 151, $"unexpected frame {frame}");
    }

    [Theory]
    [InlineData(1UL, 1UL)]
    [InlineData(8UL, 16UL)]
    [InlineData(64UL, 64UL)]
    [InlineData(3UL, 512UL)]
    public void ContiguousRunsAreAlignedFreeAndMarkedUsed(ulong count, ulong alignment)
    {
        _bitmap.MarkFree(0, FrameCount);
        // Fragment the start so the first fit is not trivially frame 0.
        _bitmap.MarkUsed(0, 3);
        _bitmap.MarkUsed(520, 1);

        Assert.True(_bitmap.TryAllocateContiguous(count, alignment, out ulong first));
        Assert.Equal(0UL, first % alignment);
        for (ulong f = first; f < first + count; f++)
            Assert.False(_bitmap.IsFree(f));
        Assert.True(first >= 3);
        Assert.False(first <= 520 && 520 < first + count);
    }

    [Fact]
    public void ContiguousFailsWhenNoRunFits()
    {
        _bitmap.MarkFree(0, FrameCount);
        for (ulong f = 0; f < FrameCount; f += 10)
            _bitmap.MarkUsed(f, 1);
        Assert.False(_bitmap.TryAllocateContiguous(10, 1, out _));
        Assert.True(_bitmap.TryAllocateContiguous(9, 1, out ulong first));
        Assert.Equal(1UL, first);
    }

    [Fact]
    public void RandomisedOperationsKeepCountsConsistent()
    {
        var random = new Random(1234);
        var allocated = new HashSet<ulong>();
        _bitmap.MarkFree(1, FrameCount - 1);
        ulong initialFree = _bitmap.FreeCount;

        for (int step = 0; step < 20_000; step++)
        {
            if (allocated.Count > 0 && random.Next(3) == 0)
            {
                ulong victim = allocated.ElementAt(random.Next(allocated.Count));
                Assert.True(_bitmap.Free(victim));
                allocated.Remove(victim);
            }
            else if (_bitmap.TryAllocate(out ulong frame))
            {
                Assert.True(allocated.Add(frame), $"frame {frame} allocated twice");
                Assert.NotEqual(0UL, frame);
            }
            Assert.Equal(initialFree - (ulong)allocated.Count, _bitmap.FreeCount);
        }
    }
}

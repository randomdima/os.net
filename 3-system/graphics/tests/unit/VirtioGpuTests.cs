using OsNet.Drivers.Hardware;
using OsNet.Drivers.Virtio;

namespace OsNet.Kernel.HostTests;

/// <summary>The device-independent parts of the virtio-gpu 3D driver (GPU-Plan.md V2): region allocation, Venus encoding, fence timelines.</summary>
public class VirtioGpuTests
{
    [Fact]
    public void ALocksWaitEventIsMadeUpFront()
    {
        // Where Lock keeps its wait event (dotnet/runtime's Lock.cs): an AutoResetEvent once a waiter needed one.
        System.Reflection.FieldInfo waitEvent = typeof(Lock).GetField("_waitEventOrCondition", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var gate = new Lock();
        Assert.Null(waitEvent.GetValueDirect(__makeref(gate)));
        OsNet.Drivers.Hardware.LockWaitEvents.Prepare(gate);
        Assert.IsType<AutoResetEvent>(waitEvent.GetValueDirect(__makeref(gate)));
        long before = GC.GetAllocatedBytesForCurrentThread();
        lock (gate)
        {
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void AllocatesFirstFitAlignedAndMergesFreedRanges()
    {
        var ranges = new RangeAllocator(1 << 20, 4096);
        Assert.Equal(0UL, ranges.Allocate(100));                    // rounded up to a page
        Assert.Equal(4096UL, ranges.Allocate(8192));
        Assert.Equal(12288UL, ranges.Allocate(4096));
        ranges.Free(0, 100);
        ranges.Free(12288, 4096);
        Assert.Equal(0UL, ranges.Allocate(4096));                    // first fit reuses the hole at 0
        Assert.Equal(12288UL, ranges.Allocate(4096 * 2));            // merged with the rest after 12288
        ranges.Free(0, 4096);
        ranges.Free(4096, 8192);
        ranges.Free(12288, 8192);
        Assert.Equal(1UL << 20, ranges.FreeBytes);
        Assert.Equal(0UL, ranges.Allocate(1 << 20));                 // all merged back into one range
    }

    [Fact]
    public void RefusesWhatDoesNotFitAndDoubleFrees()
    {
        var ranges = new RangeAllocator(64 << 10, 4096);
        Assert.Equal(RangeAllocator.None, ranges.Allocate((64 << 10) + 1));
        Assert.Equal(RangeAllocator.None, ranges.Allocate(0));
        ulong a = ranges.Allocate(32 << 10);
        Assert.Equal(RangeAllocator.None, ranges.Allocate(48 << 10));
        ranges.Free(a, 32 << 10);
        Assert.Throws<ArgumentException>(() => ranges.Free(a, 4096));
        Assert.Throws<ArgumentException>(() => ranges.Free(60 << 10, 8192));
    }

    /// <summary>Byte layouts as venus-protocol's generated encoder writes them (type, flags, then arguments; sizes and pointers as 64 bits).</summary>
    [Fact]
    public void EncodesTheReplyStreamCommandsAsVenusProtocolDoes()
    {
        var bytes = new byte[64];
        Assert.Equal(VenusCommands.SetReplyCommandStreamBytes, VenusCommands.WriteSetReplyCommandStream(bytes, 7, 0x1000, 0x2000));
        Assert.Equal(Words(178, 0, 1, 0, 7, 0x1000, 0, 0x2000, 0), bytes[..36]);
        Assert.Equal(VenusCommands.SeekReplyCommandStreamBytes, VenusCommands.WriteSeekReplyCommandStream(bytes, 24));
        Assert.Equal(Words(179, 0, 24, 0), bytes[..16]);
        Assert.Equal(VenusCommands.EnumerateInstanceVersionBytes, VenusCommands.WriteEnumerateInstanceVersion(bytes));
        Assert.Equal(Words(137, 1, 1, 0), bytes[..16]);
        VenusCommands.WriteEnumerateInstanceVersion(bytes, reply: false);
        Assert.Equal(Words(137, 0, 1, 0), bytes[..16]);
        Assert.Equal(VenusCommands.ExecuteCommandStreamsBytes, VenusCommands.WriteExecuteCommandStreams(bytes, 7, 0, 16));
        Assert.Equal(Words(180, 0, 1, 1, 0, 7, 0, 0, 16, 0, 0, 0, 0, 0, 0, 0), bytes);
    }

    [Fact]
    public void DecodesTheVersionReply()
    {
        byte[] reply = Words(137, 0, 1, 0, 1u << 22 | 4u << 12 | 334);
        Assert.True(VenusCommands.TryReadEnumerateInstanceVersionReply(reply, out int result, out uint version));
        Assert.Equal((0, "1.4.334"), (result, VenusCapset.VulkanVersion(version)));
        Assert.False(VenusCommands.TryReadEnumerateInstanceVersionReply(Words(138, 0, 1, 0, 0), out _, out _));
        Assert.False(VenusCommands.TryReadEnumerateInstanceVersionReply(Words(137, 0, 0, 0, 0), out _, out _));      // no pointer
    }

    [Fact]
    public void ParsesTheVenusCapset()
    {
        var words = new uint[5 + 32 + 4];
        (words[0], words[1], words[2], words[3], words[4]) = (3, 1u << 22 | 4u << 12 | 330, 1, 3, 1);
        (words[37], words[38], words[39]) = (1, 1, 0);
        Assert.True(VenusCapset.TryParse(Words(words), out VenusCapset capset));
        Assert.Equal(new VenusCapset(3, 1u << 22 | 4u << 12 | 330, 1, 3, true, true, true, false), capset);
        Assert.True(VenusCapset.TryParse(Words(words[..5]), out capset));      // an older renderer's shorter capset
        Assert.False(capset.AllowVkWaitSyncs);
        Assert.False(VenusCapset.TryParse(new byte[8], out _));
    }

    [Fact]
    public async Task CompletesWaitersInOrderAndReusesThem()
    {
        var ring = new VirtioGpuFenceTimeline(0);
        ring.Submitted(5);
        ValueTask five = ring.WaitAsync(5);
        ValueTask three = ring.WaitAsync(3);
        Assert.False(five.IsCompleted);
        ring.Complete(3);
        await three;
        Assert.False(five.IsCompleted);
        ring.Complete(5);
        await five;
        Assert.True(ring.WaitAsync(4).IsCompletedSuccessfully);           // reached already
        ring.Wait(5);
        ring.Complete(4);                                                   // late: counted, not moving the timeline back
        Assert.Equal((5L, 1L, 3L), (ring.CompletedFence, ring.OutOfOrder, ring.Completions));

        for (int i = 0; i < 3; i++)                                         // the pooled waiter is reused
        {
            ValueTask next = ring.WaitAsync(6 + i);
            ring.Complete(6 + i);
            await next;
        }
    }

    [Fact]
    public async Task AFailureFailsEveryWaiterForGood()
    {
        var ring = new VirtioGpuFenceTimeline(1);
        ValueTask pending = ring.WaitAsync(2);
        ring.Fail(2, new VirtioGpuException(VirtioGpuException.InvalidParameter, "bad submission"));
        await Assert.ThrowsAsync<VirtioGpuException>(async () => await pending);
        Assert.Throws<VirtioGpuException>(() => ring.Wait(1));
        await Assert.ThrowsAsync<VirtioGpuException>(async () => await ring.WaitAsync(9));
    }

    [Fact]
    public async Task ACancelledWaitEndsWithoutTheFence()
    {
        var ring = new VirtioGpuFenceTimeline(0);
        using var cancellation = new CancellationTokenSource();
        ValueTask pending = ring.WaitAsync(1, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        ring.Complete(1);
        await ring.WaitAsync(1);
    }

    [Fact]
    public void ABlockedWaiterWakesOnCompletion()
    {
        var ring = new VirtioGpuFenceTimeline(0);
        var waiter = new Thread(() => ring.Wait(3));
        waiter.Start();
        Thread.Sleep(50);
        ring.Complete(3);
        Assert.True(waiter.Join(5000));
    }

    private static byte[] Words(params uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            BitConverter.GetBytes(words[i]).CopyTo(bytes, i * 4);
        return bytes;
    }
}

/// <summary>Counts the process's allocations, so it runs alone (<see cref="AllocationCollection"/>).</summary>
[Collection(AllocationCollection.Name)]
public class FenceAllocationTests
{
    /// <summary>
    /// Awaiting a fence another thread completes allocates nothing once the waiter pool is warm: the continuation is
    /// queued as the async method's own box (GPU-Plan.md §4.5a).
    /// </summary>
    [Fact]
    public async Task AwaitingAFenceAllocatesNothingOnceWarm()
    {
        var ring = new VirtioGpuFenceTimeline(0);
        using var requested = new SemaphoreSlim(0);
        long next = 0;
        var completer = new Thread(() =>
        {
            while (true)
            {
                requested.Wait();
                long fence = Interlocked.Read(ref next);
                if (fence < 0)
                    return;
                ring.Complete(fence);
            }
        });
        completer.Start();
        long allocated = await Loop(1000);
        allocated = await Loop(20000);
        Interlocked.Exchange(ref next, -1);
        requested.Release();
        completer.Join();
        Assert.True(allocated < 20000, $"{allocated} B for 20000 awaits");         // the thread pool's own, not per await

        async Task<long> Loop(int count)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < count; i++)
            {
                long fence = Interlocked.Increment(ref next);
                ValueTask wait = ring.WaitAsync(fence);
                requested.Release();
                await wait;
            }
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationCollection
{
    public const string Name = "allocation counting";
}

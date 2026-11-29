using OsNet.Kernel.Execution;

namespace OsNet.Kernel.HostTests;

public sealed class AddressMapTests
{
    [Fact]
    public void FindsWhatWasAddedAndNothingElse()
    {
        var map = new AddressMap<string>();
        for (nint key = 8; key <= 8 * 2000; key += 8)
            map.GetOrAdd(key, key.ToString());
        for (nint key = 8; key <= 8 * 2000; key += 8)
            Assert.Equal(key.ToString(), map.Get(key));
        Assert.Null(map.Get(8 * 2001));
        Assert.Null(map.Get(4));
    }

    [Fact]
    public void KeepsTheFirstValueForAKey()
    {
        var map = new AddressMap<string>();
        Assert.Equal("first", map.GetOrAdd(64, "first"));
        Assert.Equal("first", map.GetOrAdd(64, "second"));
        Assert.Equal("first", map.Get(64));
    }

    [Fact]
    public async Task ReadersSeeCompleteEntriesWhileTheMapGrows()
    {
        var map = new AddressMap<object>();
        const int Count = 20000;
        var values = new object[Count + 1];
        for (int i = 1; i <= Count; i++)
            values[i] = new object();
        int added = 0;
        var writer = Task.Run(() =>
        {
            for (int i = 1; i <= Count; i++)
            {
                map.GetOrAdd(i * 16, values[i]);
                Volatile.Write(ref added, i);
            }
        });
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref added) < Count)
            {
                int known = Volatile.Read(ref added);
                for (int i = Math.Max(1, known - 50); i <= known; i++)
                    Assert.Same(values[i], map.Get(i * 16));
            }
        })).ToArray();
        await Task.WhenAll([writer, .. readers]);
    }
}

using System.Diagnostics;
using OsNet.Devices;
using OsNet.Storage;

namespace OsNet.Kernel.HostTests;

/// <summary>A disk in memory: whole sectors, counting the requests that reach it.</summary>
internal sealed class MemoryBlockDevice(byte[] image) : IBlockDevice
{
    public int SectorSize => 512;
    public ulong SectorCount => (ulong)image.Length / 512;
    public int Requests { get; private set; }

    public void Read(ulong sector, Span<byte> destination)
    {
        Check(sector, destination.Length);
        Requests++;
        image.AsSpan((int)sector * 512, destination.Length).CopyTo(destination);
    }

    public void Write(ulong sector, ReadOnlySpan<byte> source)
    {
        Check(sector, source.Length);
        Requests++;
        source.CopyTo(image.AsSpan((int)sector * 512));
    }

    public ValueTask ReadAsync(ulong sector, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        Read(sector, destination.Span);
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAsync(ulong sector, ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
    {
        Write(sector, source.Span);
        return ValueTask.CompletedTask;
    }

    private void Check(ulong sector, int bytes)
    {
        if (bytes % 512 != 0 || sector + (ulong)bytes / 512 > SectorCount)
            throw new ArgumentOutOfRangeException(nameof(sector));
    }
}

/// <summary>
/// FAT over an in-memory disk that mkfs.fat and mtools built, as the data disk is built, checked afterwards with
/// fsck.fat (dosfstools and mtools are build prerequisites).
/// </summary>
public sealed class FatTests : IDisposable
{
    private const string Pattern = "0123456789abcdef";
    private const string Readme = "os.net data disk\nRead through virtio-blk and FAT32.\n";

    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "fat-" + Guid.NewGuid().ToString("N"));
    private readonly string _imagePath;
    private readonly byte[] _image;
    private readonly MemoryBlockDevice _device;

    public FatTests()
    {
        Directory.CreateDirectory(_directory);
        _imagePath = Path.Combine(_directory, "disk.img");
        using (FileStream file = File.Create(_imagePath))
            file.SetLength(40L * 1024 * 1024);
        Run("mkfs.fat", "-F", "32", "-s", "1", "-n", "TEST", _imagePath);
        string readme = Path.Combine(_directory, "readme.txt");
        File.WriteAllText(readme, Readme);
        string pattern = Path.Combine(_directory, "pattern.bin");
        File.WriteAllText(pattern, string.Concat(Enumerable.Repeat(Pattern, 1280)));
        Run("mmd", "-i", _imagePath, "::/docs");
        Run("mcopy", "-i", _imagePath, readme, "::/readme.txt");
        Run("mcopy", "-i", _imagePath, readme, "::/docs/nested.txt");
        Run("mcopy", "-i", _imagePath, pattern, "::/docs/A long file name.bin");
        _image = File.ReadAllBytes(_imagePath);
        _device = new MemoryBlockDevice(_image);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{program}: {output}");
    }

    /// <summary>The image as the driver left it passes fsck.fat.</summary>
    private void AssertConsistent(byte[] image = null)
    {
        File.WriteAllBytes(_imagePath, image ?? _image);
        Run("fsck.fat", "-n", _imagePath);
    }

    /// <summary>The fixture's image with a file of <paramref name="bytes"/> zeros copied in by mtools, as a new disk.</summary>
    private MemoryBlockDevice WithFiller(long bytes, out byte[] image)
    {
        string filler = Path.Combine(_directory, "filler.bin");
        using (FileStream file = File.Create(filler))
            file.SetLength(bytes);
        Run("mcopy", "-i", _imagePath, filler, "::/filler.bin");
        image = File.ReadAllBytes(_imagePath);
        return new MemoryBlockDevice(image);
    }

    /// <summary>
    /// Uploads into one directory as the admin service's <c>PUT /files</c> does (a <c>.part</c> file written in pieces,
    /// then renamed over the name), on a volume three quarters full, until the directory's clusters lie scattered among
    /// its files': the device requests per file stay as few for the last file as for the first. With one cached FAT
    /// sector and directories read from the disk at every lookup, each file cost a walk of its directory's chain, a FAT
    /// sector per cluster, several times per write, and the reload image's upload made 159,219 requests (Tech-Debt S97).
    /// </summary>
    [Fact]
    public void UploadsIntoAFilledVolumeInFewRequestsPerFile()
    {
        MemoryBlockDevice device = WithFiller(30L * 1024 * 1024, out byte[] image);
        var files = new Vfs();
        files.Mount(new FatFileSystem(FatVolume.Mount(device)!, "disk", device: 2).Root);
        Assert.Equal(0, files.Resolve("/disk", out _)!.Create("upload", directory: true, out VfsNode upload));
        var data = new byte[20_000];
        new Random(9).NextBytes(data);
        var perFile = new List<int>();
        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < 60; i++)
            {
                int before = device.Requests;
                string name = $"System.Some.Assembly.Number{i}.dll";
                Assert.Equal(0, upload.Create(name + ".part", directory: false, out VfsNode part));
                for (int offset = 0; offset < data.Length; offset += 4096)
                    Assert.Equal(0, part.Write(offset, data.AsSpan(offset, Math.Min(4096, data.Length - offset))));
                Assert.Equal(0, part.MoveTo(upload, name));
                perFile.Add(device.Requests - before);
            }
        }
        Assert.True(perFile.Max() <= 60, $"requests per file: first {perFile[0]}, most {perFile.Max()}, last {perFile[^1]}");

        var back = new byte[data.Length];
        Assert.Equal(data.Length, files.Resolve("/disk/upload/System.Some.Assembly.Number59.dll", out _)!.Read(0, back));
        Assert.True(back.AsSpan().SequenceEqual(data));
        AssertConsistent(image);
    }

    /// <summary>
    /// A fresh mount of a full volume finds free space where FAT32's FSInfo says it starts, instead of reading the FAT's
    /// entries for every used cluster before its first allocation.
    /// </summary>
    [Fact]
    public void FirstWriteAfterMountStartsAtTheFreeSpaceHint()
    {
        MemoryBlockDevice device = WithFiller(30L * 1024 * 1024, out byte[] image);
        FatVolume volume = FatVolume.Mount(device)!;
        int before = device.Requests;
        FatVolume.Entry file = volume.Create(volume.Root, "after.bin", isDirectory: false);
        volume.Write(file, 0, new byte[3000]);
        Assert.True(device.Requests - before <= 20, $"{device.Requests - before} requests for a first small file");
        AssertConsistent(image);
    }

    [Fact]
    public void ReadsWhatMtoolsWrote()
    {
        FatVolume volume = FatVolume.Mount(_device)!;
        Assert.True(volume.IsFat32);
        FatVolume.Entry readme = volume.Find("/README.TXT")!.Value;
        Assert.Equal((uint)Readme.Length, readme.Size);
        var text = new byte[64];
        int read = volume.Read(readme, 0, text);
        Assert.Equal(Readme, System.Text.Encoding.ASCII.GetString(text, 0, read));
        Assert.Equal((uint)Readme.Length, volume.Find("docs/nested.txt")!.Value.Size);

        FatVolume.Entry pattern = volume.Find("docs/A long file name.bin")!.Value;
        Assert.Equal(20480u, pattern.Size);
        var chunk = new byte[5000];
        Assert.Equal(5000, volume.Read(pattern, 12345, chunk));
        for (int i = 0; i < chunk.Length; i++)
            Assert.Equal((byte)Pattern[(12345 + i) % 16], chunk[i]);
        Assert.Equal(0, volume.Read(pattern, 20480, chunk));
        Assert.Equal(new[] { "A long file name.bin", "nested.txt" }, volume.List(volume.Find("docs")!.Value).Select(e => e.Name).Order());
    }

    /// <summary>Whole clusters go to the device as runs; a cursor carries a sequential reader from call to call.</summary>
    [Fact]
    public void ReadsAdjacentClustersInOneRequest()
    {
        FatVolume volume = FatVolume.Mount(_device)!;
        FatVolume.Entry pattern = volume.Find("docs/A long file name.bin")!.Value;
        var cursor = new FatVolume.ChainCursor();
        var all = new byte[20480];
        int before = _device.Requests;
        for (int offset = 0; offset < all.Length; offset += 4096)
            Assert.Equal(4096, volume.Read(pattern, offset, all.AsSpan(offset, 4096), cursor));
        Assert.True(_device.Requests - before <= 10, $"{_device.Requests - before} requests for 40 sectors in 5 reads");
        Assert.Equal(string.Concat(Enumerable.Repeat(Pattern, 1280)), System.Text.Encoding.ASCII.GetString(all));
    }

    [Fact]
    public void CreatesWritesTruncatesAndDeletes()
    {
        FatVolume volume = FatVolume.Mount(_device)!;
        FatVolume.Entry file = volume.Create(volume.Root, "Written by the host.txt", isDirectory: false);
        var data = new byte[3000];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)('a' + i % 26);
        var cursor = new FatVolume.ChainCursor();
        file = volume.Write(file, 0, data, cursor);
        file = volume.Write(file, 2990, "XYZ\0\0\0\0\0\0\0!?"u8, cursor);
        Assert.Equal(3002u, file.Size);

        FatVolume fresh = FatVolume.Mount(_device)!;
        FatVolume.Entry reread = fresh.Find("written BY the host.TXT")!.Value;
        var back = new byte[3002];
        Assert.Equal(3002, fresh.Read(reread, 0, back));
        Assert.True(back[0] == 'a' && back[2989] == data[2989] && back[2990] == 'X' && back[3001] == '?');

        file = volume.SetLength(file, 10, cursor);
        file = volume.SetLength(file, 1000, cursor);
        var extended = new byte[1000];
        volume.Read(file, 0, extended);
        Assert.True(extended[9] == 'j' && extended.AsSpan(10).IndexOfAnyExcept((byte)0) < 0, "extension reads as zeros");

        // A write past the end leaves a gap of zeros.
        file = volume.Write(file, 5000, "end"u8, cursor);
        var gap = new byte[5003];
        Assert.Equal(5003, volume.Read(file, 0, gap));
        Assert.True(gap.AsSpan(1000, 4000).IndexOfAnyExcept((byte)0) < 0 && gap[5002] == 'd');

        FatVolume.Entry directory = volume.Create(volume.Root, "many", isDirectory: true);
        for (int i = 0; i < 40; i++)
            volume.Create(directory, "file number " + i + " with a long name.dat", isDirectory: false);
        Assert.Equal(40, volume.List(directory).Count);
        Assert.NotNull(volume.Find("many/file number 39 with a long name.dat"));
        var refused = Assert.Throws<FatVolume.FatException>(() => volume.Delete(directory));
        Assert.Equal(Errno.ENOTEMPTY, refused.Errno);
        AssertConsistent();

        foreach (FatVolume.Entry entry in volume.List(directory))
            volume.Delete(entry);
        volume.Delete(directory);
        volume.Delete(file);
        Assert.Null(volume.Find("many"));
        Assert.Null(volume.Find("Written by the host.txt"));
        AssertConsistent();
    }

    /// <summary>A file written sequentially in small pieces across many clusters, then rewritten in the middle.</summary>
    [Fact]
    public void WritesSequentiallyAcrossClusters()
    {
        FatVolume volume = FatVolume.Mount(_device)!;
        FatVolume.Entry file = volume.Create(volume.Root, "stream.bin", isDirectory: false);
        var cursor = new FatVolume.ChainCursor();
        var expected = new byte[300_000];
        new Random(5).NextBytes(expected);
        for (int offset = 0; offset < expected.Length; offset += 7000)
            file = volume.Write(file, offset, expected.AsSpan(offset, Math.Min(7000, expected.Length - offset)), cursor);
        new Random(6).NextBytes(expected.AsSpan(100_000, 50_000));
        file = volume.Write(file, 100_000, expected.AsSpan(100_000, 50_000), cursor);
        var back = new byte[expected.Length];
        Assert.Equal(expected.Length, FatVolume.Mount(_device)!.Read(volume.Find("stream.bin")!.Value, 0, back));
        Assert.True(back.AsSpan().SequenceEqual(expected));
        AssertConsistent();
    }

    /// <summary>
    /// A large file written in one call to a temporary name, then renamed over an older copy, as the host writes the JIT
    /// code cache: a fresh mount reads it back whole.
    /// </summary>
    [Fact]
    public void ReplacesALargeFileByRename()
    {
        var files = new Vfs();
        files.Mount(new FatFileSystem(FatVolume.Mount(_device)!, "disk", device: 2).Root);
        VfsNode disk = files.Resolve("/disk", out _)!;
        var expected = new byte[2_000_000];
        new Random(7).NextBytes(expected);
        foreach (int length in new[] { 1_500_000, expected.Length })
        {
            Assert.Equal(0, disk.Create("cache.new", directory: false, out _));
            VfsNode written = files.Resolve("/disk/cache.new", out _)!;
            Assert.Equal(0, written.Write(0, expected.AsSpan(0, length)));
            Assert.Equal(0, written.MoveTo(disk, "cache.bin"));
        }
        var fresh = new Vfs();
        fresh.Mount(new FatFileSystem(FatVolume.Mount(_device)!, "disk", device: 2).Root);
        VfsNode reread = fresh.Resolve("/disk/cache.bin", out _)!;
        var back = new byte[expected.Length];
        Assert.Equal(expected.Length, reread.Read(0, back));
        Assert.True(back.AsSpan().SequenceEqual(expected));
        AssertConsistent();
    }

    /// <summary>
    /// A private directory (the host's JIT code cache) is out of reach for callers the predicate refuses, by any path or
    /// spelling of it, and reachable for the others.
    /// </summary>
    [Fact]
    public void PrivateDirectoryRefusesOthers()
    {
        var files = new Vfs();
        files.Mount(new FatFileSystem(FatVolume.Mount(_device)!, "disk", device: 2).Root);
        VfsNode disk = files.Resolve("/disk", out _)!;
        Assert.Equal(0, disk.Create("cache", directory: true, out _));
        VfsNode cache = files.Resolve("/disk/cache", out _)!;
        Assert.Equal(0, cache.Create("shared.jitcache", directory: false, out _));
        bool host = false;
        files.MayEnterPrivate = () => host;
        files.MakePrivate(cache);
        foreach (string path in new[] { "/disk/cache", "/disk/CACHE/shared.jitcache", "/disk/./x/../cache/shared.jitcache", "disk//cache" })
        {
            Assert.Null(files.Resolve(path, out int error));
            Assert.Equal(Errno.EACCES, error);
        }
        Assert.Null(files.ResolveParent("/disk/cache/planted.jitcache", out _, out int parentError));
        Assert.Equal(Errno.EACCES, parentError);
        Assert.NotNull(files.Resolve("/disk", out _));
        host = true;
        Assert.NotNull(files.Resolve("/disk/cache/shared.jitcache", out _));
        AssertConsistent();
    }

    [Fact]
    public void ReplacesFilesAcrossMounts()
    {
        var random = new Random(8);
        for (int mount = 0; mount < 3; mount++)
        {
            var files = new Vfs();
            files.Mount(new FatFileSystem(FatVolume.Mount(_device)!, "disk", device: 2).Root);
            VfsNode disk = files.Resolve("/disk", out _)!;
            if (files.Resolve("/disk/cache", out _) == null)
                Assert.Equal(0, disk.Create("cache", directory: true, out _));
            VfsNode cache = files.Resolve("/disk/cache", out _)!;
            foreach ((string name, int length) in new[] { ("a.jitcache", 512), ("shared.jitcache", 1_900_000 + mount * 100_000), ("g.jitcache", 31_001) })
            {
                if (files.Resolve("/disk/cache/" + name, out _) is VfsNode old)
                {
                    var previous = new byte[old.Length];
                    Assert.Equal((int)old.Length, old.Read(0, previous));
                }
                Assert.Equal(0, cache.Create(name + ".new", directory: false, out _));
                VfsNode written = files.Resolve("/disk/cache/" + name + ".new", out _)!;
                var data = new byte[length];
                random.NextBytes(data);
                Assert.Equal(0, written.Write(0, data));
                Assert.Equal(0, written.MoveTo(cache, name));
            }
            AssertConsistent();
        }
    }

    /// <summary>Two lookups of one file share its node: both writers extend one chain, renames show, unlink makes both stale.</summary>
    [Fact]
    public void HandlesShareAFile()
    {
        var files = new Vfs();
        files.Mount(new FatFileSystem(FatVolume.Mount(_device)!, "disk", device: 2).Root);
        VfsNode disk = files.Resolve("/disk", out _)!;
        Assert.Equal(0, disk.Create("shared.txt", directory: false, out _));
        VfsNode first = files.Resolve("/disk/shared.txt", out _)!;
        VfsNode second = files.Resolve("/disk/SHARED.TXT", out _)!;
        Assert.Same(first, second);

        Assert.Equal(0, first.Write(0, "hello"u8));
        Assert.Equal(0, second.Write(5, " world"u8));
        var back = new byte[11];
        Assert.Equal(11, first.Read(0, back));
        Assert.Equal("hello world", System.Text.Encoding.ASCII.GetString(back));

        Assert.Equal(0, first.MoveTo(disk, "renamed.txt"));
        Assert.Equal("renamed.txt", second.Name);
        Assert.Same(first, files.Resolve("/disk/renamed.txt", out _));

        Assert.Equal(0, disk.Remove("renamed.txt"));
        Assert.Equal(Errno.ENOENT, second.Write(0, "late"u8));
        Assert.Equal(0, first.Read(0, back));
        Assert.Null(files.Resolve("/disk/renamed.txt", out int error));
        Assert.Equal(Errno.ENOENT, error);
        AssertConsistent();
    }

    [Fact]
    public void ResolvesThroughMounts()
    {
        var files = new Vfs();
        files.Mount(new FatFileSystem(FatVolume.Mount(_device)!, "disk", device: 2).Root);
        Assert.Equal(new[] { "disk" }, files.Root.Children().Select(n => n.Name));
        Assert.Equal(52, files.Resolve("/disk/docs/../readme.txt", out _)!.Length);
        Assert.Null(files.Resolve("/disk/readme.txt/x", out int notDirectory));
        Assert.Equal(Errno.ENOTDIR, notDirectory);
        Assert.Equal(Errno.EEXIST, files.Mount(new FatFileSystem(FatVolume.Mount(_device)!, "disk", device: 3).Root));
        Assert.True(files.Unmount("disk"));
        Assert.Null(files.Resolve("/disk", out _));
    }
}

using System.IO.Compression;
using System.Text;
using OsNet.Platform;
using static OsNet.Platform.CompressionNative;

namespace OsNet.Kernel.HostTests;

/// <summary>The System.IO.Compression shim (<see cref="CompressionNative"/>), differentially against the host's zlib through the BCL.</summary>
public sealed unsafe class CompressionTests
{
    private const int RawBits = -15, ZlibBits = 15, GzipBits = 31, DetectBits = 47;

    public static TheoryData<string> Inputs => new() { "empty", "text", "random", "runs" };

    private static byte[] Input(string kind)
    {
        var random = new Random(11);
        switch (kind)
        {
            case "empty":
                return [];
            case "random":
            {
                var bytes = new byte[100_000];
                random.NextBytes(bytes);
                return bytes;
            }
            case "runs":
                return Enumerable.Range(0, 1_000_000).Select(i => (byte)(i / 5000)).ToArray();
            default:
            {
                string[] words = ["display", "settings", "network", "window", "panel", "the", "of", "Venus", "frame", "\n"];
                var text = new StringBuilder();
                while (text.Length < 300_000)
                    text.Append(words[random.Next(words.Length)]).Append(' ');
                return Encoding.ASCII.GetBytes(text.ToString());
            }
        }
    }

    private static byte[] HostCompress(byte[] data, int windowBits, CompressionLevel level)
    {
        var output = new MemoryStream();
        using (Stream stream = windowBits switch
        {
            RawBits => new DeflateStream(output, level, leaveOpen: true),
            ZlibBits => new ZLibStream(output, level, leaveOpen: true),
            _ => new GZipStream(output, level, leaveOpen: true),
        })
            stream.Write(data);
        return output.ToArray();
    }

    private static byte[] HostDecompress(byte[] data, int windowBits)
    {
        var output = new MemoryStream();
        using Stream stream = windowBits switch
        {
            RawBits => new DeflateStream(new MemoryStream(data), CompressionMode.Decompress),
            ZlibBits => new ZLibStream(new MemoryStream(data), CompressionMode.Decompress),
            _ => new GZipStream(new MemoryStream(data), CompressionMode.Decompress),
        };
        stream.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>Inflates <paramref name="data"/> fed <paramref name="inChunk"/> bytes at a time into <paramref name="outChunk"/>-byte buffers; the final code and the unused input.</summary>
    private static (byte[] Output, int Code, int Unused) Inflate(byte[] data, int windowBits, int inChunk, int outChunk)
    {
        var stream = new ZStream();
        Assert.Equal(Ok, InflateInit2(&stream, windowBits));
        var output = new MemoryStream();
        var buffer = new byte[outChunk];
        int fed = 0, code = Ok;
        fixed (byte* input = data)
        fixed (byte* outBuffer = buffer)
        {
            while (true)
            {
                if (stream.AvailIn == 0 && fed < data.Length)
                {
                    int n = Math.Min(inChunk, data.Length - fed);
                    stream.NextIn = input + fed;
                    stream.AvailIn = (uint)n;
                    fed += n;
                }
                stream.NextOut = outBuffer;
                stream.AvailOut = (uint)outChunk;
                code = CompressionNative.Inflate(&stream, NoFlush);
                output.Write(buffer, 0, outChunk - (int)stream.AvailOut);
                if (code == StreamEnd || code < 0 && code != BufError)
                    break;
                if (code == BufError && stream.AvailIn == 0 && fed == data.Length)
                    break;
            }
        }
        int unused = (int)stream.AvailIn + (data.Length - fed);
        Assert.Equal(Ok, InflateEnd(&stream));
        return (output.ToArray(), code, unused);
    }

    private static byte[] Deflate(byte[] data, int windowBits, int level, int inChunk, int outChunk, int syncEvery = 0)
    {
        var stream = new ZStream();
        Assert.Equal(Ok, DeflateInit2(&stream, level, 8, windowBits, 8, 0));
        var output = new MemoryStream();
        var buffer = new byte[outChunk];
        fixed (byte* input = data)
        fixed (byte* outBuffer = buffer)
        {
            int fed = 0, chunks = 0;
            while (true)
            {
                bool last = fed >= data.Length;
                if (!last && stream.AvailIn == 0)
                {
                    int n = Math.Min(inChunk, data.Length - fed);
                    stream.NextIn = input + fed;
                    stream.AvailIn = (uint)n;
                    fed += n;
                    chunks++;
                }
                int flush = fed >= data.Length && stream.AvailIn == 0 ? Finish : syncEvery > 0 && chunks % syncEvery == 0 ? SyncFlush : NoFlush;
                stream.NextOut = outBuffer;
                stream.AvailOut = (uint)outChunk;
                int code = CompressionNative.Deflate(&stream, flush);
                output.Write(buffer, 0, outChunk - (int)stream.AvailOut);
                Assert.True(code is Ok or StreamEnd or BufError, $"deflate returned {code}");
                if (code == StreamEnd)
                    break;
            }
        }
        Assert.Equal(Ok, DeflateEnd(&stream));
        return output.ToArray();
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void InflatesWhatZlibDeflates(string kind)
    {
        byte[] data = Input(kind);
        foreach (int bits in new[] { RawBits, ZlibBits, GzipBits })
        {
            foreach (CompressionLevel level in new[] { CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize })
            {
                byte[] compressed = HostCompress(data, bits, level);
                foreach ((int inChunk, int outChunk) in new[] { (1 << 20, 1 << 20), (7, 13), (4096, 1) })
                {
                    if (outChunk == 1 && data.Length > 300_000)
                        continue;
                    (byte[] output, int code, int unused) = Inflate(compressed, bits, inChunk, outChunk);
                    Assert.True(code == StreamEnd, $"{kind}, {bits} bits, {level}, chunks {inChunk}/{outChunk}: {code}");
                    Assert.True(data.AsSpan().SequenceEqual(output), $"{kind}, {bits} bits, {level}, chunks {inChunk}/{outChunk}: output differs");
                    Assert.Equal(0, unused);
                }
                if (bits != RawBits)
                    Assert.True(data.AsSpan().SequenceEqual(Inflate(compressed, DetectBits, 1000, 1000).Output), "detected header");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void ZlibInflatesWhatWeDeflate(string kind)
    {
        byte[] data = Input(kind);
        foreach (int bits in new[] { RawBits, ZlibBits, GzipBits })
        {
            foreach (int level in new[] { 0, 1, 6, 9 })
            {
                foreach ((int inChunk, int outChunk, int sync) in new[] { (1 << 20, 1 << 20, 0), (5000, 17, 3), (100_000, 4096, 0) })
                {
                    byte[] compressed = Deflate(data, bits, level, inChunk, outChunk, sync);
                    Assert.True(data.AsSpan().SequenceEqual(HostDecompress(compressed, bits)), $"{kind}, {bits} bits, level {level}, chunks {inChunk}/{outChunk}");
                    Assert.True(data.AsSpan().SequenceEqual(Inflate(compressed, bits, 3000, 3000).Output), "round trip through our inflate");
                }
            }
        }
        if (kind == "text")
            Assert.True(Deflate(data, RawBits, 6, 1 << 20, 1 << 20).Length < data.Length / 2, "level 6 compresses text");
    }

    [Fact]
    public void TheBclStreamsWork()
    {
        // Through ZLibStream's own P/Invokes on the host the native zlib serves them; here the shim is what serves the guest.
        byte[] data = Input("text");
        Assert.Equal(data, HostDecompress(Deflate(data, GzipBits, 6, 65536, 65536), GzipBits));
    }

    [Fact]
    public void CorruptStreamsFailAndGzipMembersEndWhereTheyEnd()
    {
        byte[] data = Input("text");
        byte[] compressed = HostCompress(data, ZlibBits, CompressionLevel.Optimal);
        compressed[compressed.Length - 2] ^= 0xFF;          // the Adler-32
        Assert.Equal(DataError, Inflate(compressed, ZlibBits, 1 << 20, 1 << 20).Code);
        byte[] garbage = [0x78, 0x9C, 0xFF, 0xFF, 0xFF, 0xFF];
        Assert.Equal(DataError, Inflate(garbage, ZlibBits, 1 << 20, 1 << 20).Code);

        byte[] member = HostCompress(Encoding.ASCII.GetBytes("first member"), GzipBits, CompressionLevel.Optimal);
        byte[] two = [.. member, .. member];
        (byte[] output, int code, int unused) = Inflate(two, GzipBits, 1 << 20, 1 << 20);
        Assert.Equal((StreamEnd, member.Length), (code, unused));
        Assert.Equal("first member", Encoding.ASCII.GetString(output));
    }

    [Fact]
    public void Crc32IsTheStandardOne()
    {
        fixed (byte* digits = "123456789"u8)
            Assert.Equal(0xCBF43926u, CompressionNative.Crc32(0, digits, 9));
    }
}

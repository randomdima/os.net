using System.Buffers.Binary;
using System.IO.Compression;
using Admin;
using OsNet.Devices;

namespace OsNet.Apps.Tests;

/// <summary>The admin service's <c>/screen</c> (GPU-Device-Plan.md R0): its PNG, read back by stock .NET's zlib, and the capture it asks for.</summary>
public class ScreenRouteTests
{
    /// <summary>A screen in memory, as <see cref="IScreenCapture"/> serves it.</summary>
    private sealed class FakeCapture(int width, int height, uint[] pixels, ScreenCaptureStatus status = ScreenCaptureStatus.Captured) : IScreenCapture
    {
        public List<int> Offered { get; } = [];

        public ScreenCaptureResult Capture(Span<uint> destination)
        {
            Offered.Add(destination.Length);
            if (status != ScreenCaptureStatus.Captured)
                return new ScreenCaptureResult(status, width, height, "a blob");
            if (destination.Length < width * height)
                return new ScreenCaptureResult(ScreenCaptureStatus.BufferTooSmall, width, height, "fake");
            pixels.CopyTo(destination);
            return new ScreenCaptureResult(ScreenCaptureStatus.Captured, width, height, "fake");
        }
    }

    private static uint[] Pattern(int width, int height, int seed)
    {
        var random = new Random(seed);
        var pixels = new uint[width * height];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = i % 7 < 3 ? 0x101418u : (uint)random.Next() | 0xFF000000;     // runs and noise; a top byte to ignore
        return pixels;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(37, 11)]
    [InlineData(300, 200)]
    public void ThePngHoldsThePixelsWithoutTheirTopByte(int width, int height)
    {
        uint[] pixels = Pattern(width, height, width);
        var png = new MemoryStream();
        PngEncoder.Write(png, pixels, width, height);
        (int decodedWidth, int decodedHeight, uint[] decoded) = Png.Decode(png.ToArray());
        Assert.Equal((width, height), (decodedWidth, decodedHeight));
        Assert.Equal(pixels.Select(pixel => pixel & 0xFFFFFF), decoded);
    }

    /// <summary>Each pixel the rounded mean of its block; columns and rows short of a whole block are left out.</summary>
    [Fact]
    public void ScalingDownAveragesWholeBlocks()
    {
        const int width = 7, height = 5, scale = 3;
        uint[] pixels = Pattern(width, height, 5);
        var png = new MemoryStream();
        PngEncoder.Write(png, pixels, width, height, scale);
        (int w, int h, uint[] decoded) = Png.Decode(png.ToArray());
        Assert.Equal((2, 1), (w, h));
        for (int x = 0; x < w; x++)
        {
            uint expected = 0;
            for (int shift = 0; shift <= 16; shift += 8)
            {
                int sum = 0;
                for (int dy = 0; dy < scale; dy++)
                    for (int dx = 0; dx < scale; dx++)
                        sum += (int)(pixels[dy * width + x * scale + dx] >> shift) & 0xFF;
                expected |= (uint)((sum + 4) / 9) << shift;
            }
            Assert.Equal(expected, decoded[x]);
        }
    }

    /// <summary>A large flat screen spans several IDAT chunks, each with its CRC.</summary>
    [Fact]
    public void AConsoleSizedScreenDecodesAcrossChunks()
    {
        uint[] pixels = Pattern(2560, 1440, 1);
        var png = new MemoryStream();
        PngEncoder.Write(png, pixels, 2560, 1440);
        Assert.True(Png.Chunks(png.ToArray()).Count(chunk => chunk.Kind == "IDAT") > 1);
        Assert.Equal(pixels.Select(pixel => pixel & 0xFFFFFF), Png.Decode(png.ToArray()).Pixels);
    }

    [Fact]
    public void TakeAsksForTheSizeThenCaptures()
    {
        uint[] pixels = Pattern(64, 48, 2);
        var capture = new FakeCapture(64, 48, pixels);
        ScreenRoute.Shot shot = ScreenRoute.Take(capture, 2);
        Assert.Equal(ScreenCaptureStatus.Captured, shot.Result.Status);
        Assert.Equal(0, capture.Offered[0]);
        Assert.True(capture.Offered[1] >= 64 * 48);
        Assert.Equal((32, 24), (shot.Width, shot.Height));
        Assert.Equal((32, 24), (Png.Decode(shot.Png).Width, Png.Decode(shot.Png).Height));
    }

    [Theory]
    [InlineData(ScreenCaptureStatus.Unreadable)]
    [InlineData(ScreenCaptureStatus.NoScreen)]
    public void NothingCapturedGivesNoPng(ScreenCaptureStatus status)
    {
        ScreenRoute.Shot shot = ScreenRoute.Take(new FakeCapture(8, 8, new uint[64], status), 1);
        Assert.Null(shot.Png);
        Assert.Equal(status, shot.Result.Status);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("1", 1)]
    [InlineData("8", 8)]
    public void ScalesFromOneToEight(string text, int expected)
    {
        Assert.Null(ScreenRoute.Scale(text, out int scale));
        Assert.Equal(expected, scale);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("9")]
    [InlineData("-2")]
    [InlineData("two")]
    public void OtherScalesAreRefused(string text) => Assert.NotNull(ScreenRoute.Scale(text, out _));

    /// <summary>A PNG reader of its own: chunks with their CRCs checked bit by bit, stock zlib, every filter type.</summary>
    private static class Png
    {
        public static IEnumerable<(string Kind, byte[] Body)> Chunks(byte[] png)
        {
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
            for (int at = 8; at < png.Length;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
                string kind = System.Text.Encoding.ASCII.GetString(png, at + 4, 4);
                byte[] body = png.AsSpan(at + 8, length).ToArray();
                Assert.Equal(Crc(png.AsSpan(at + 4, 4 + length)), BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length)));
                yield return (kind, body);
                at += 12 + length;
            }
        }

        public static (int Width, int Height, uint[] Pixels) Decode(byte[] png)
        {
            var chunks = Chunks(png).ToList();
            Assert.Equal("IHDR", chunks[0].Kind);
            Assert.Equal("IEND", chunks[^1].Kind);
            byte[] header = chunks[0].Body;
            int width = BinaryPrimitives.ReadInt32BigEndian(header), height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
            Assert.Equal(new byte[] { 8, 2, 0, 0, 0 }, header[8..]);
            var idat = new MemoryStream(chunks.Where(chunk => chunk.Kind == "IDAT").SelectMany(chunk => chunk.Body).ToArray());
            var raw = new MemoryStream();
            using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
                zlib.CopyTo(raw);
            byte[] data = raw.ToArray();
            int stride = width * 3;
            Assert.Equal(height * (stride + 1), data.Length);
            var previous = new byte[stride];
            var pixels = new uint[width * height];
            for (int y = 0; y < height; y++)
            {
                byte filter = data[y * (stride + 1)];
                var row = data.AsSpan(y * (stride + 1) + 1, stride).ToArray();
                for (int i = 0; i < stride; i++)
                {
                    int left = i >= 3 ? row[i - 3] : 0, up = previous[i], upLeft = i >= 3 ? previous[i - 3] : 0;
                    row[i] += filter switch
                    {
                        0 => 0,
                        1 => (byte)left,
                        2 => (byte)up,
                        3 => (byte)((left + up) / 2),
                        4 => (byte)Paeth(left, up, upLeft),
                        _ => throw new InvalidDataException($"filter {filter}"),
                    };
                }
                for (int x = 0; x < width; x++)
                    pixels[y * width + x] = (uint)(row[x * 3] << 16 | row[x * 3 + 1] << 8 | row[x * 3 + 2]);
                previous = row;
            }
            return (width, height, pixels);
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        private static uint Crc(ReadOnlySpan<byte> bytes)
        {
            uint crc = ~0u;
            foreach (byte b in bytes)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                    crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
            }
            return ~crc;
        }
    }
}

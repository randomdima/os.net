using System.Buffers.Binary;
using System.IO.Compression;

namespace Admin;

/// <summary>
/// The screen as a PNG (GPU-Device-Plan.md R0): 8-bit RGB, each row filtered with Sub, which turns the console's runs of
/// one colour into runs of zeros, deflated by System.IO.Compression (os.net's own deflate in IL: greedy matches, fixed
/// Huffman codes), in IDAT chunks of at most 64 KiB. Optionally scaled down by a whole factor, each output pixel the
/// rounded mean of its block.
/// </summary>
internal static class PngEncoder
{
    private const int IdatBytes = 64 * 1024;

    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The PNG's size for <paramref name="width"/> × <paramref name="height"/> scaled down by <paramref name="scale"/>: whole blocks only.</summary>
    public static (int Width, int Height) ScaledSize(int width, int height, int scale) => (width / scale, height / scale);

    /// <summary>Writes <paramref name="pixels"/> (0x00RRGGBB, rows without padding) to <paramref name="output"/> as a PNG.</summary>
    public static void Write(Stream output, ReadOnlySpan<uint> pixels, int width, int height, int scale = 1,
        CompressionLevel level = CompressionLevel.Fastest)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(scale, 1);
        (int outWidth, int outHeight) = ScaledSize(width, height, scale);
        if (outWidth == 0 || outHeight == 0)
            throw new ArgumentException($"{width}x{height} scaled down {scale} times is empty");
        ArgumentOutOfRangeException.ThrowIfLessThan(pixels.Length, width * height);
        output.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, outWidth);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], outHeight);
        header[8] = 8;                                      // bits per channel
        header[9] = 2;                                      // RGB
        WriteChunk(output, "IHDR"u8, header);
        using (var chunks = new IdatStream(output))
        using (var zlib = new ZLibStream(chunks, level, leaveOpen: true))
        {
            byte[] row = new byte[1 + outWidth * 3];
            uint[] sums = scale == 1 ? null : new uint[outWidth * 3];
            for (int y = 0; y < outHeight; y++)
            {
                if (scale == 1)
                    Pack(pixels.Slice(y * width, width), row);
                else
                    Pack(pixels, width, y, scale, sums, row);
                Sub(row);
                zlib.Write(row);
            }
        }
        WriteChunk(output, "IEND"u8, []);
    }

    private static void Pack(ReadOnlySpan<uint> pixels, byte[] row)
    {
        row[0] = 1;                                         // filter type Sub
        for (int x = 0, at = 1; x < pixels.Length; x++, at += 3)
        {
            uint pixel = pixels[x];
            row[at] = (byte)(pixel >> 16);
            row[at + 1] = (byte)(pixel >> 8);
            row[at + 2] = (byte)pixel;
        }
    }

    /// <summary>Output row <paramref name="y"/>: each pixel the rounded mean of its <paramref name="scale"/>² block.</summary>
    private static void Pack(ReadOnlySpan<uint> pixels, int width, int y, int scale, uint[] sums, byte[] row)
    {
        Array.Clear(sums);
        int outWidth = sums.Length / 3;
        for (int line = y * scale; line < (y + 1) * scale; line++)
        {
            ReadOnlySpan<uint> source = pixels.Slice(line * width, outWidth * scale);
            for (int x = 0; x < source.Length; x++)
            {
                uint pixel = source[x];
                int at = x / scale * 3;
                sums[at] += (pixel >> 16) & 0xFF;
                sums[at + 1] += (pixel >> 8) & 0xFF;
                sums[at + 2] += pixel & 0xFF;
            }
        }
        uint count = (uint)(scale * scale);
        row[0] = 1;
        for (int i = 0; i < sums.Length; i++)
            row[1 + i] = (byte)((sums[i] + count / 2) / count);
    }

    /// <summary>PNG's Sub filter in place, from the right: each byte less the one a pixel to its left.</summary>
    private static void Sub(byte[] row)
    {
        for (int i = row.Length - 1; i > 3; i--)
            row[i] -= row[i - 3];
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> body)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, body.Length);
        output.Write(word);
        output.Write(kind);
        output.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(word, Crc32.Of(kind, body));
        output.Write(word);
    }

    /// <summary>What is written to it, as IDAT chunks of at most <see cref="IdatBytes"/> each.</summary>
    private sealed class IdatStream(Stream output) : Stream
    {
        private readonly byte[] _buffer = new byte[IdatBytes];
        private int _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                int taken = Math.Min(buffer.Length, _buffer.Length - _length);
                buffer[..taken].CopyTo(_buffer.AsSpan(_length));
                _length += taken;
                buffer = buffer[taken..];
                if (_length == _buffer.Length)
                    Flush();
            }
        }

        public override void Flush()
        {
            if (_length == 0)
                return;
            WriteChunk(output, "IDAT"u8, _buffer.AsSpan(0, _length));
            _length = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Flush();
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>The CRC-32 PNG's chunks carry (ISO 3309, as zlib computes it) over a chunk's type and body.</summary>
    internal static class Crc32
    {
        private static readonly uint[] Table = MakeTable();

        private static uint[] MakeTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        public static uint Of(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second) => ~Update(Update(~0u, first), second);

        private static uint Update(uint crc, ReadOnlySpan<byte> bytes)
        {
            foreach (byte b in bytes)
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc;
        }
    }
}

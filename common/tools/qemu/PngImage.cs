using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace OsNet.Qemu
{
    /// <summary>
    /// An 8-bit RGB image: a PNG as the admin service's <c>/screen</c> writes it (decoded here with the host's zlib, every
    /// filter type, CRCs checked), or a binary PPM as QEMU's <c>screendump</c> writes it.
    /// </summary>
    public sealed class PngImage(int width, int height, byte[] rgb)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        /// <summary>Three bytes a pixel, rows without padding.</summary>
        public byte[] Rgb { get; } = rgb;

        private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        public static PngImage DecodePng(byte[] png)
        {
            if (png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(Signature))
                throw new FormatException("not a PNG");
            int width = 0, height = 0, channels = 3;
            var idat = new MemoryStream();
            for (int at = 8; at + 12 <= png.Length;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
                string kind = Encoding.ASCII.GetString(png, at + 4, 4);
                if (length < 0 || at + 12 + length > png.Length)
                    throw new FormatException($"PNG chunk {kind}: truncated");
                if (Crc(png.AsSpan(at + 4, 4 + length)) != BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length)))
                    throw new FormatException($"PNG chunk {kind}: CRC mismatch");
                ReadOnlySpan<byte> body = png.AsSpan(at + 8, length);
                if (kind == "IHDR")
                {
                    width = BinaryPrimitives.ReadInt32BigEndian(body);
                    height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    if (body[8] != 8 || body[9] is not (2 or 6) || body[12] != 0)
                        throw new FormatException("PNG: not 8-bit RGB or RGBA without interlacing");
                    channels = body[9] == 6 ? 4 : 3;
                }
                else if (kind == "IDAT")
                    idat.Write(body);
                else if (kind == "IEND")
                    break;
                at += 12 + length;
            }
            idat.Position = 0;
            var raw = new MemoryStream();
            using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
                zlib.CopyTo(raw);
            int stride = width * channels;
            byte[] data = raw.ToArray();
            if (width <= 0 || height <= 0 || data.Length != height * (stride + 1))
                throw new FormatException($"PNG: {data.Length} bytes of rows for {width}x{height}");
            var pixels = new byte[height * stride];
            for (int y = 0; y < height; y++)
            {
                byte filter = data[y * (stride + 1)];
                Span<byte> row = pixels.AsSpan(y * stride, stride);
                data.AsSpan(y * (stride + 1) + 1, stride).CopyTo(row);
                ReadOnlySpan<byte> up = y == 0 ? new byte[stride] : pixels.AsSpan((y - 1) * stride, stride);
                for (int i = 0; i < stride; i++)
                {
                    int left = i >= channels ? row[i - channels] : 0, above = up[i], aboveLeft = i >= channels ? up[i - channels] : 0;
                    row[i] += filter switch
                    {
                        0 => 0,
                        1 => (byte)left,
                        2 => (byte)above,
                        3 => (byte)((left + above) / 2),
                        4 => (byte)Paeth(left, above, aboveLeft),
                        _ => throw new FormatException($"PNG: filter type {filter}"),
                    };
                }
            }
            if (channels == 3)
                return new PngImage(width, height, pixels);
            var rgb = new byte[width * height * 3];             // alpha dropped: Chromium's screenshots are opaque
            for (int p = 0; p < width * height; p++)
                pixels.AsSpan(p * 4, 3).CopyTo(rgb.AsSpan(p * 3));
            return new PngImage(width, height, rgb);
        }

        public static PngImage ReadPpm(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            int at = 0;
            string Token()
            {
                while (at < data.Length && char.IsWhiteSpace((char)data[at]))
                    at++;
                int start = at;
                while (at < data.Length && !char.IsWhiteSpace((char)data[at]))
                    at++;
                return Encoding.ASCII.GetString(data, start, at - start);
            }
            if (Token() != "P6")
                throw new FormatException($"{path}: not a binary PPM");
            int width = int.Parse(Token(), CultureInfo.InvariantCulture), height = int.Parse(Token(), CultureInfo.InvariantCulture);
            if (Token() != "255")
                throw new FormatException($"{path}: not 8 bits per channel");
            at++;                                               // the one whitespace byte before the pixels
            if (data.Length - at < width * height * 3)
                throw new FormatException($"{path}: truncated");
            return new PngImage(width, height, data.AsSpan(at, width * height * 3).ToArray());
        }

        /// <summary>Scaled down by <paramref name="scale"/> as <c>/screen?scale=N</c> does: each pixel its block's rounded mean, partial blocks left out.</summary>
        public PngImage ScaledDown(int scale)
        {
            int width = Width / scale, height = Height / scale, count = scale * scale;
            var rgb = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    for (int c = 0; c < 3; c++)
                    {
                        int sum = 0;
                        for (int dy = 0; dy < scale; dy++)
                            for (int dx = 0; dx < scale; dx++)
                                sum += Rgb[((y * scale + dy) * Width + x * scale + dx) * 3 + c];
                        rgb[(y * width + x) * 3 + c] = (byte)((sum + count / 2) / count);
                    }
            return new PngImage(width, height, rgb);
        }

        /// <summary>Pixels that differ from <paramref name="other"/>'s; -1 when the sizes differ.</summary>
        public int Differences(PngImage other)
        {
            if (other.Width != Width || other.Height != Height)
                return -1;
            int differing = 0;
            for (int i = 0; i < Rgb.Length; i += 3)
            {
                if (Rgb[i] != other.Rgb[i] || Rgb[i + 1] != other.Rgb[i + 1] || Rgb[i + 2] != other.Rgb[i + 2])
                    differing++;
            }
            return differing;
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

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OsNet.GpuHarness
{
    /// <summary>An 8-bit RGB image, rows top to bottom.</summary>
    public sealed record Image(int Width, int Height, byte[] Pixels)
    {
        public bool SameAs(Image other) => Width == other.Width && Height == other.Height && Pixels.AsSpan().SequenceEqual(other.Pixels);
    }

    /// <summary>Binary PPM (what the apps write) and PNG (what the repository keeps), 8-bit RGB.</summary>
    public static class Images
    {
        // The header ends with one whitespace byte; the pixels may start with more (a dark blue's 0x0D).
        private static readonly Regex PpmHeader = new(@"\AP6[ \t\n\r\v\f]+([0-9]+)[ \t\n\r\v\f]+([0-9]+)[ \t\n\r\v\f]+255[ \t\n\r\v\f]",
                                                      RegexOptions.CultureInvariant);

        private static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

        public static Image ReadPpm(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            Match header = PpmHeader.Match(Encoding.Latin1.GetString(data));
            if (!header.Success)
                throw new FormatException($"{path}: not a binary 8-bit PPM");
            long width = long.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
            long height = long.Parse(header.Groups[2].Value, CultureInfo.InvariantCulture);
            int available = data.Length - header.Length;
            if (available < width * height * 3)
                throw new FormatException($"{path}: {available} bytes of pixels, {width}x{height} needs {width * height * 3}");
            return new Image((int)width, (int)height, data.AsSpan(header.Length, (int)(width * height * 3)).ToArray());
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        public static void WritePng(string path, Image image) => WritePng(path, image.Width, image.Height, image.Pixels);

        /// <summary>RGB, each row with the filter whose output has the smallest sum of magnitudes (libpng's heuristic).</summary>
        public static void WritePng(string path, int width, int height, byte[] pixels)
        {
            int stride = width * 3;
            byte[] previous = new byte[stride];
            byte[][] candidates = [new byte[stride], new byte[stride], new byte[stride], new byte[stride], new byte[stride]];
            var raw = new MemoryStream();
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> row = pixels.AsSpan(y * stride, stride);
                for (int i = 0; i < stride; i++)
                {
                    int left = i >= 3 ? row[i - 3] : 0, up = previous[i], upLeft = i >= 3 ? previous[i - 3] : 0;
                    candidates[0][i] = row[i];
                    candidates[1][i] = (byte)(row[i] - left);
                    candidates[2][i] = (byte)(row[i] - up);
                    candidates[3][i] = (byte)(row[i] - ((left + up) >> 1));
                    candidates[4][i] = (byte)(row[i] - Paeth(left, up, upLeft));
                }
                int best = 0;
                long bestSum = long.MaxValue;
                for (int f = 0; f < 5; f++)
                {
                    long sum = 0;
                    foreach (byte b in candidates[f])
                        sum += b < 128 ? b : 256 - b;
                    if (sum < bestSum)
                    {
                        bestSum = sum;
                        best = f;
                    }
                }
                raw.WriteByte((byte)best);
                raw.Write(candidates[best]);
                previous = row.ToArray();
            }

            var header = new byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
            header[8] = 8;
            header[9] = 2;
            var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, new ZLibCompressionOptions { CompressionLevel = 9 }, leaveOpen: true))
                zlib.Write(raw.GetBuffer(), 0, (int)raw.Length);
            using var file = File.Create(path);
            file.Write(PngSignature);
            WriteChunk(file, "IHDR", header);
            WriteChunk(file, "IDAT", compressed.ToArray());
            WriteChunk(file, "IEND", []);
        }

        private static void WriteChunk(Stream stream, string kind, byte[] body)
        {
            byte[] kindBytes = Encoding.ASCII.GetBytes(kind);
            Span<byte> word = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(word, (uint)body.Length);
            stream.Write(word);
            stream.Write(kindBytes);
            stream.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(word, Crc32.Update(Crc32.Update(0, kindBytes), body));
            stream.Write(word);
        }

        /// <summary>8-bit RGB or RGBA, not interlaced (what WritePng and common tools write); returns RGB.</summary>
        public static Image ReadPng(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(PngSignature))
                throw new FormatException($"{path}: not a PNG");
            int at = 8;
            byte[] ihdr = null;
            var idat = new MemoryStream();
            while (at < data.Length)
            {
                int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at, 4));
                string kind = Encoding.Latin1.GetString(data, at + 4, 4);
                int bodyLength = Math.Max(0, Math.Min(length, data.Length - (at + 8)));
                if (kind == "IHDR")
                    ihdr = data.AsSpan(at + 8, bodyLength).ToArray();
                else if (kind == "IDAT")
                    idat.Write(data, at + 8, bodyLength);
                at += 12 + length;
            }
            if (ihdr == null || ihdr.Length != 13)
                throw new InvalidOperationException($"{path}: no IHDR of 13 bytes");
            int width = (int)BinaryPrimitives.ReadUInt32BigEndian(ihdr);
            int height = (int)BinaryPrimitives.ReadUInt32BigEndian(ihdr.AsSpan(4));
            byte depth = ihdr[8], colour = ihdr[9], interlace = ihdr[12];
            if (depth != 8 || (colour != 2 && colour != 6) || interlace != 0)
                throw new FormatException($"{path}: only 8-bit RGB or RGBA without interlacing is read");
            int channels = colour == 2 ? 3 : 4;
            int stride = width * channels;
            idat.Position = 0;
            var inflated = new MemoryStream();
            using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
                zlib.CopyTo(inflated);
            byte[] raw = inflated.ToArray();
            var output = new byte[width * height * 3];
            byte[] previous = new byte[stride];
            byte[] row = new byte[stride];
            for (int y = 0; y < height; y++)
            {
                int kind = raw[y * (stride + 1)];
                Array.Copy(raw, y * (stride + 1) + 1, row, 0, stride);
                for (int i = 0; i < stride; i++)
                {
                    int a = i >= channels ? row[i - channels] : 0;
                    int c = i >= channels ? previous[i - channels] : 0;
                    int[] predictions = [0, a, previous[i], (a + previous[i]) >> 1, Paeth(a, previous[i], c)];
                    row[i] = (byte)(row[i] + predictions[kind]);
                }
                for (int x = 0; x < width; x++)
                    Array.Copy(row, x * channels, output, (y * width + x) * 3, 3);
                (previous, row) = (row, previous);
            }
            return new Image(width, height, output);
        }

        public static Image Read(string path) => path.EndsWith(".png", StringComparison.Ordinal) ? ReadPng(path) : ReadPpm(path);

        public static string PixelsDigest(byte[] pixels) => Convert.ToHexStringLower(SHA256.HashData(pixels));
    }

    /// <summary>zlib's CRC-32, as PNG chunks carry it.</summary>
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

        public static uint Update(uint crc, ReadOnlySpan<byte> bytes)
        {
            uint c = ~crc;
            foreach (byte b in bytes)
                c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
            return ~c;
        }
    }
}

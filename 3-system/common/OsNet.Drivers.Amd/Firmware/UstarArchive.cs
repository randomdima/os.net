using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>
    /// The regular files of a POSIX ustar archive, by path, as slices of its bytes: what the build's
    /// <c>tar --format=ustar</c> writes. Directories are skipped; links, GNU and pax extensions are refused.
    /// </summary>
    /// <remarks>
    /// The firmware travels as one archive, not one boot module per file, because Limine runs out of memory-map entries
    /// with 14 more modules than the images had (GPU-Device-Plan.md §10, R6). System.Formats.Tar is not in
    /// the image's framework, and this is all of the format that is used.
    /// </remarks>
    public static class UstarArchive
    {
        private const int Block = 512;

        /// <exception cref="InvalidDataException">Not a ustar archive, a header's checksum wrong, or an entry past the end.</exception>
        public static Dictionary<string, ReadOnlyMemory<byte>> Read(ReadOnlyMemory<byte> archive)
        {
            var files = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
            ReadOnlySpan<byte> bytes = archive.Span;
            for (int at = 0; ; )
            {
                if (at + Block > bytes.Length)
                    throw new InvalidDataException($"ustar: no end-of-archive block before byte {bytes.Length}");
                ReadOnlySpan<byte> header = bytes.Slice(at, Block);
                if (header.IndexOfAnyExcept((byte)0) < 0)
                    return files;
                if (!header.Slice(257, 5).SequenceEqual("ustar"u8))
                    throw new InvalidDataException($"ustar: the header at {at} is not ustar");
                long checksum = Octal(header.Slice(148, 8), at);
                long sum = 0;
                for (int i = 0; i < Block; i++)
                    sum += i is >= 148 and < 156 ? ' ' : header[i];
                if (sum != checksum)
                    throw new InvalidDataException($"ustar: the header at {at} has checksum {checksum}, its bytes sum to {sum}");
                long size = Octal(header.Slice(124, 12), at);
                string prefix = Text(header.Slice(345, 155));
                string name = Text(header.Slice(0, 100));
                string path = prefix.Length > 0 ? prefix + "/" + name : name;
                if (path.StartsWith("./", StringComparison.Ordinal))
                    path = path[2..];
                byte type = header[156];
                int data = at + Block;
                if (size > bytes.Length - data)
                    throw new InvalidDataException($"ustar: {path}: {size} bytes past the archive's end");
                if (type is (byte)'0' or 0)
                    files[path] = archive.Slice(data, (int)size);
                else if (type != (byte)'5')
                    throw new InvalidDataException($"ustar: {path}: entry type '{(char)type}', only files and directories are read");
                at = data + (int)((size + Block - 1) / Block * Block);
            }
        }

        private static string Text(ReadOnlySpan<byte> field)
        {
            int end = field.IndexOf((byte)0);
            return Encoding.ASCII.GetString(end < 0 ? field : field[..end]);
        }

        private static long Octal(ReadOnlySpan<byte> field, int at)
        {
            long value = 0;
            foreach (byte b in field)
            {
                if (b is 0 or (byte)' ')
                    continue;
                if (b is < (byte)'0' or > (byte)'7')
                    throw new InvalidDataException($"ustar: the header at {at} has a numeric field that is not octal");
                value = value * 8 + (b - '0');
            }
            return value;
        }
    }
}

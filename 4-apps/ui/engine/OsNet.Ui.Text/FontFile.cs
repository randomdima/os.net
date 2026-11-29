using System;
using System.Buffers.Binary;

namespace OsNet.Ui.Text
{
    /// <summary>A table of a font file: its tag (big-endian, as in the file) and where it lies.</summary>
    public readonly record struct FontTable(uint Tag, int Offset, int Length)
    {
        public static uint TagOf(string tag) => (uint)tag[0] << 24 | (uint)tag[1] << 16 | (uint)tag[2] << 8 | tag[3];
    }

    /// <summary>
    /// An OpenType font file with TrueType outlines, as far as its table directory: the tables it has and where. The
    /// readers of `cmap`, `hmtx`, `glyf` and the layout tables (U1.4) work on <see cref="Table"/>'s spans.
    /// </summary>
    /// <remarks>
    /// Single fonts only (no collections), and TrueType outlines only (sfnt version 1.0 or 'true'): CFF outlines are
    /// refused, since U1's fonts have none. Every table must lie inside the file and match its checksum; `head`'s is
    /// taken with its checkSumAdjustment counted as zero, as the OpenType specification defines it.
    /// </remarks>
    public sealed class FontFile
    {
        private const uint TrueTypeVersion = 0x00010000, AppleTrueType = 0x74727565;    // 'true'
        private const int DirectoryBytes = 12, RecordBytes = 16, HeadAdjustmentOffset = 8;

        private readonly byte[] _data;
        private readonly FontTable[] _tables;

        private FontFile(byte[] data, FontTable[] tables)
        {
            _data = data;
            _tables = tables;
        }

        public ReadOnlySpan<FontTable> Tables => _tables;

        /// <summary>The font file in <paramref name="data"/>, which it keeps; null with <paramref name="error"/> saying why it is not one.</summary>
        public static FontFile Parse(byte[] data, out string error)
        {
            ReadOnlySpan<byte> file = data;
            if (file.Length < DirectoryBytes)
            {
                error = "shorter than a table directory";
                return null;
            }
            uint version = BinaryPrimitives.ReadUInt32BigEndian(file);
            if (version != TrueTypeVersion && version != AppleTrueType)
            {
                error = $"not a font with TrueType outlines (sfnt version 0x{version:x8})";
                return null;
            }
            int count = BinaryPrimitives.ReadUInt16BigEndian(file[4..]);
            if (file.Length < DirectoryBytes + count * RecordBytes)
            {
                error = $"its table directory ({count} tables) runs past the end";
                return null;
            }
            var tables = new FontTable[count];
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> record = file.Slice(DirectoryBytes + i * RecordBytes, RecordBytes);
                uint tag = BinaryPrimitives.ReadUInt32BigEndian(record);
                uint checksum = BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(record[8..]), length = BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
                if ((ulong)offset + length > (ulong)file.Length)
                {
                    error = $"table '{Name(tag)}' lies outside the file";
                    return null;
                }
                if (i > 0 && tag <= tables[i - 1].Tag)
                {
                    error = $"table '{Name(tag)}' is out of order or repeated";
                    return null;
                }
                var table = new FontTable(tag, (int)offset, (int)length);
                if (Checksum(file.Slice(table.Offset, table.Length), tag == FontTable.TagOf("head")) != checksum)
                {
                    error = $"table '{Name(tag)}' does not match its checksum";
                    return null;
                }
                tables[i] = table;
            }
            error = null;
            return new FontFile(data, tables);
        }

        /// <summary>The table with <paramref name="tag"/>, or an empty span when the font has none (tags are sorted: a binary search).</summary>
        public ReadOnlySpan<byte> Table(uint tag) => TableMemory(tag).Span;

        /// <summary><see cref="Table"/> as memory, for readers that keep it: a lookup once, not per glyph.</summary>
        public ReadOnlyMemory<byte> TableMemory(uint tag)
        {
            int low = 0, high = _tables.Length - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                uint found = _tables[middle].Tag;
                if (found == tag)
                    return new ReadOnlyMemory<byte>(_data, _tables[middle].Offset, _tables[middle].Length);
                if (found < tag)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return ReadOnlyMemory<byte>.Empty;
        }

        public bool Has(uint tag) => !Table(tag).IsEmpty;

        /// <summary>The sum of the table's big-endian 32-bit words, its tail zero-padded.</summary>
        private static uint Checksum(ReadOnlySpan<byte> table, bool head)
        {
            uint sum = 0;
            int whole = table.Length & ~3;
            for (int i = 0; i < whole; i += 4)
            {
                if (!(head && i == HeadAdjustmentOffset))
                    sum += BinaryPrimitives.ReadUInt32BigEndian(table[i..]);
            }
            uint tail = 0;
            for (int i = whole; i < table.Length; i++)
                tail |= (uint)table[i] << (24 - 8 * (i - whole));
            return sum + tail;
        }

        private static string Name(uint tag) => new string(new[] { (char)(tag >> 24), (char)(tag >> 16 & 0xFF), (char)(tag >> 8 & 0xFF), (char)(tag & 0xFF) });
    }
}

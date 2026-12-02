using System;
using System.Collections.Generic;

namespace OsNet.Drivers.Usb
{
    /// <summary>The main item a field comes from (HID 1.11 §6.2.2.4); the values are the items' tags.</summary>
    public enum HidReportKind : byte
    {
        Input = 0x8,
        Output = 0x9,
        Feature = 0xB,
    }

    /// <summary>
    /// One Input, Output or Feature item's controls (HID 1.11 §6.2.2.4–§6.2.2.8): <see cref="Count"/> values of
    /// <see cref="BitSize"/> bits each, from <see cref="BitOffset"/> in its report's data (after the report ID byte).
    /// </summary>
    public sealed class HidField
    {
        public const uint FlagConstant = 1 << 0, FlagVariable = 1 << 1, FlagRelative = 1 << 2;

        private readonly (uint Minimum, uint Maximum)[] _usages;
        private readonly long _usageCount;

        internal HidField(HidReportKind kind, byte reportId, int bitOffset, int bitSize, int count, uint flags,
            int logicalMinimum, long logicalMaximum, uint application, (uint, uint)[] usages)
        {
            Kind = kind;
            ReportId = reportId;
            BitOffset = bitOffset;
            BitSize = bitSize;
            Count = count;
            Flags = flags;
            LogicalMinimum = logicalMinimum;
            LogicalMaximum = logicalMaximum;
            Application = application;
            _usages = usages;
            foreach ((uint min, uint max) in usages)
                _usageCount += (long)max - min + 1;
        }

        public HidReportKind Kind { get; }

        /// <summary>0 when the descriptor declares no report IDs.</summary>
        public byte ReportId { get; }
        public int BitOffset { get; }
        public int BitSize { get; }
        public int Count { get; }

        /// <summary>The main item's data bits: <see cref="FlagConstant"/>, <see cref="FlagVariable"/> (else an array), <see cref="FlagRelative"/>, ….</summary>
        public uint Flags { get; }
        public int LogicalMinimum { get; }
        public long LogicalMaximum { get; }

        /// <summary>The usage (page in the high 16 bits) of the top-level application collection holding the field; 0 outside one.</summary>
        public uint Application { get; }

        public bool IsConstant => (Flags & FlagConstant) != 0;
        public bool IsVariable => (Flags & FlagVariable) != 0;
        public bool IsRelative => (Flags & FlagRelative) != 0;

        /// <summary>Values are signed when the logical minimum is negative (HID 1.11 §6.2.2.7).</summary>
        public bool IsSigned => LogicalMinimum < 0;

        /// <summary>The usages declared, in order, ranges counted whole.</summary>
        public long UsageCount => _usageCount;

        /// <summary>
        /// The usage of a variable field's <paramref name="index"/>th control: the usages in order, the last one repeated for
        /// controls beyond them (HID 1.11 §6.2.2.8); 0 when none was declared.
        /// </summary>
        public uint Usage(int index)
        {
            if (_usages.Length == 0)
                return 0;
            long left = Math.Min(index, _usageCount - 1);
            foreach ((uint min, uint max) in _usages)
            {
                long span = (long)max - min + 1;
                if (left < span)
                    return (uint)(min + left);
                left -= span;
            }
            return _usages[^1].Maximum;
        }

        /// <summary>
        /// The usage an array field's value selects: the value's place in the logical range indexes the usages (HID 1.11
        /// §6.2.2.5); 0 for a value outside them, which means no control.
        /// </summary>
        public uint ArrayUsage(long value)
        {
            long index = value - LogicalMinimum;
            if (value < LogicalMinimum || value > LogicalMaximum || index >= _usageCount)
                return 0;
            return Usage((int)index);
        }

        /// <summary>Whether any declared usage lies on <paramref name="page"/>.</summary>
        public bool HasPage(ushort page)
        {
            foreach ((uint min, uint max) in _usages)
            {
                if (min >> 16 <= page && max >> 16 >= page)
                    return true;
            }
            return false;
        }

        /// <summary>The <paramref name="index"/>th control's value in a report's data; 0 for bits past its end, or a field wider than 32 bits.</summary>
        public long Value(ReadOnlySpan<byte> data, int index)
        {
            if (BitSize > 32)
                return 0;
            uint raw = HidReportDescriptor.ReadBits(data, BitOffset + index * BitSize, BitSize);
            return IsSigned ? HidReportDescriptor.SignExtend(raw, BitSize) : raw;
        }
    }

    /// <summary>
    /// A HID report descriptor parsed into its fields (HID 1.11 §6.2.2): short items, long items skipped, the global
    /// item state with Push and Pop, local usages (ranges, extended 32-bit usages, delimiter sets), and the collections
    /// to find each field's top-level application. Values are read by <see cref="HidField.Value"/>.
    /// </summary>
    /// <remarks>
    /// The limits are Linux's (hid-core.c), so a descriptor Linux takes is taken: a report size up to 256 bits, a report
    /// count up to 12288, reports up to 16 KiB, 4096 fields. A short usage is combined with the usage page current at
    /// its main item, not at the usage, as Linux has done since 5.x: devices put the page after the usage.
    /// </remarks>
    public sealed class HidReportDescriptor
    {
        private const int MaxReportSize = 256, MaxReportCount = 12288, MaxReportBits = 16384 * 8, MaxFields = 4096;
        private const int MaxCollectionDepth = 32, MaxPushDepth = 16, MaxUsages = 1024;

        private HidReportDescriptor(List<HidField> fields, bool usesReportIds, List<uint> applications, Dictionary<int, int> reportBits)
        {
            Fields = fields;
            UsesReportIds = usesReportIds;
            Applications = applications;
            _reportBits = reportBits;
        }

        private readonly Dictionary<int, int> _reportBits;

        public IReadOnlyList<HidField> Fields { get; }

        /// <summary>A Report ID item appeared: every report then starts with its ID byte (HID 1.11 §6.2.2.7).</summary>
        public bool UsesReportIds { get; }

        /// <summary>The top-level application collections' usages, in order.</summary>
        public IReadOnlyList<uint> Applications { get; }

        /// <summary>The bytes of one report of <paramref name="kind"/> with <paramref name="reportId"/>, its ID byte included; 0 if there is none.</summary>
        public int ReportBytes(HidReportKind kind, byte reportId)
            => _reportBits.TryGetValue((int)kind << 8 | reportId, out int bits) ? (bits + 7) / 8 + (UsesReportIds ? 1 : 0) : 0;

        /// <summary>The longest input report in bytes, its ID byte included.</summary>
        public int LongestInputReport
        {
            get
            {
                int longest = 0;
                foreach ((int key, int bits) in _reportBits)
                {
                    if (key >> 8 == (int)HidReportKind.Input)
                        longest = Math.Max(longest, (bits + 7) / 8 + (UsesReportIds ? 1 : 0));
                }
                return longest;
            }
        }

        private struct Globals
        {
            public uint UsagePage;
            public uint LogicalMinimum, LogicalMaximum;
            public int LogicalMinimumBytes, LogicalMaximumBytes;
            public int ReportSize, ReportCount;
            public byte ReportId;
        }

        /// <summary>A usage as an item gave it: a short one waits for the page current at its main item.</summary>
        private readonly record struct RawUsage(uint Value, bool Extended)
        {
            public uint Resolve(uint page) => Extended ? Value : page << 16 | (Value & 0xFFFF);
        }

        /// <summary>Parses <paramref name="bytes"/>; on failure <paramref name="error"/> says where and why.</summary>
        public static bool TryParse(ReadOnlySpan<byte> bytes, out HidReportDescriptor descriptor, out string error)
        {
            descriptor = null;
            error = null;
            var fields = new List<HidField>();
            var applications = new List<uint>();
            var reportBits = new Dictionary<int, int>();
            var pushed = new Stack<Globals>();
            var collections = new List<(byte Type, uint Usage)>();
            var usages = new List<(RawUsage Minimum, RawUsage Maximum)>();
            RawUsage? usageMinimum = null;
            int delimiterDepth = 0, delimiterSets = 0;
            bool usesReportIds = false;
            var globals = new Globals();

            for (int offset = 0; offset < bytes.Length;)
            {
                byte prefix = bytes[offset];
                if (prefix == 0xFE)                                         // long item (§6.2.2.3): no tags are defined
                {
                    if (offset + 2 >= bytes.Length)
                        return Fail(offset, "a long item runs past the end", out error);
                    offset += 3 + bytes[offset + 1];
                    continue;
                }
                int size = (prefix & 3) == 3 ? 4 : prefix & 3;
                if (offset + 1 + size > bytes.Length)
                    return Fail(offset, "an item runs past the end", out error);
                uint data = 0;
                for (int i = 0; i < size; i++)
                    data |= (uint)bytes[offset + 1 + i] << (8 * i);
                int type = (prefix >> 2) & 3, tag = prefix >> 4;
                int at = offset;
                offset += 1 + size;

                switch (type)
                {
                    case 0:                                                 // main (§6.2.2.4)
                        switch (tag)
                        {
                            case (int)HidReportKind.Input or (int)HidReportKind.Output or (int)HidReportKind.Feature:
                                if (AddField((HidReportKind)tag, data) is { } fieldError)
                                    return Fail(at, fieldError, out error);
                                break;
                            case 0xA:                                       // Collection
                                if (collections.Count == MaxCollectionDepth)
                                    return Fail(at, "collections nest too deep", out error);
                                uint usage = usages.Count != 0 ? usages[0].Minimum.Resolve(globals.UsagePage) : 0;
                                if (collections.Count == 0 && (byte)data == 1)
                                    applications.Add(usage);
                                collections.Add(((byte)data, usage));
                                break;
                            case 0xC:                                       // End Collection
                                if (collections.Count == 0)
                                    return Fail(at, "End Collection without a collection", out error);
                                collections.RemoveAt(collections.Count - 1);
                                break;
                            default:
                                return Fail(at, $"unknown main item tag {tag:x}", out error);
                        }
                        usages.Clear();                                     // local items last until the next main item (§6.2.2.8)
                        usageMinimum = null;
                        delimiterSets = 0;
                        break;

                    case 1:                                                 // global (§6.2.2.7)
                        switch (tag)
                        {
                            case 0: globals.UsagePage = data & 0xFFFF; break;
                            case 1: globals.LogicalMinimum = data; globals.LogicalMinimumBytes = size; break;
                            case 2: globals.LogicalMaximum = data; globals.LogicalMaximumBytes = size; break;
                            case 3: case 4: case 5: case 6: break;          // physical range, unit exponent, unit
                            case 7:
                                if (data > MaxReportSize)
                                    return Fail(at, $"report size {data} is over {MaxReportSize}", out error);
                                globals.ReportSize = (int)data;
                                break;
                            case 8:
                                if (data is 0 or > 255)
                                    return Fail(at, $"report ID {data} is not 1..255", out error);
                                globals.ReportId = (byte)data;
                                usesReportIds = true;
                                break;
                            case 9:
                                if (data > MaxReportCount)
                                    return Fail(at, $"report count {data} is over {MaxReportCount}", out error);
                                globals.ReportCount = (int)data;
                                break;
                            case 0xA:
                                if (pushed.Count == MaxPushDepth)
                                    return Fail(at, "Push nests too deep", out error);
                                pushed.Push(globals);
                                break;
                            case 0xB:
                                if (pushed.Count == 0)
                                    return Fail(at, "Pop without Push", out error);
                                globals = pushed.Pop();
                                break;
                            default:
                                return Fail(at, $"unknown global item tag {tag:x}", out error);
                        }
                        break;

                    case 2:                                                 // local (§6.2.2.8)
                        var raw = new RawUsage(data, size == 4);
                        bool counted = delimiterDepth == 0 || delimiterSets == 0;   // of a delimiter set, the first usage only, as Linux
                        switch (tag)
                        {
                            case 0:
                                if (counted && AddUsage(raw, raw) is { } usageError)
                                    return Fail(at, usageError, out error);
                                break;
                            case 1:
                                usageMinimum = raw;
                                break;
                            case 2:
                                if (usageMinimum is not { } minimum)
                                    return Fail(at, "Usage Maximum without Usage Minimum", out error);
                                usageMinimum = null;
                                if (counted && AddUsage(minimum, raw) is { } rangeError)
                                    return Fail(at, rangeError, out error);
                                break;
                            case 0xA:                                       // Delimiter: 1 opens a set, 0 closes it
                                if (data == 1)
                                {
                                    delimiterDepth++;
                                    delimiterSets = 0;
                                }
                                else if (delimiterDepth > 0)
                                    delimiterDepth--;
                                break;
                            default:
                                break;                                      // designators and strings
                        }
                        if (delimiterDepth > 0 && tag is 0 or 2)
                            delimiterSets++;
                        break;

                    default:
                        return Fail(at, "reserved item type", out error);
                }
            }
            if (collections.Count != 0)
                return Fail(bytes.Length, "a collection is not closed", out error);
            descriptor = new HidReportDescriptor(fields, usesReportIds, applications, reportBits);
            return true;

            string AddUsage(RawUsage minimum, RawUsage maximum)
            {
                if (usages.Count == MaxUsages)
                    return "too many usages for one main item";
                usages.Add((minimum, maximum));
                return null;
            }

            string AddField(HidReportKind kind, uint flags)
            {
                if (fields.Count == MaxFields)
                    return "too many fields";
                int key = (int)kind << 8 | globals.ReportId;
                int offset = reportBits.GetValueOrDefault(key);
                int bits = globals.ReportSize * globals.ReportCount;
                if (offset + bits > MaxReportBits)
                    return $"report {globals.ReportId} is over {MaxReportBits / 8} bytes";
                reportBits[key] = offset + bits;
                if (bits == 0)
                    return null;
                int minimum = SignExtend(globals.LogicalMinimum, globals.LogicalMinimumBytes * 8);
                long maximum = minimum < 0 ? SignExtend(globals.LogicalMaximum, globals.LogicalMaximumBytes * 8) : globals.LogicalMaximum;
                var resolved = new (uint, uint)[usages.Count];
                for (int i = 0; i < usages.Count; i++)
                {
                    uint low = usages[i].Minimum.Resolve(globals.UsagePage), high = usages[i].Maximum.Resolve(globals.UsagePage);
                    resolved[i] = (low, Math.Max(low, high));
                }
                uint application = 0;
                foreach ((byte type, uint usage) in collections)
                {
                    if (type == 1)
                    {
                        application = usage;
                        break;
                    }
                }
                fields.Add(new HidField(kind, globals.ReportId, offset, globals.ReportSize, globals.ReportCount, flags, minimum, maximum, application, resolved));
                return null;
            }
        }

        private static bool Fail(int offset, string why, out string error)
        {
            error = $"byte {offset}: {why}";
            return false;
        }

        /// <summary><paramref name="bits"/> bits (at most 32) from <paramref name="bitOffset"/>, least significant first; bytes past the end read as 0.</summary>
        public static uint ReadBits(ReadOnlySpan<byte> data, int bitOffset, int bits)
        {
            ulong value = 0;
            int first = bitOffset >> 3;
            for (int i = 0; i < 5 && first + i < data.Length && i * 8 < (bitOffset & 7) + bits; i++)
                value |= (ulong)data[first + i] << (8 * i);
            value >>= bitOffset & 7;
            return bits == 32 ? (uint)value : (uint)(value & ((1UL << bits) - 1));
        }

        /// <summary>Writes the low <paramref name="bits"/> bits of <paramref name="value"/> at <paramref name="bitOffset"/>.</summary>
        public static void WriteBits(Span<byte> data, int bitOffset, int bits, uint value)
        {
            for (int i = 0; i < bits; i++)
            {
                int bit = bitOffset + i;
                if (bit >> 3 >= data.Length)
                    return;
                if ((value >> i & 1) != 0)
                    data[bit >> 3] |= (byte)(1 << (bit & 7));
                else
                    data[bit >> 3] &= (byte)~(1 << (bit & 7));
            }
        }

        public static int SignExtend(uint value, int bits)
            => bits is <= 0 or >= 32 ? (int)value : (int)(value << (32 - bits)) >> (32 - bits);
    }
}

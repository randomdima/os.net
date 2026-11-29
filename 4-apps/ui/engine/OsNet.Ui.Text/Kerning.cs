using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace OsNet.Ui.Text
{
    /// <summary>
    /// A font's pair kerning (UI-Engine-Plan.md §4.6): the GPOS 'kern' feature's pair-adjustment lookups for Latin (or the
    /// default script), else the legacy 'kern' table. U1's shaper needs nothing more for the vendored fonts, which have no
    /// default ligatures (their GSUB has only ccmp, dlig, locl, subs and sups).
    /// </summary>
    /// <remarks>Lookup flags (skipping marks) are not applied: U1's text is precomposed Latin, without combining marks.</remarks>
    internal sealed class Kerning
    {
        private readonly byte[] _gpos;
        private readonly int[][] _lookups;              // per lookup, the offsets of its pair-adjustment subtables in the GPOS table
        private readonly byte[] _kern;

        private Kerning(byte[] gpos, int[][] lookups, byte[] kern)
        {
            _gpos = gpos;
            _lookups = lookups;
            _kern = kern;
        }

        public static Kerning For(FontFile file)
        {
            byte[] gpos = file.Table(FontTable.TagOf("GPOS")).ToArray();
            int[][] lookups = gpos.Length > 0 ? KernLookups(gpos) : [];
            byte[] kern = lookups.Length == 0 ? file.Table(FontTable.TagOf("kern")).ToArray() : [];
            return new Kerning(gpos, lookups, kern);
        }

        private static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
        private static short I16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt16BigEndian(data[at..]);
        private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data[at..]);

        /// <summary>The 'kern' feature's lookups in the default language system of 'latn', else 'DFLT', each as its pair-adjustment subtables.</summary>
        private static int[][] KernLookups(byte[] gpos)
        {
            int scripts = U16(gpos, 4), features = U16(gpos, 6), lookupList = U16(gpos, 8);
            int langSys = -1;
            foreach (string wanted in new[] { "latn", "DFLT" })
            {
                for (int i = 0, count = U16(gpos, scripts); i < count && langSys < 0; i++)
                {
                    int record = scripts + 2 + i * 6;
                    if (U32(gpos, record) == FontTable.TagOf(wanted))
                    {
                        int script = scripts + U16(gpos, record + 4);
                        if (U16(gpos, script) != 0)
                            langSys = script + U16(gpos, script);
                    }
                }
                if (langSys >= 0)
                    break;
            }
            if (langSys < 0)
                return [];
            var lookupIndices = new SortedSet<int>();
            for (int i = 0, count = U16(gpos, langSys + 4); i < count; i++)
            {
                int featureIndex = U16(gpos, langSys + 6 + i * 2);
                int record = features + 2 + featureIndex * 6;
                if (U32(gpos, record) != FontTable.TagOf("kern"))
                    continue;
                int feature = features + U16(gpos, record + 4);
                for (int l = 0, lookups = U16(gpos, feature + 2); l < lookups; l++)
                    lookupIndices.Add(U16(gpos, feature + 4 + l * 2));
            }
            var result = new List<int[]>();
            foreach (int index in lookupIndices)
            {
                int lookup = lookupList + U16(gpos, lookupList + 2 + index * 2);
                int type = U16(gpos, lookup);
                var subtables = new List<int>();
                for (int s = 0, count = U16(gpos, lookup + 4); s < count; s++)
                {
                    int subtable = lookup + U16(gpos, lookup + 6 + s * 2);
                    int subtableType = type;
                    if (type == 9)                          // an extension: the real subtable is further on
                    {
                        subtableType = U16(gpos, subtable + 2);
                        subtable += (int)U32(gpos, subtable + 4);
                    }
                    if (subtableType == 2)
                        subtables.Add(subtable);
                }
                if (subtables.Count > 0)
                    result.Add(subtables.ToArray());
            }
            return result.ToArray();
        }

        /// <summary>Adjusts the advances (and offsets) of <paramref name="glyphs"/> for each kerning lookup in turn.</summary>
        public void Apply(List<ShapedGlyph> glyphs)
        {
            if (_lookups.Length == 0)
            {
                if (_kern.Length > 0)
                    ApplyKernTable(glyphs);
                return;
            }
            foreach (int[] subtables in _lookups)
            {
                for (int i = 0; i + 1 < glyphs.Count;)
                {
                    bool secondUsed = false;
                    foreach (int subtable in subtables)
                    {
                        if (PairAdjustment(subtable, glyphs[i].Glyph, glyphs[i + 1].Glyph, out Adjustment first, out Adjustment second, out secondUsed))
                        {
                            glyphs[i] = first.Applied(glyphs[i]);
                            glyphs[i + 1] = second.Applied(glyphs[i + 1]);
                            break;
                        }
                    }
                    // A pair whose second value record is used does not start the next pair (OpenType PairPos).
                    i += secondUsed ? 2 : 1;
                }
            }
        }

        private readonly record struct Adjustment(int XPlacement, int YPlacement, int XAdvance)
        {
            public ShapedGlyph Applied(ShapedGlyph glyph) => glyph with
            {
                Advance = glyph.Advance + XAdvance,
                OffsetX = glyph.OffsetX + XPlacement,
                OffsetY = glyph.OffsetY + YPlacement,
            };
        }

        private static int ValueSize(int format) => 2 * System.Numerics.BitOperations.PopCount((uint)format);

        private Adjustment ReadValue(int at, int format)
        {
            int x = 0, y = 0, advance = 0;
            if ((format & 1) != 0)
            {
                x = I16(_gpos, at);
                at += 2;
            }
            if ((format & 2) != 0)
            {
                y = I16(_gpos, at);
                at += 2;
            }
            if ((format & 4) != 0)
                advance = I16(_gpos, at);
            return new Adjustment(x, y, advance);
        }

        private bool PairAdjustment(int subtable, int left, int right, out Adjustment first, out Adjustment second, out bool secondUsed)
        {
            first = second = default;
            secondUsed = false;
            int format = U16(_gpos, subtable);
            int coverage = CoverageIndex(subtable + U16(_gpos, subtable + 2), left);
            if (coverage < 0)
                return false;
            int format1 = U16(_gpos, subtable + 4), format2 = U16(_gpos, subtable + 6);
            int size1 = ValueSize(format1), size2 = ValueSize(format2);
            secondUsed = format2 != 0;
            if (format == 1)
            {
                int pairSet = subtable + U16(_gpos, subtable + 10 + coverage * 2);
                int recordSize = 2 + size1 + size2;
                int low = 0, high = U16(_gpos, pairSet) - 1;
                while (low <= high)
                {
                    int middle = (low + high) >>> 1;
                    int record = pairSet + 2 + middle * recordSize;
                    int glyph = U16(_gpos, record);
                    if (glyph == right)
                    {
                        first = ReadValue(record + 2, format1);
                        second = ReadValue(record + 2 + size1, format2);
                        return true;
                    }
                    if (glyph < right)
                        low = middle + 1;
                    else
                        high = middle - 1;
                }
                return false;
            }
            if (format == 2)
            {
                int class1 = ClassOf(subtable + U16(_gpos, subtable + 8), left), class2 = ClassOf(subtable + U16(_gpos, subtable + 10), right);
                int class1Count = U16(_gpos, subtable + 12), class2Count = U16(_gpos, subtable + 14);
                if (class1 >= class1Count || class2 >= class2Count)
                    return false;
                int record = subtable + 16 + (class1 * class2Count + class2) * (size1 + size2);
                first = ReadValue(record, format1);
                second = ReadValue(record + size1, format2);
                return true;
            }
            return false;
        }

        private int CoverageIndex(int coverage, int glyph)
        {
            int format = U16(_gpos, coverage), count = U16(_gpos, coverage + 2);
            int low = 0, high = count - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                if (format == 1)
                {
                    int found = U16(_gpos, coverage + 4 + middle * 2);
                    if (found == glyph)
                        return middle;
                    if (found < glyph)
                        low = middle + 1;
                    else
                        high = middle - 1;
                }
                else
                {
                    int range = coverage + 4 + middle * 6;
                    int start = U16(_gpos, range), end = U16(_gpos, range + 2);
                    if (glyph < start)
                        high = middle - 1;
                    else if (glyph > end)
                        low = middle + 1;
                    else
                        return U16(_gpos, range + 4) + glyph - start;
                }
            }
            return -1;
        }

        private int ClassOf(int classDef, int glyph)
        {
            int format = U16(_gpos, classDef);
            if (format == 1)
            {
                int start = U16(_gpos, classDef + 2), count = U16(_gpos, classDef + 4);
                return glyph >= start && glyph < start + count ? U16(_gpos, classDef + 6 + (glyph - start) * 2) : 0;
            }
            int low = 0, high = U16(_gpos, classDef + 2) - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                int range = classDef + 4 + middle * 6;
                int rangeStart = U16(_gpos, range), rangeEnd = U16(_gpos, range + 2);
                if (glyph < rangeStart)
                    high = middle - 1;
                else if (glyph > rangeEnd)
                    low = middle + 1;
                else
                    return U16(_gpos, range + 4);
            }
            return 0;
        }

        /// <summary>The legacy 'kern' table, format 0 horizontal subtables: pairs sorted by (left, right).</summary>
        private void ApplyKernTable(List<ShapedGlyph> glyphs)
        {
            int count = U16(_kern, 2), at = 4;
            for (int t = 0; t < count; t++)
            {
                int length = U16(_kern, at + 2), coverage = U16(_kern, at + 4);
                bool horizontalFormat0 = (coverage & 1) != 0 && (coverage >> 8) == 0;
                if (horizontalFormat0)
                {
                    int pairs = U16(_kern, at + 6);
                    for (int i = 0; i + 1 < glyphs.Count; i++)
                    {
                        uint key = (uint)glyphs[i].Glyph << 16 | (uint)glyphs[i + 1].Glyph;
                        int low = 0, high = pairs - 1;
                        while (low <= high)
                        {
                            int middle = (low + high) >>> 1;
                            int record = at + 14 + middle * 6;
                            uint found = U32(_kern, record);
                            if (found == key)
                            {
                                glyphs[i] = glyphs[i] with { Advance = glyphs[i].Advance + I16(_kern, record + 4) };
                                break;
                            }
                            if (found < key)
                                low = middle + 1;
                            else
                                high = middle - 1;
                        }
                    }
                }
                at += length;
            }
        }
    }
}

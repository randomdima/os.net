using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// addrlib's swizzle modes (<c>enum AddrSwizzleMode</c> of <see cref="EnumPath"/>) and one generation's swizzle
    /// pattern tables (<see cref="PatternPath"/>, <c>gfx11SwizzlePattern.h</c>), for the hand port of addrlib's surface
    /// computation (<c>OsNet.Drivers.Amd/Ip/Gfx/Gfx11Surfaces.cs</c>).
    /// </summary>
    public sealed record SwizzleSet(string Class, string EnumPath, string PatternPath);

    /// <summary>
    /// Selection (<c>[CLASS]</c>): <c>AddrSwizzleMode NAME...</c> for the enum's members, emitted as a C# enum of the same
    /// values (the hardware's SW_MODE field); <c>TABLE_PATINFO</c> for a pattern-info table, emitted row for row as four
    /// indices into the nibble tables (bits 0-7, 8-11, 12-15 and 16-19 of an address within a block). Only the nibble rows
    /// the selected tables use are emitted, renumbered, each with its upstream number. A pattern bit is a ulong of
    /// coordinate masks, x at bit 0, y at 16, z at 32, the sample at 48: upstream's <c>X3 ^ Y4</c> is x's bit 3 XOR y's bit 4.
    /// </summary>
    /// <remarks>
    /// A selected row whose <c>maxItemCount</c> exceeds 3 is refused: addrlib builds no address equation for it and
    /// refuses its addresses (<c>Gfx11Lib::InitEquationTable()</c>), while the port evaluates every pattern it is given.
    /// </remarks>
    public static partial class SwizzleGen
    {
        private const string EnumSelector = "AddrSwizzleMode";
        private static readonly (string Name, int Width)[] Nibbles = [("NIBBLE01", 8), ("NIBBLE2", 4), ("NIBBLE3", 4), ("NIBBLE4", 4)];

        [GeneratedRegex(@"typedef\s+enum\s+_AddrSwizzleMode\s*\{(.*?)\}\s*AddrSwizzleMode\s*;", RegexOptions.Singleline)]
        private static partial Regex EnumBody();

        [GeneratedRegex(@"^\s*(ADDR_SW_\w+)\s*=\s*(\w+)\s*,", RegexOptions.Multiline)]
        private static partial Regex EnumMember();

        [GeneratedRegex(@"^const\s+ADDR_SW_PATINFO\s+(\w+)\[\]\s*=\s*$")]
        private static partial Regex PatInfoStart();

        [GeneratedRegex(@"^\s*\{\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*\}\s*,\s*//\s*(.*?)\s*$")]
        private static partial Regex PatInfoRow();

        [GeneratedRegex(@"^const\s+UINT_64\s+GFX\d+_SW_PATTERN_(NIBBLE\d+)\[\]\[(\d+)\]\s*=\s*$")]
        private static partial Regex NibbleStart();

        [GeneratedRegex(@"^\s*\{(.*)\}\s*,\s*//\s*(\d+)\s*$")]
        private static partial Regex NibbleRow();

        [GeneratedRegex(@"^([XYZS])(\d+)$")]
        private static partial Regex Bit();

        private sealed record PatInfo(string Name, int Line, IReadOnlyList<(int MaxItems, int[] Nibbles, string Comment)> Rows);

        public static string Generate(SwizzleSet set, Selection selection, Sources sources)
        {
            Dictionary<string, uint> modes = ParseEnum(set.EnumPath, sources.Text(set.EnumPath));
            (Dictionary<string, PatInfo> tables, Dictionary<string, List<string[]>> nibbles) = ParsePatterns(set.PatternPath, sources.Text(set.PatternPath));

            var w = CodeWriter.File($"{set.Class}: addrlib's swizzle modes and swizzle pattern tables.", [sources.Cite(set.EnumPath), sources.Cite(set.PatternPath)]);
            w.Open("namespace OsNet.Drivers.Amd.Gfx");
            Selected enumSelection = null;
            var selected = new List<PatInfo>();
            foreach (Selected s in selection.Of(set.Class))
            {
                if (s.Name == EnumSelector)
                {
                    if (s.Fields.Count == 0)
                        throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {EnumSelector} names no member");
                    enumSelection = s;
                }
                else if (tables.TryGetValue(s.Name, out PatInfo table))
                {
                    if (s.Fields.Count != 0)
                        throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] a pattern table takes no fields: {s.Name}");
                    selected.Add(table);
                }
                else
                {
                    throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {set.PatternPath} has no table {s.Name}");
                }
            }
            if (enumSelection != null)
            {
                w.Line("/// <summary>");
                w.Line($"/// addrlib's swizzle modes ({set.EnumPath}) that <c>[{set.Class}]</c> selects; the value is the hardware's SW_MODE field.");
                w.Line("/// </summary>");
                w.Open($"public enum {EnumSelector} : uint");
                foreach (string name in enumSelection.Fields)
                {
                    if (!modes.TryGetValue(name, out uint value))
                        throw new FormatException($"selection.txt:{enumSelection.Line}: [{set.Class}] {set.EnumPath} has no {EnumSelector} {name}");
                    w.Line($"{name} = {value},");
                }
                w.Close();
                w.Line();
            }

            // Nibble rows the selected tables use, in upstream order, renumbered from 0.
            var used = new SortedSet<int>[Nibbles.Length];
            for (int n = 0; n < Nibbles.Length; n++)
                used[n] = [];
            foreach (PatInfo table in selected)
            {
                foreach ((int maxItems, int[] indices, string comment) in table.Rows)
                {
                    if (maxItems > 3)
                        throw new FormatException($"{set.PatternPath}:{table.Line}: {table.Name} ({comment}) has maxItemCount {maxItems}: addrlib has no equation for it");
                    for (int n = 0; n < Nibbles.Length; n++)
                    {
                        if (indices[n] >= nibbles[Nibbles[n].Name].Count)
                            throw new FormatException($"{set.PatternPath}:{table.Line}: {table.Name} ({comment}) names {Nibbles[n].Name} row {indices[n]}, which does not exist");
                        used[n].Add(indices[n]);
                    }
                }
            }
            var renumbered = used.Select(u => u.Select((index, k) => (index, k)).ToDictionary(p => p.index, p => p.k)).ToArray();
            var symbols = new SortedSet<string>(StringComparer.Ordinal);
            for (int n = 0; n < Nibbles.Length; n++)
            {
                foreach (int index in used[n])
                    symbols.UnionWith(nibbles[Nibbles[n].Name][index].SelectMany(e => e == "0" ? [] : e.Split('^')));
            }

            w.Line("/// <summary>");
            w.Line($"/// {set.PatternPath}'s pattern tables that <c>[{set.Class}]</c> selects, and the pattern rows they use.");
            w.Line("/// </summary>");
            w.Open($"internal static class {set.Class}");
            w.Line("/// <summary>Where a pattern bit keeps its coordinate masks: x from bit 0, y, z and the sample above.</summary>");
            w.Line("internal const int YShift = 16, ZShift = 32, SampleShift = 48;");
            w.Line();
            foreach (string symbol in symbols.OrderBy(s => "XYZS".IndexOf(s[0], StringComparison.Ordinal)).ThenBy(s => int.Parse(s[1..], CultureInfo.InvariantCulture)))
            {
                string shift = symbol[0] switch { 'X' => symbol[1..], 'Y' => $"(YShift + {symbol[1..]})", 'Z' => $"(ZShift + {symbol[1..]})", _ => $"(SampleShift + {symbol[1..]})" };
                w.Line($"private const ulong {symbol} = 1UL << {shift};");
            }
            foreach (PatInfo table in selected)
            {
                w.Line();
                w.Line($"/// <summary><c>{table.Name}</c> ({set.PatternPath}:{table.Line}): per row, the rows of {string.Join(", ", Nibbles.Select(n => Pascal(n.Name)))}.</summary>");
                w.Line($"internal static readonly byte[] {table.Name} =");
                w.Line("[");
                foreach ((_, int[] indices, string comment) in table.Rows)
                {
                    string row = string.Join(", ", indices.Select((index, n) => renumbered[n][index].ToString(CultureInfo.InvariantCulture)));
                    w.Line($"    {row},    // {comment}");
                }
                w.Line("];");
            }
            for (int n = 0; n < Nibbles.Length; n++)
            {
                (string name, int width) = Nibbles[n];
                w.Line();
                w.Line($"/// <summary><c>GFX11_SW_PATTERN_{name}</c>'s rows the tables use, {width} pattern bits each; the comment is upstream's row.</summary>");
                w.Line($"internal static readonly ulong[] {Pascal(name)} =");
                w.Line("[");
                foreach (int index in used[n])
                    w.Line($"    {string.Join(", ", nibbles[name][index])},    // {index}");
                w.Line("];");
            }
            w.Close();
            w.Close();
            return w.ToString();
        }

        private static string Pascal(string nibble) => "Nibble" + nibble["NIBBLE".Length..];

        private static Dictionary<string, uint> ParseEnum(string path, string text)
        {
            Match body = EnumBody().Match(text);
            if (!body.Success)
                throw new FormatException($"{path}: no enum _AddrSwizzleMode");
            var values = new Dictionary<string, uint>(StringComparer.Ordinal);
            foreach (Match m in EnumMember().Matches(body.Groups[1].Value))
            {
                string value = m.Groups[2].Value;
                uint number = uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint n) ? n
                    : values.TryGetValue(value, out uint alias) ? alias
                    : throw new FormatException($"{path}: {m.Groups[1].Value} = {value}, which is neither a number nor an earlier member");
                if (!values.TryAdd(m.Groups[1].Value, number))
                    throw new FormatException($"{path}: {m.Groups[1].Value} twice");
            }
            return values;
        }

        private static (Dictionary<string, PatInfo>, Dictionary<string, List<string[]>>) ParsePatterns(string path, string text)
        {
            var tables = new Dictionary<string, PatInfo>(StringComparer.Ordinal);
            var nibbles = new Dictionary<string, List<string[]>>(StringComparer.Ordinal);
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                Match start = PatInfoStart().Match(lines[i]);
                if (start.Success)
                {
                    int line = i + 1;
                    var rows = new List<(int, int[], string)>();
                    for (i += 2; i < lines.Length && lines[i].Trim() != "};"; i++)
                    {
                        Match row = PatInfoRow().Match(lines[i]);
                        if (!row.Success)
                            throw new FormatException($"{path}:{i + 1}: not a pattern-info row of {start.Groups[1].Value}: {lines[i].Trim()}");
                        int[] numbers = Enumerable.Range(1, 5).Select(g => int.Parse(row.Groups[g].Value, CultureInfo.InvariantCulture)).ToArray();
                        rows.Add((numbers[0], numbers[1..], row.Groups[6].Value));
                    }
                    tables.Add(start.Groups[1].Value, new PatInfo(start.Groups[1].Value, line, rows));
                    continue;
                }
                Match nibble = NibbleStart().Match(lines[i]);
                if (!nibble.Success)
                    continue;
                string name = nibble.Groups[1].Value;
                int width = int.Parse(nibble.Groups[2].Value, CultureInfo.InvariantCulture);
                int expected = Nibbles.FirstOrDefault(n => n.Name == name).Width;
                if (width != expected)
                    throw new FormatException($"{path}:{i + 1}: {name} has {width} bits a row, not {expected}");
                var list = new List<string[]>();
                for (i += 2; i < lines.Length && lines[i].Trim() != "};"; i++)
                {
                    Match row = NibbleRow().Match(lines[i]);
                    if (!row.Success || int.Parse(row.Groups[2].Value, CultureInfo.InvariantCulture) != list.Count)
                        throw new FormatException($"{path}:{i + 1}: not {name}'s row {list.Count}: {lines[i].Trim()}");
                    string[] entries = row.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (entries.Length != width)
                        throw new FormatException($"{path}:{i + 1}: {name}'s row {list.Count} has {entries.Length} entries, not {width}");
                    foreach (string entry in entries)
                    {
                        if (entry != "0" && !entry.Split('^').All(b => Bit().IsMatch(b)))
                            throw new FormatException($"{path}:{i + 1}: {entry} is not 0 or coordinate bits joined by ^");
                    }
                    list.Add(entries);
                }
                nibbles.Add(name, list);
            }
            foreach ((string name, _) in Nibbles)
            {
                if (!nibbles.ContainsKey(name))
                    throw new FormatException($"{path}: no GFX*_SW_PATTERN_{name}");
            }
            return (tables, nibbles);
        }
    }
}

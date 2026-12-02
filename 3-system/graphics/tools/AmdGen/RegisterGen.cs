using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// One register class per IP block (<c>MmhubRegisters</c>): a field per selected register, resolved once against the
    /// discovery block's bases by a table chosen by the block's version, so a driver reads a field, not a switch; and the
    /// selected fields' masks and shifts as constants, by the kernel's names.
    /// </summary>
    public static class RegisterGen
    {
        /// <summary>A layout's entry for a register absent from it (also in the driver's <c>Register.AbsentEntry</c>).</summary>
        public const uint Absent = uint.MaxValue;

        private sealed record Definition(int BaseIndex, uint Offset);

        private sealed class LayoutData
        {
            public Dictionary<string, Definition> Offsets = new(StringComparer.Ordinal);
            public Dictionary<string, Dictionary<string, (int? Shift, ulong? Mask)>> Fields = new(StringComparer.Ordinal);
        }

        private sealed record Member(string Name, bool Family, int Count, List<uint[]> Entries, List<string> Registers);

        public static string Generate(Block block, IReadOnlyList<Selected> selected, Sources sources)
        {
            List<LayoutData> layouts = block.Layouts.Select(l => Load(l, sources)).ToList();
            var members = new List<Member>();
            var fieldsOnly = new List<(string Name, List<string> Registers, Selected Selection)>();
            foreach (Selected s in selected)
            {
                if (s.FieldsOnly)
                {
                    fieldsOnly.Add((s.Name, [s.Name], s));
                    continue;
                }
                members.Add(s.Name.Contains('#') ? Family(block, s, layouts) : Single(block, s, layouts));
            }
            string[] memberNames = members.Select(m => m.Name).Concat(fieldsOnly.Select(f => f.Name)).ToArray();
            if (memberNames.Distinct().Count() != memberNames.Length)
                throw new FormatException($"[{block.Class}]: two selections make the same member name");

            var w = CodeWriter.File($"{block.Class}: the {block.HardwareId} block's registers, by IP version.",
                block.Layouts.SelectMany(l => l.Offsets.Select(o => o.Path).Concat(l.Fields)).Select(sources.Cite),
                "System", "System.Collections.Generic", "OsNet.Drivers.Amd.Discovery");
            w.Open("namespace OsNet.Drivers.Amd.Registers");
            w.Line("/// <summary>");
            w.Line($"/// The registers of the {block.HardwareId} block that GPU-Device-Plan.md's driver uses, resolved against one discovery");
            w.Line("/// block's bases (<see cref=\"For\"/>). A register a version's headers lack is absent there (<see cref=\"Register.IsPresent\"/>).");
            w.Line("/// </summary>");
            w.Line("/// <remarks>");
            for (int i = 0; i < block.Layouts.Count; i++)
            {
                Layout l = block.Layouts[i];
                w.Line($"/// <para>{CodeWriter.Xml(l.VersionText)}: {CodeWriter.Xml(string.Join(", ", l.Offsets.Select(o => o.Path + (o.Suffix != null ? $" (names ending {o.Suffix})" : ""))))}; " +
                       $"fields {CodeWriter.Xml(string.Join(", ", l.Fields))}.</para>");
            }
            w.Line("/// </remarks>");
            w.Open($"public sealed class {block.Class}");
            w.Line($"public const HardwareId Block = HardwareId.{block.HardwareId};");
            w.Summary("The IP versions there are definitions for.");
            w.Line($"public const string Versions = \"{string.Join(", ", block.Layouts.Select(l => l.VersionText))}\";");
            w.Line();
            w.Summary("The version of the block these were resolved for.");
            w.Line("public readonly IpVersion Version;");
            w.Line();
            foreach (Member m in members)
            {
                string where = string.Join("; ", block.Layouts.Select((l, i) => $"{l.VersionText}: {Describe(m.Entries[i])}"));
                if (!m.Family)
                {
                    w.Line($"public readonly Register {m.Name};    // {where}");
                    continue;
                }
                w.Line($"private readonly Register[] _{m.Name};    // {where}");
                w.Line($"public Register {m.Name}(int unit) => _{m.Name}[unit];");
                w.Line($"public int {m.Name}_Count => _{m.Name}.Length;");
            }
            w.Line();
            for (int i = 0; i < selected.Count; i++)
            {
                Selected s = selected[i];
                if (s.Fields.Count == 0)
                    continue;
                string name = s.Name.Replace("#", "");
                List<string> registers = s.FieldsOnly ? [s.Name] : members.First(m => m.Name == name).Registers;
                foreach ((string field, int shift, ulong mask) in Fields(block, s, registers, layouts))
                {
                    w.Line($"public const uint {name}__{field}_MASK = {CodeWriter.Hex(mask)};");
                    w.Line($"public const int {name}__{field}__SHIFT = {shift};");
                }
            }
            w.Line();
            w.Summary($"The registers of a {block.HardwareId} block, or null when there are no definitions for its version.");
            w.Open($"public static {block.Class} For(IpBlock block)");
            w.Line("if (block.Id != Block)");
            w.Line("    throw new ArgumentException($\"{block.Name} is not {Block}\", nameof(block));");
            w.Line("uint[] layout = LayoutOf(block.Version);");
            w.Line($"return layout == null ? null : new {block.Class}(block, layout);");
            w.Close();
            w.Line();
            w.Line("public static bool Defines(IpVersion version) => LayoutOf(version) != null;");
            w.Line();
            w.Line("private static uint[] LayoutOf(IpVersion version) => (version.Major, version.Minor, version.Revision) switch");
            w.Line("{");
            for (int i = 0; i < block.Layouts.Count; i++)
                w.Line($"    {string.Join(" or ", block.Layouts[i].Versions.Select(v => $"({v.Major}, {v.Minor}, {v.Revision})"))} => Layout{i},");
            w.Line("    _ => null,");
            w.Line("};");
            w.Line();
            w.Open($"private {block.Class}(IpBlock block, uint[] layout)");
            w.Line("Version = block.Version;");
            w.Line("IReadOnlyList<uint> bases = block.Bases;");
            int index = 0;
            foreach (Member m in members)
            {
                w.Line(m.Family
                    ? $"_{m.Name} = Register.Resolve(layout, {index}, {m.Count}, bases);"
                    : $"{m.Name} = Register.Resolve(layout[{index}], bases);");
                index += m.Count;
            }
            w.Close();
            for (int i = 0; i < block.Layouts.Count; i++)
            {
                w.Line();
                w.Line($"// {block.Layouts[i].VersionText}: per register, base index << 24 | dword offset; {CodeWriter.Hex(Absent)} where absent.");
                w.Line($"private static readonly uint[] Layout{i} = new uint[]");
                w.Line("{");
                uint[] all = members.SelectMany(m => m.Entries[i]).ToArray();
                for (int at = 0; at < all.Length; at += 8)
                    w.Line("    " + string.Join(" ", all.Skip(at).Take(8).Select(e => CodeWriter.Hex(e) + ",")));
                w.Line("};");
            }
            w.Close();
            w.Close();
            return w.ToString();
        }

        private static LayoutData Load(Layout layout, Sources sources)
        {
            var data = new LayoutData();
            foreach (OffsetSource source in layout.Offsets)
            {
                var offsets = new Dictionary<string, ulong>(StringComparer.Ordinal);
                var bases = new Dictionary<string, ulong>(StringComparer.Ordinal);
                foreach ((string define, ulong value, _) in CDefines.Parse(sources.Text(source.Path), source.Path))
                {
                    string name = define.StartsWith("reg", StringComparison.Ordinal) ? define[3..]
                                : define.StartsWith("mm", StringComparison.Ordinal) ? define[2..] : null;
                    if (name == null)
                        continue;
                    bool isBase = name.EndsWith("_BASE_IDX", StringComparison.Ordinal);
                    if (isBase)
                        name = name[..^"_BASE_IDX".Length];
                    if (source.Suffix != null)
                    {
                        if (!name.EndsWith(source.Suffix, StringComparison.Ordinal))
                            continue;
                        name = name[..^source.Suffix.Length];
                    }
                    (isBase ? bases : offsets).TryAdd(name, value);
                }
                foreach ((string name, ulong offset) in offsets)
                {
                    if (bases.TryGetValue(name, out ulong baseIndex))
                        data.Offsets.TryAdd(name, new Definition((int)baseIndex, (uint)offset));
                }
            }
            foreach (string path in layout.Fields)
            {
                foreach ((string define, ulong value, _) in CDefines.Parse(sources.Text(path), path))
                {
                    int split = define.IndexOf("__", StringComparison.Ordinal);
                    if (split <= 0)
                        continue;
                    string register = define[..split], rest = define[(split + 2)..];
                    bool shift = rest.EndsWith("__SHIFT", StringComparison.Ordinal);
                    if (!shift && !rest.EndsWith("_MASK", StringComparison.Ordinal))
                        continue;
                    string field = shift ? rest[..^"__SHIFT".Length] : rest[..^"_MASK".Length];
                    if (!data.Fields.TryGetValue(register, out var fields))
                        data.Fields.Add(register, fields = new(StringComparer.Ordinal));
                    fields.TryGetValue(field, out var known);
                    fields[field] = shift ? (known.Shift ?? (int)value, known.Mask) : (known.Shift, known.Mask ?? value);
                }
            }
            return data;
        }

        private static uint Entry(Definition d, Block block, string name)
        {
            if (d == null)
                return Absent;
            if (d.Offset >= 1u << 24 || d.BaseIndex >= 0xFF)
                throw new FormatException($"[{block.Class}] {name}: base {d.BaseIndex} offset {CodeWriter.Hex(d.Offset)} does not fit an entry");
            return (uint)d.BaseIndex << 24 | d.Offset;
        }

        private static Member Single(Block block, Selected s, List<LayoutData> layouts)
        {
            var entries = layouts.Select(l => new[] { Entry(l.Offsets.GetValueOrDefault(s.Name), block, s.Name) }).ToList();
            if (entries.All(e => e[0] == Absent))
                throw new FormatException($"selection.txt:{s.Line}: [{block.Class}] {s.Name} is in none of its layouts' files");
            return new Member(s.Name, false, 1, entries, [s.Name]);
        }

        private static Member Family(Block block, Selected s, List<LayoutData> layouts)
        {
            var pattern = new Regex("^" + Regex.Escape(s.Name).Replace("\\#", "#").Replace("#", "([0-9]+)") + "$");
            var units = layouts.Select(l => l.Offsets.Keys.Select(k => pattern.Match(k)).Where(m => m.Success)
                .ToDictionary(m => int.Parse(m.Groups[1].Value), m => m.Value)).ToList();
            int count = units.SelectMany(u => u.Keys).DefaultIfEmpty(-1).Max() + 1;
            if (count == 0)
                throw new FormatException($"selection.txt:{s.Line}: [{block.Class}] no register matches {s.Name}");
            var entries = layouts.Select((l, i) => Enumerable.Range(0, count)
                .Select(unit => units[i].TryGetValue(unit, out string name) ? Entry(l.Offsets[name], block, name) : Absent).ToArray()).ToList();
            List<string> registers = units.SelectMany(u => u.Values).Distinct().Order(StringComparer.Ordinal).ToList();
            return new Member(s.Name.Replace("#", ""), true, count, entries, registers);
        }

        /// <summary>
        /// The selected fields of a register (of every unit of a family, which must agree), from every layout that defines
        /// them, which must agree too: a field is one constant pair for all versions. Ordered by shift, then name.
        /// </summary>
        private static List<(string Field, int Shift, ulong Mask)> Fields(Block block, Selected s, List<string> registers, List<LayoutData> layouts)
        {
            var found = new SortedDictionary<string, (int Shift, ulong Mask)>(StringComparer.Ordinal);
            foreach (LayoutData layout in layouts)
            {
                foreach (string register in registers)
                {
                    if (!layout.Fields.TryGetValue(register, out var fields))
                        continue;
                    foreach ((string field, (int? shift, ulong? mask)) in fields)
                    {
                        if (shift == null || mask == null)
                            throw new FormatException($"[{block.Class}] {register}__{field}: a shift or a mask but not both");
                        if (found.TryGetValue(field, out var known) && known != (shift.Value, mask.Value))
                            throw new FormatException($"[{block.Class}] {s.Name} field {field} differs between units or versions; select the versions apart");
                        found[field] = (shift.Value, mask.Value);
                    }
                }
            }
            if (found.Count == 0)
                throw new FormatException($"selection.txt:{s.Line}: [{block.Class}] {s.Name} has no fields in any layout");
            IEnumerable<string> wanted = s.AllFields ? found.Keys : s.Fields;
            var result = new List<(string, int, ulong)>();
            foreach (string field in wanted)
            {
                if (!found.TryGetValue(field, out var f))
                    throw new FormatException($"selection.txt:{s.Line}: [{block.Class}] {s.Name} has no field {field}");
                result.Add((field, f.Shift, f.Mask));
            }
            return result.OrderBy(f => f.Item2).ThenBy(f => f.Item1, StringComparer.Ordinal).ToList();
        }

        private static string Describe(uint[] entries)
        {
            uint first = entries.FirstOrDefault(e => e != Absent, Absent);
            string one = first == Absent ? "absent" : $"base {first >> 24} {CodeWriter.Hex(first & 0xFFFFFF, 4)}";
            if (entries.Length == 1)
                return one;
            // Present units as ranges: "units 0-3, 16-19".
            var ranges = new List<string>();
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i] == Absent)
                    continue;
                int end = i;
                while (end + 1 < entries.Length && entries[end + 1] != Absent)
                    end++;
                ranges.Add(end == i ? $"{i}" : $"{i}-{end}");
                i = end;
            }
            return $"units {string.Join(", ", ranges)}, the first {one}";
        }
    }
}

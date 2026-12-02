using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// A file's golden register tables (<c>static const struct soc15_reg_golden NAME[]</c> of
    /// <c>SOC15_REG_GOLDEN_VALUE(GC, 0, regX, AND, OR)</c> entries), each emitted as a method over <see cref="Block"/>'s
    /// register class, so the driver applies amdgpu's and/or masks without copying a value by hand.
    /// </summary>
    public sealed record GoldenSet(string Class, string Block, string Path);

    public static partial class GoldenGen
    {
        [GeneratedRegex(@"static\s+const\s+struct\s+soc15_reg_golden\s+(\w+)\s*\[\s*\]\s*=\s*\{(.*?)\};", RegexOptions.Singleline)]
        private static partial Regex Table();

        [GeneratedRegex(@"SOC15_REG_GOLDEN_VALUE\(\s*(\w+)\s*,\s*(\d+)\s*,\s*reg(\w+)\s*,\s*(0x[0-9A-Fa-f]+)\s*,\s*(0x[0-9A-Fa-f]+)\s*\)")]
        private static partial Regex Entry();

        public static string Generate(Upstream upstream, Selection selection, Sources sources)
        {
            var w = CodeWriter.File("golden register settings: amdgpu's and/or masks per register, by table.",
                upstream.Golden.Select(g => sources.Cite(g.Path)));
            w.Open("namespace OsNet.Drivers.Amd.Registers");
            foreach (GoldenSet set in upstream.Golden)
            {
                string text = sources.Text(set.Path);
                var registers = selection.Of(set.Block).Where(s => !s.FieldsOnly && !s.Name.Contains('#')).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
                var tables = Table().Matches(text).ToDictionary(m => m.Groups[1].Value, m => m, StringComparer.Ordinal);
                w.Line($"/// <summary>Golden settings from {set.Path}, applied as <c>soc15_program_register_sequence()</c> does (<see cref=\"GoldenSetting.Apply\"/>).</summary>");
                w.Open($"public static class {set.Class}");
                foreach (Selected s in selection.Of(set.Class))
                {
                    if (!tables.TryGetValue(s.Name, out Match table))
                        throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {set.Path} has no golden table {s.Name}");
                    int line = text[..table.Index].Count(c => c == '\n') + 1;
                    w.Line($"/// <summary><c>{s.Name}</c> ({set.Path}:{line}).</summary>");
                    w.Line($"public static GoldenSetting[] {CodeWriter.Identifier(s.Name)}({set.Block} gc) =>");
                    w.Line("[");
                    MatchCollection entries = Entry().Matches(table.Groups[2].Value);
                    if (entries.Count == 0)
                        throw new FormatException($"{set.Path}:{line}: {s.Name} has no SOC15_REG_GOLDEN_VALUE entry");
                    foreach (Match e in entries)
                    {
                        if (e.Groups[1].Value != "GC" || e.Groups[2].Value != "0")
                            throw new FormatException($"{set.Path}: {s.Name}: {e.Value}: only GC instance 0 is generated");
                        string name = e.Groups[3].Value;
                        if (!registers.Contains(name))
                            throw new FormatException($"selection.txt:{s.Line}: {s.Name} sets {name}, which [{set.Block}] does not select");
                        uint and = uint.Parse(e.Groups[4].Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        uint or = uint.Parse(e.Groups[5].Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        w.Line($"    new(gc.{CodeWriter.Identifier(name)}, {CodeWriter.Hex(and)}, {CodeWriter.Hex(or)}, \"{name}\"),");
                    }
                    w.Line("];");
                }
                w.Close();
            }
            w.Close();
            return w.ToString();
        }
    }
}

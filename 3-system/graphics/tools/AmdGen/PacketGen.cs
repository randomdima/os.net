using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// The command packets: PM4 type-3 opcodes from the kernel's <c>nvd.h</c>, their GFX11 layouts per engine from Mesa's
    /// <c>cp_pm4_table_data_gfx11.json</c>, and SDMA 6.0's from the kernel's <c>sdma_v6_0_0_pkt_open.h</c>. A field is three
    /// constants: <c>X_Dword</c> (from the packet's first dword, the header), <c>X_Shift</c> and <c>X_Mask</c> (in place).
    /// </summary>
    public static partial class PacketGen
    {
        private sealed record Field(string Name, int Dword, int Low, int High, string Word, string Alternative)
        {
            public ulong Mask => (High - Low == 31 ? 0xFFFFFFFFUL : ((1UL << (High - Low + 1)) - 1)) << Low;
        }

        private static readonly (string Key, string Class, string What)[] Engines =
        [
            ("pfp", "Pfp", "the prefetch parser (graphics queue)"),
            ("meg", "Me", "the micro engine (graphics queue)"),
            ("mec", "Mec", "the compute micro engine (compute queues)"),
        ];

        public static string Pm4(Upstream upstream, Selection selection, Sources sources)
        {
            var w = CodeWriter.File("Pm4: the PM4 type-3 packets of GFX11.", new[] { upstream.Pm4Opcodes, upstream.Pm4Packets }.Select(sources.Cite));
            w.Open("namespace OsNet.Drivers.Amd.Packets");
            w.Line("/// <summary>");
            w.Line("/// PM4 type-3 packets for GFX11: opcodes and register windows, the header, and each selected packet's fields per");
            w.Line("/// engine. Fields named <c>reserved*</c> are left out; a name a packet uses for two places is suffixed with its");
            w.Line("/// word and alternative (<c>_3a</c>).");
            w.Line("/// </summary>");
            w.Open("public static class Pm4");
            EmitOpcodes(w, sources.Text(upstream.Pm4Opcodes), upstream.Pm4Opcodes);

            using JsonDocument json = JsonDocument.Parse(sources.Text(upstream.Pm4Packets));
            JsonElement types = json.RootElement.GetProperty("pm4_types");
            JsonElement packets = json.RootElement.GetProperty("pm4_packets");
            IReadOnlyList<Selected> wanted = selection.Of("Pm4");
            foreach (Selected s in wanted)
            {
                if (!Engines.Any(e => packets.GetProperty(e.Key).TryGetProperty(s.Name, out _)))
                    throw new FormatException($"selection.txt:{s.Line}: [Pm4] no engine has {s.Name}");
            }
            foreach ((string key, string cls, string what) in Engines)
            {
                w.Line();
                w.Summary($"The packets of {what}.");
                w.Open($"public static class {cls}");
                // The engines' headers differ: the MEC's has no predicate, shader or filter bits.
                w.Summary("The type-3 header (dword 0).");
                w.Open("public static class Header");
                EmitFields(w, Words(types.GetProperty(key).GetProperty("Type-3 Packets").GetProperty("word"), "Header"), header: true);
                w.Close();
                foreach (Selected s in wanted)
                {
                    if (!packets.GetProperty(key).TryGetProperty(s.Name, out JsonElement packet))
                        continue;
                    w.Line();
                    List<Field> fields = Words(packet.GetProperty("word"), s.Name);
                    w.Open($"public static class {CodeWriter.Identifier(s.Name)}");
                    w.Summary("Dwords with the header, as the table lays them out (a repeated tail counts once).");
                    w.Line($"public const int Dwords = {packet.GetProperty("word").EnumerateObject().Count()};");
                    EmitFields(w, fields, header: false);
                    if (packet.TryGetProperty("enum", out JsonElement enums))
                    {
                        foreach (JsonProperty e in enums.EnumerateObject().OrderBy(e => e.Name, StringComparer.Ordinal))
                        {
                            w.Open($"public static class {CodeWriter.Identifier(e.Name)}_Values");
                            foreach (JsonProperty v in e.Value.EnumerateObject().OrderBy(v => v.Value.GetProperty("value").GetUInt64()).ThenBy(v => v.Name, StringComparer.Ordinal))
                                w.Line($"public const uint {CodeWriter.Identifier(v.Name)} = {v.Value.GetProperty("value").GetUInt64()};");
                            w.Close();
                        }
                    }
                    w.Close();
                }
                w.Close();
            }
            w.Close();
            w.Close();
            return w.ToString();
        }

        [GeneratedRegex(@"^#\s*define\s+PACKET3_([A-Z0-9_]+)\s+(0x[0-9A-Fa-f]+)\s*$", RegexOptions.Multiline)]
        private static partial Regex Packet3Define();

        /// <summary>Every <c>PACKET3_X 0xNN</c> as an opcode, and the <c>_START</c>/<c>_END</c> register windows beyond a byte.</summary>
        private static void EmitOpcodes(CodeWriter w, string nvd, string path)
        {
            var opcodes = new List<(string, ulong)>();
            var windows = new List<(string, ulong)>();
            foreach (Match m in Packet3Define().Matches(nvd.Replace("\t", " ")))
            {
                ulong value = ulong.Parse(m.Groups[2].Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                string name = m.Groups[1].Value;
                if (value <= 0xFF)
                    opcodes.Add((name, value));
                else if (name.EndsWith("_START", StringComparison.Ordinal) || name.EndsWith("_END", StringComparison.Ordinal))
                    windows.Add((name, value));
                else
                    throw new FormatException($"{path}: PACKET3_{name} is neither an opcode nor a register window");
            }
            w.Summary($"The type-3 opcodes ({path}).");
            w.Open("public static class Opcode");
            foreach ((string name, ulong value) in opcodes)
                w.Line($"public const byte {name} = {CodeWriter.Hex(value, 2)};");
            w.Close();
            w.Line();
            w.Summary("The register windows the SET_*_REG packets address, in dwords: a packet's offset is from the window's start.");
            w.Open("public static class RegisterWindow");
            foreach ((string name, ulong value) in windows)
                w.Line($"public const uint {name} = {CodeWriter.Hex(value, 4)};");
            w.Close();
        }

        private static List<Field> Words(JsonElement words, string packet)
        {
            var fields = new List<Field>();
            foreach (JsonProperty word in words.EnumerateObject())
            {
                int dword = int.Parse(word.Name, CultureInfo.InvariantCulture) - 1;
                foreach (JsonProperty alternative in word.Value.EnumerateObject())
                {
                    if (alternative.Name == "header")
                        continue;
                    foreach (JsonProperty f in alternative.Value.EnumerateObject())
                    {
                        if (f.Name.StartsWith("reserved", StringComparison.Ordinal))
                            continue;
                        string[] bits = f.Value.GetProperty("bits").GetString().Split(':');
                        int high = int.Parse(bits[0], CultureInfo.InvariantCulture), low = bits.Length == 2 ? int.Parse(bits[1], CultureInfo.InvariantCulture) : high;
                        if (low > high || high > 31)
                            throw new FormatException($"{packet}: {f.Name} has bits {f.Value.GetProperty("bits").GetString()}");
                        fields.Add(new Field(f.Name, dword, low, high, word.Name, alternative.Name));
                    }
                }
            }
            // A name in two places (alternatives of a word, or two words) is named by both.
            var places = fields.GroupBy(f => f.Name).Where(g => g.Select(f => (f.Dword, f.Low, f.High)).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
            return fields.Select(f => places.Contains(f.Name) ? f with { Name = $"{f.Name}_{f.Word}{f.Alternative}" } : f)
                .DistinctBy(f => f.Name).ToList();
        }

        /// <summary>The header's fields (dword 0, no <c>_Dword</c>), or a packet's after its header.</summary>
        private static void EmitFields(CodeWriter w, List<Field> fields, bool header)
        {
            foreach (Field f in fields.Where(f => header ? f.Dword == 0 : f.Dword > 0))
            {
                string id = CodeWriter.Identifier(f.Name).TrimStart('@');
                if (!header)
                    w.Line($"public const int {id}_Dword = {f.Dword};");
                w.Line($"public const int {id}_Shift = {f.Low};");
                w.Line($"public const uint {id}_Mask = {CodeWriter.Hex(f.Mask)};");
            }
        }

        [GeneratedRegex(@"^#define (SDMA_PKT_[A-Z0-9_]+?)_([A-Z0-9_]+)_([a-z][a-z0-9_]*)_(offset|mask|shift)\s+(0x[0-9A-Fa-f]+|[0-9]+)\s*$")]
        private static partial Regex SdmaFieldDefine();

        [GeneratedRegex(@"Definitions for (SDMA_PKT_[A-Z0-9_]+) packet")]
        private static partial Regex SdmaPacketTitle();

        public static string Sdma(Upstream upstream, Selection selection, Sources sources)
        {
            string path = upstream.SdmaPackets, text = sources.Text(path);
            var w = CodeWriter.File("Sdma: the SDMA 6.0 packets.", [sources.Cite(path)]);
            w.Open("namespace OsNet.Drivers.Amd.Packets");
            w.Line("/// <summary>");
            w.Line("/// SDMA 6.0's packets: opcodes, sub-opcodes, and each selected packet's fields as <c>WORD_field_Dword</c>,");
            w.Line("/// <c>_Shift</c> and <c>_Mask</c> (in place).");
            w.Line("/// </summary>");
            w.Open("public static class Sdma");
            var defines = CDefines.Parse(text, path);
            foreach ((string prefix, string cls) in new[] { ("SDMA_OP_", "Op"), ("SDMA_SUBOP_", "SubOp") })
            {
                w.Open($"public static class {cls}");
                foreach ((string name, ulong value, _) in defines.Where(d => d.Name.StartsWith(prefix, StringComparison.Ordinal)))
                    w.Line($"public const uint {name[prefix.Length..]} = {value};");
                w.Close();
                w.Line();
            }

            // Packet sections, each opened by its "Definitions for SDMA_PKT_X packet" comment, so a word name is never
            // mistaken for part of the packet's (COPY_LINEAR and COPY_LINEAR_BC share a prefix).
            var sections = new Dictionary<string, List<Field>>(StringComparer.Ordinal);
            string current = null;
            var parts = new Dictionary<(string Word, string Field), (ulong? Offset, ulong? Mask, ulong? Shift)>();
            foreach (string line in text.Split('\n'))
            {
                Match title = SdmaPacketTitle().Match(line);
                if (title.Success)
                {
                    Flush();
                    current = title.Groups[1].Value;
                    continue;
                }
                Match m = SdmaFieldDefine().Match(line.TrimEnd());
                if (!m.Success || current == null)
                    continue;
                string full = m.Groups[1].Value + "_" + m.Groups[2].Value;
                if (!full.StartsWith(current + "_", StringComparison.Ordinal))
                    continue;
                string word = full[(current.Length + 1)..];
                ulong value = m.Groups[5].Value.StartsWith("0x", StringComparison.Ordinal)
                    ? ulong.Parse(m.Groups[5].Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : ulong.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
                parts.TryGetValue((word, m.Groups[3].Value), out var known);
                parts[(word, m.Groups[3].Value)] = m.Groups[4].Value switch
                {
                    "offset" => (value, known.Mask, known.Shift),
                    "mask" => (known.Offset, value, known.Shift),
                    _ => (known.Offset, known.Mask, value),
                };
            }
            Flush();

            void Flush()
            {
                if (current == null)
                    return;
                var fields = new List<Field>();
                foreach (((string word, string field), (ulong? offset, ulong? mask, ulong? shift)) in parts)
                {
                    if (offset == null || mask == null || shift == null || mask.Value == 0 || ((mask.Value + 1) & mask.Value) != 0)
                        throw new FormatException($"{path}: {current}_{word}_{field} lacks an offset, mask or shift, or its mask is not contiguous");
                    int width = System.Numerics.BitOperations.PopCount(mask.Value);
                    fields.Add(new Field($"{word}_{field}", (int)offset.Value, (int)shift.Value, (int)shift.Value + width - 1, word, ""));
                }
                sections[current] = fields;
                parts.Clear();
            }

            bool first = true;
            foreach (Selected s in selection.Of("Sdma"))
            {
                if (!sections.TryGetValue("SDMA_PKT_" + s.Name, out List<Field> fields))
                    throw new FormatException($"selection.txt:{s.Line}: [Sdma] {path} has no SDMA_PKT_{s.Name}");
                if (!first)
                    w.Line();
                first = false;
                w.Open($"public static class {s.Name}");
                w.Line($"public const int Dwords = {fields.Max(f => f.Dword) + 1};");
                foreach (Field f in fields)
                {
                    if (f.High > 31)
                        throw new FormatException($"{path}: SDMA_PKT_{s.Name} {f.Name} crosses its dword");
                    w.Line($"public const int {f.Name}_Dword = {f.Dword};");
                    w.Line($"public const int {f.Name}_Shift = {f.Low};");
                    w.Line($"public const uint {f.Name}_Mask = {CodeWriter.Hex(f.Mask)};");
                }
                w.Close();
            }
            w.Close();
            w.Close();
            return w.ToString();
        }
    }
}

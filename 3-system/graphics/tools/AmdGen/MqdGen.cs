using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// The memory queue descriptors of <c>v11_structs.h</c> as sequential structs of 32-bit fields, one per dword, each
    /// checked against the hex offset its comment states (the last two of <c>v11_sdma_mqd</c> state none).
    /// </summary>
    public static partial class MqdGen
    {
        [GeneratedRegex(@"^struct\s+(\w+)\s*\{\s*$")]
        private static partial Regex StructStart();

        [GeneratedRegex(@"^\s*uint32_t\s+(\w+);\s*(?://\s*offset:\s*(\d+)\s*\(0x([0-9A-Fa-f]+)\))?\s*$")]
        private static partial Regex Member();

        public static string Generate(Upstream upstream, Sources sources)
        {
            string path = upstream.Mqds;
            var w = CodeWriter.File("Mqds: the GFX11 memory queue descriptors.", [sources.Cite(path)], "System.Runtime.InteropServices");
            w.Open("namespace OsNet.Drivers.Amd.Queues");
            string current = null;
            int dword = 0, structs = 0, number = 0;
            foreach (string raw in sources.Text(path).Split('\n'))
            {
                number++;
                string line = raw.TrimEnd();
                Match start = StructStart().Match(line);
                if (start.Success)
                {
                    current = start.Groups[1].Value;
                    dword = 0;
                    if (structs++ > 0)
                        w.Line();
                    w.Line($"/// <summary><c>struct {current}</c> ({path}:{number}): one field per dword, as the CP reads it from memory.</summary>");
                    w.Line("[StructLayout(LayoutKind.Sequential)]");
                    w.Open($"public struct {Pascal(current)}");
                    continue;
                }
                if (current == null)
                    continue;
                if (line == "};")
                {
                    w.Line();
                    w.Line($"public const int Dwords = {dword};");
                    w.Close();
                    current = null;
                    continue;
                }
                Match m = Member().Match(line);
                if (!m.Success)
                {
                    if (line.Trim().Length == 0 || line.TrimStart().StartsWith("/*", StringComparison.Ordinal))
                        continue;
                    throw new FormatException($"{path}:{number}: not a uint32_t member of {current}: {line.Trim()}");
                }
                // The hex offset is checked, not the decimal: v11_sdma_mqd's decimals restart at 0 from reserved_71 while
                // the hex goes on (0x47), a slip in the comments.
                if (m.Groups[3].Success && int.Parse(m.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) != dword)
                    throw new FormatException($"{path}:{number}: {m.Groups[1].Value} says offset 0x{m.Groups[3].Value}, its place is {dword}");
                w.Line($"public uint {CodeWriter.Identifier(m.Groups[1].Value)};    // {dword}");
                dword++;
            }
            if (structs == 0 || current != null)
                throw new FormatException($"{path}: no complete struct");
            w.Close();
            return w.ToString();
        }

        /// <summary><c>v11_compute_mqd</c> → <c>V11ComputeMqd</c>.</summary>
        private static string Pascal(string name)
        {
            var text = new StringBuilder();
            foreach (string part in name.Split('_', StringSplitOptions.RemoveEmptyEntries))
                text.Append(char.ToUpperInvariant(part[0])).Append(part[1..]);
            return text.ToString();
        }
    }
}

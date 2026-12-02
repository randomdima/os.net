using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// A clear-state header's context extents (<c>static const struct cs_extent_def NAME_SECT_CONTEXT_defs[]</c> naming
    /// <c>static const unsigned int</c> value arrays), emitted as <see cref="ClearStateSet.Class"/>'s <c>Context</c>: the
    /// registers <c>gfx_v11_0_cp_gfx_start()</c> writes between <c>PREAMBLE_BEGIN_CLEAR_STATE</c> and its end, and the RLC's
    /// clear-state buffer holds (<c>gfx_v11_0_get_csb_buffer()</c>).
    /// </summary>
    public static partial class ClearStateGen
    {
        [GeneratedRegex(@"static\s+const\s+unsigned\s+int\s+(\w+)\s*\[\s*\]\s*=\s*\{(.*?)\};", RegexOptions.Singleline)]
        private static partial Regex Values();

        [GeneratedRegex(@"static\s+const\s+struct\s+cs_extent_def\s+(\w+_SECT_CONTEXT_defs)\s*\[\s*\]\s*=\s*\{(.*?)\};", RegexOptions.Singleline)]
        private static partial Regex Extents();

        [GeneratedRegex(@"\{\s*(\w+)\s*,\s*(0x[0-9A-Fa-f]+)\s*,\s*(\d+)\s*\}")]
        private static partial Regex Extent();

        [GeneratedRegex(@"\b(?:0x([0-9A-Fa-f]+)|(\d+))\b")]
        private static partial Regex Number();

        public static string Generate(ClearStateSet set, Sources sources)
        {
            string text = sources.Text(set.Path);
            Dictionary<string, uint[]> arrays = Values().Matches(text).ToDictionary(m => m.Groups[1].Value,
                m => Number().Matches(StripComments(m.Groups[2].Value)).Select(Parse).ToArray(),
                StringComparer.Ordinal);
            MatchCollection tables = Extents().Matches(text);
            if (tables.Count != 1)
                throw new FormatException($"{set.Path}: {tables.Count} SECT_CONTEXT extent tables, not one");
            Match table = tables[0];
            int tableLine = text[..table.Index].Count(c => c == '\n') + 1;

            var w = CodeWriter.File("the clear state: the context registers' values the CP and the RLC start a graphics context from.", [sources.Cite(set.Path)]);
            w.Open("namespace OsNet.Drivers.Amd.Registers");
            w.Line($"/// <summary><c>{table.Groups[1].Value}</c> ({set.Path}:{tableLine}): each extent's first register (a dword address) and its values.</summary>");
            w.Open($"public static class {set.Class}");
            w.Line("public static readonly ClearStateExtent[] Context =");
            w.Line("[");
            int count = 0;
            foreach (Match e in Extent().Matches(table.Groups[2].Value))
            {
                string name = e.Groups[1].Value;
                uint register = uint.Parse(e.Groups[2].Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                int length = int.Parse(e.Groups[3].Value, CultureInfo.InvariantCulture);
                if (!arrays.TryGetValue(name, out uint[] values))
                    throw new FormatException($"{set.Path}: extent {name} names no value array");
                if (values.Length != length)
                    throw new FormatException($"{set.Path}: {name} has {values.Length} values, its extent says {length}");
                w.Line($"    new({CodeWriter.Hex(register)},");
                w.Line("    [");
                for (int i = 0; i < values.Length; i += 8)
                    w.Line("        " + string.Join(" ", values.Skip(i).Take(8).Select(v => CodeWriter.Hex(v) + ",")));
                w.Line("    ]),");
                count++;
            }
            if (count == 0)
                throw new FormatException($"{set.Path}: the SECT_CONTEXT table has no extent");
            w.Line("];");
            w.Close();
            w.Close();
            return w.ToString();
        }

        /// <summary>A value: hexadecimal, or a decimal 0 where the header marks a hole.</summary>
        private static uint Parse(Match m) => m.Groups[1].Success
            ? uint.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : uint.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);

        private static string StripComments(string body) => Regex.Replace(body, @"//[^\n]*", "");
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// The plain numeric object-like macros of a C file (<c>#define NAME 0x1F</c>, <c>#define NAME 12</c>, with an optional
    /// <c>U</c>/<c>L</c> suffix), in file order. Function-like macros and expressions are not numbers and are skipped.
    /// </summary>
    public static partial class CDefines
    {
        [GeneratedRegex(@"^\s*#\s*define\s+([A-Za-z_][A-Za-z0-9_]*)\s+(0[xX][0-9A-Fa-f]+|[0-9]+)[uUlL]*\s*(?:/[/*].*)?$")]
        private static partial Regex NumericDefine();

        /// <summary><c>#define NAME (1 &lt;&lt; N)</c>, and the field macro <c>#define NAME(x) ((x) &lt;&lt; N)</c>.</summary>
        [GeneratedRegex(@"^\s*#\s*define\s+([A-Za-z_][A-Za-z0-9_]*)(?:\(x\)\s+\(\(x\)|\s+\(1)\s*<<\s*([0-9]+)\s*\)\s*(?:/[/*].*)?$")]
        private static partial Regex BitDefine();

        /// <param name="bits">
        /// Also take single bits: <c>(1 &lt;&lt; N)</c> as its number, and a field macro <c>NAME(x) ((x) &lt;&lt; N)</c> as
        /// <c>NAME(1)</c>, which is how amdgpu writes the flags it sets (nvd.h's GCR controls).
        /// </param>
        public static IReadOnlyList<(string Name, ulong Value, int Line)> Parse(string text, string file, bool bits = false)
        {
            var defines = new List<(string, ulong, int)>();
            var seen = new Dictionary<string, ulong>(StringComparer.Ordinal);
            int number = 0;
            foreach (string line in text.Split('\n'))
            {
                number++;
                Match m = NumericDefine().Match(line.TrimEnd('\r'));
                Match bit = m.Success || !bits ? null : BitDefine().Match(line.TrimEnd('\r'));
                if (!m.Success && bit is not { Success: true })
                    continue;
                string name = (m.Success ? m : bit).Groups[1].Value, literal = m.Success ? m.Groups[2].Value : null;
                ulong value = !m.Success ? 1UL << int.Parse(bit.Groups[2].Value, CultureInfo.InvariantCulture)
                    : literal.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? ulong.Parse(literal.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : ulong.Parse(literal, CultureInfo.InvariantCulture);
                if (seen.TryGetValue(name, out ulong earlier))
                {
                    if (earlier != value)
                        throw new FormatException($"{file}:{number}: {name} defined again with another value");
                    continue;
                }
                seen.Add(name, value);
                defines.Add((name, value, number));
            }
            return defines;
        }
    }
}

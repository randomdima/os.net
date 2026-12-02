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

        public static IReadOnlyList<(string Name, ulong Value, int Line)> Parse(string text, string file)
        {
            var defines = new List<(string, ulong, int)>();
            var seen = new Dictionary<string, ulong>(StringComparer.Ordinal);
            int number = 0;
            foreach (string line in text.Split('\n'))
            {
                number++;
                Match m = NumericDefine().Match(line.TrimEnd('\r'));
                if (!m.Success)
                    continue;
                string name = m.Groups[1].Value, literal = m.Groups[2].Value;
                ulong value = literal.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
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

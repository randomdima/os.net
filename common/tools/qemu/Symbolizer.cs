using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OsNet.Qemu
{
    /// <summary>
    /// Names the raw frames a panic or the NMI dump prints (lines `  in 0x…` for an interrupted instruction, `  at 0x…`
    /// for a return address) with llvm-symbolizer over the kernel's ELF.
    /// </summary>
    public static partial class Symbolizer
    {
        [GeneratedRegex(@"^\s+(in|at) 0x([0-9a-f]{16})", RegexOptions.Multiline)]
        private static partial Regex Frame();

        /// <summary>Whether <paramref name="log"/> has frames to name.</summary>
        public static bool HasFrames(string log) => Frame().IsMatch(log);

        /// <summary>One line per frame: kind, address and function; empty without frames.</summary>
        public static List<string> Symbolize(string log, string elf)
        {
            var frames = Frame().Matches(log).Select(m => (Kind: m.Groups[1].Value, Address: "0x" + m.Groups[2].Value)).ToList();
            if (frames.Count == 0)
                return [];
            // A return address is the instruction after the call: look up the byte before it.
            IEnumerable<string> lookups = frames.Select(f => f.Kind == "at"
                ? "0x" + (ulong.Parse(f.Address[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) - 1).ToString("x", CultureInfo.InvariantCulture)
                : f.Address);
            var start = new ProcessStartInfo("llvm-symbolizer")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            foreach (string argument in new[] { $"--obj={elf}", "--functions=linkage", "--no-inlines", "--output-style=GNU" })
                start.ArgumentList.Add(argument);
            using Process symbolizer = Process.Start(start);
            symbolizer.StandardInput.Write(string.Join('\n', lookups) + "\n");
            symbolizer.StandardInput.Close();
            // GNU style: the function's line, then its file:line line, for each address.
            string[] lines = symbolizer.StandardOutput.ReadToEnd().Split('\n');
            symbolizer.WaitForExit();
            return frames.Select((f, i) => $"    {f.Kind} {f.Address}  {(2 * i < lines.Length ? lines[2 * i] : "?")}").ToList();
        }
    }
}

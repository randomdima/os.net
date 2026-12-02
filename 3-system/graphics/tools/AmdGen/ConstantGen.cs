using System;
using System.Collections.Generic;
using System.Linq;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// <c>AmdRegisters</c>: every block's register class resolved from one discovery table, and the constant sets (the
    /// offsets amdgpu reads before it knows any base, the SMN addresses).
    /// </summary>
    public static class ConstantGen
    {
        public static string Generate(Upstream upstream, Selection selection, Sources sources)
        {
            var w = CodeWriter.File("AmdRegisters: every block's registers from one discovery table, and the fixed constants.",
                upstream.Constants.Select(c => sources.Cite(c.Path)), "OsNet.Drivers.Amd.Discovery");
            w.Open("namespace OsNet.Drivers.Amd.Registers");
            w.Line("/// <summary>");
            w.Line("/// Each block's registers for the versions its discovery entry (instance 0) names; a property is null when the block is");
            w.Line("/// absent or there are no definitions for its version.");
            w.Line("/// </summary>");
            w.Open("public sealed class AmdRegisters");
            foreach (Block block in upstream.Blocks)
                w.Line($"public {block.Class} {Property(block)} {{ get; private init; }}");
            w.Line();
            w.Line("public static AmdRegisters From(IpDiscoveryTable discovery) => new()");
            w.Line("{");
            foreach (Block block in upstream.Blocks)
                w.Line($"    {Property(block)} = discovery.Find(HardwareId.{block.HardwareId}) is {{ }} {Property(block).ToLowerInvariant()} ? {block.Class}.For({Property(block).ToLowerInvariant()}) : null,");
            w.Line("};");
            w.Close();
            foreach (ConstantSet set in upstream.Constants)
            {
                var defines = CDefines.Parse(sources.Text(set.Path), set.Path, set.Bits)
                    .Where(d => d.Name.StartsWith(set.Strip, StringComparison.Ordinal))
                    .ToDictionary(d => d.Name[set.Strip.Length..], d => d);
                w.Line();
                w.Summary($"Constants from {set.Path}.");
                w.Open($"public static class {set.Class}");
                foreach (Selected s in selection.Of(set.Class))
                {
                    if (!defines.TryGetValue(s.Name, out var d))
                        throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {set.Path} defines no {set.Strip}{s.Name}");
                    if (d.Value > uint.MaxValue)
                        throw new FormatException($"[{set.Class}] {s.Name} does not fit 32 bits");
                    w.Line($"public const uint {CodeWriter.Identifier(s.Name)} = {CodeWriter.Hex(d.Value)};    // :{d.Line}");
                }
                w.Close();
            }
            w.Close();
            return w.ToString();
        }

        private static string Property(Block block) => block.Class.EndsWith("Registers", StringComparison.Ordinal) ? block.Class[..^"Registers".Length] : block.Class;
    }
}

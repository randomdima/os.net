using System;
using System.Collections.Generic;
using System.Linq;

namespace OsNet.Tools.AmdGen
{
    /// <summary>Every generated file from the manifest, the selection and the sources' texts: the same inputs give the same bytes.</summary>
    public static class Generator
    {
        public static SortedDictionary<string, string> Generate(Upstream upstream, Selection selection, Func<SourceFile, string> load)
        {
            var sources = new Sources(upstream, load);
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var known = new HashSet<string>(StringComparer.Ordinal) { "Pm4", "Sdma" };
            foreach (Block block in upstream.Blocks)
            {
                files.Add($"{block.Class}.g.cs", RegisterGen.Generate(block, selection.Of(block.Class), sources));
                known.Add(block.Class);
            }
            files.Add("AmdRegisters.g.cs", ConstantGen.Generate(upstream, selection, sources));
            known.UnionWith(upstream.Constants.Select(c => c.Class));
            if (upstream.Golden.Count > 0)
                files.Add("GoldenSettings.g.cs", GoldenGen.Generate(upstream, selection, sources));
            known.UnionWith(upstream.Golden.Select(g => g.Class));
            if (upstream.Pm4Opcodes != null && upstream.Pm4Packets != null)
                files.Add("Pm4.g.cs", PacketGen.Pm4(upstream, selection, sources));
            if (upstream.SdmaPackets != null)
                files.Add("Sdma.g.cs", PacketGen.Sdma(upstream, selection, sources));
            if (upstream.Mqds != null)
                files.Add("Mqds.g.cs", MqdGen.Generate(upstream, sources));
            foreach (IsaSet set in upstream.Isa)
            {
                files.Add($"{set.Class}.g.cs", IsaGen.Generate(set, selection, sources));
                known.Add(set.Class);
            }
            foreach (SwizzleSet set in upstream.Swizzle)
            {
                files.Add($"{set.Class}.g.cs", SwizzleGen.Generate(set, selection, sources));
                known.Add(set.Class);
            }
            foreach (ClearStateSet set in upstream.ClearState)
            {
                files.Add($"{set.Class}.g.cs", ClearStateGen.Generate(set, sources));
                known.Add(set.Class);
            }
            string stray = selection.Sections.FirstOrDefault(s => !known.Contains(s));
            if (stray != null)
                throw new FormatException($"selection.txt: [{stray}] is no block, constant set or packet table of upstream.txt");
            return files;
        }
    }
}

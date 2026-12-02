using System;
using System.Collections.Generic;
using System.Linq;

namespace OsNet.Tools.AmdGen
{
    /// <summary>A pinned upstream repository: files are fetched from <see cref="UrlTemplate"/> at <see cref="Commit"/>.</summary>
    /// <remarks>
    /// A template without <c>{path}</c> names one zip archive at the pinned release, whose members are the repository's
    /// files (GPUOpen's machine-readable ISA).
    /// </remarks>
    public sealed record Repo(string Name, string UrlTemplate, string Commit, string Tag)
    {
        public string Url(string path) => UrlTemplate.Replace("{commit}", Commit).Replace("{path}", path);

        public bool IsArchive => !UrlTemplate.Contains("{path}", StringComparison.Ordinal);

        /// <summary>The cache's directory name: a git commit's first 12 digits, a release's whole name.</summary>
        public string CacheName => $"{Name}-{(Commit.Length == 40 && Commit.All(char.IsAsciiHexDigitLower) ? Commit[..12] : Commit)}";
    }

    public sealed record SourceFile(Repo Repo, string Path, string Sha256);

    /// <summary>
    /// A file register offsets are read from. With <see cref="Suffix"/>, only the names that end with it count, without
    /// it (amdgpu's per-version overrides in its .c files, <c>regRLC_RLCS_BOOTLOAD_STATUS_gc_11_0_1</c>).
    /// </summary>
    public sealed record OffsetSource(string Path, string Suffix);

    /// <summary>
    /// The IP versions amdgpu drives with one set of definitions: offsets from the first of <see cref="Offsets"/> that
    /// defines a name, fields from any of <see cref="Fields"/>.
    /// </summary>
    public sealed record Layout(IReadOnlyList<(int Major, int Minor, int Revision)> Versions, IReadOnlyList<OffsetSource> Offsets, IReadOnlyList<string> Fields)
    {
        public string VersionText => string.Join(", ", Versions.Select(v => $"{v.Major}.{v.Minor}.{v.Revision}"));
    }

    /// <summary>One generated register class: an IP block (its discovery hardware ID) and its layouts.</summary>
    public sealed record Block(string Class, string HardwareId, IReadOnlyList<Layout> Layouts);

    /// <summary>
    /// Plain numeric defines of one file (<c>#define [Strip]NAME value</c>), emitted as constants of <see cref="Class"/>;
    /// with <see cref="Bits"/> also single-bit flags (<see cref="CDefines.Parse"/>).
    /// </summary>
    public sealed record ConstantSet(string Class, string Path, string Strip, bool Bits = false);

    /// <summary>A file's clear-state tables (<c>cs_extent_def</c> arrays of <c>SECT_CONTEXT</c>), emitted as <see cref="Class"/> (<see cref="ClearStateGen"/>).</summary>
    public sealed record ClearStateSet(string Class, string Path);

    /// <summary>An ISA's encodings and the selected instructions from AMD's machine-readable ISA XML (<see cref="IsaGen"/>).</summary>
    public sealed record IsaSet(string Class, string Path);

    /// <summary>
    /// upstream.txt: the pinned repositories and files, and what is generated from which. Line-oriented; '#' starts a
    /// comment.
    /// </summary>
    public sealed class Upstream
    {
        public IReadOnlyList<Repo> Repos { get; private init; }
        public IReadOnlyList<SourceFile> Files { get; private init; }
        public IReadOnlyList<Block> Blocks { get; private init; }
        public IReadOnlyList<ConstantSet> Constants { get; private init; }
        public IReadOnlyList<GoldenSet> Golden { get; private init; }
        public string Pm4Opcodes { get; private init; }
        public string Pm4Packets { get; private init; }
        public string SdmaPackets { get; private init; }
        public string Mqds { get; private init; }
        public IReadOnlyList<IsaSet> Isa { get; private init; }
        public IReadOnlyList<SwizzleSet> Swizzle { get; private init; }
        public IReadOnlyList<ClearStateSet> ClearState { get; private init; }

        public SourceFile File(string path)
            => Files.FirstOrDefault(f => f.Path == path) ?? throw new FormatException($"upstream: {path} is used but has no file line");

        public static Upstream Parse(string text)
        {
            var repos = new List<Repo>();
            var files = new List<SourceFile>();
            var blocks = new List<Block>();
            var constants = new List<ConstantSet>();
            var golden = new List<GoldenSet>();
            var isa = new List<IsaSet>();
            var swizzle = new List<SwizzleSet>();
            var clearState = new List<ClearStateSet>();
            string pm4Opcodes = null, pm4Packets = null, sdma = null, mqds = null;
            List<Layout> layouts = null;
            List<OffsetSource> offsets = null;
            List<string> fields = null;
            int number = 0;
            foreach (string raw in text.Split('\n'))
            {
                number++;
                string line = raw.Split('#')[0].Trim();
                if (line.Length == 0)
                    continue;
                string[] w = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                string Error(string why) => $"upstream.txt:{number}: {why}: {line}";
                switch (w[0])
                {
                    case "repo" when w.Length is 4 or 5:
                        repos.Add(new Repo(w[1], w[2], w[3], w.Length == 5 ? w[4] : null));
                        break;
                    case "file" when w.Length == 4:
                        Repo repo = repos.FirstOrDefault(r => r.Name == w[1]) ?? throw new FormatException(Error("unknown repo"));
                        files.Add(new SourceFile(repo, w[2], w[3]));
                        break;
                    case "block" when w.Length == 3:
                        layouts = [];
                        blocks.Add(new Block(w[1], w[2], layouts));
                        break;
                    case "layout" when w.Length >= 2 && layouts != null:
                        offsets = [];
                        fields = [];
                        layouts.Add(new Layout(w.Skip(1).Select(v => ParseVersion(v, Error)).ToList(), offsets, fields));
                        break;
                    case "offsets" when w.Length is 2 or 3 && offsets != null:
                        offsets.Add(new OffsetSource(w[1], w.Length == 3 ? Option(w[2], "suffix", Error) : null));
                        break;
                    case "fields" when w.Length == 2 && fields != null:
                        fields.Add(w[1]);
                        break;
                    case "constants" when w.Length is >= 3 and <= 5:
                        bool bits = w[^1] == "bits";
                        int options = w.Length - 3 - (bits ? 1 : 0);
                        if (options > 1)
                            throw new FormatException(Error("not understood"));
                        constants.Add(new ConstantSet(w[1], w[2], options == 1 ? Option(w[3], "strip", Error) : "", bits));
                        break;
                    case "isa" when w.Length == 3:
                        isa.Add(new IsaSet(w[1], w[2]));
                        break;
                    case "swizzle" when w.Length == 4:
                        swizzle.Add(new SwizzleSet(w[1], w[2], w[3]));
                        break;
                    case "clearstate" when w.Length == 3:
                        clearState.Add(new ClearStateSet(w[1], w[2]));
                        break;
                    case "golden" when w.Length == 4:
                        golden.Add(new GoldenSet(w[1], w[2], w[3]));
                        break;
                    case "pm4-opcodes" when w.Length == 2:
                        pm4Opcodes = w[1];
                        break;
                    case "pm4-packets" when w.Length == 2:
                        pm4Packets = w[1];
                        break;
                    case "sdma-packets" when w.Length == 2:
                        sdma = w[1];
                        break;
                    case "mqds" when w.Length == 2:
                        mqds = w[1];
                        break;
                    default:
                        throw new FormatException(Error("not understood"));
                }
            }
            var upstream = new Upstream
            {
                Repos = repos, Files = files, Blocks = blocks, Constants = constants, Golden = golden,
                Pm4Opcodes = pm4Opcodes, Pm4Packets = pm4Packets, SdmaPackets = sdma, Mqds = mqds, Isa = isa, Swizzle = swizzle, ClearState = clearState,
            };
            foreach (string path in upstream.UsedPaths())
                upstream.File(path);
            return upstream;
        }

        /// <summary>Every file something is generated from, in a stable order.</summary>
        public IEnumerable<string> UsedPaths()
            => Blocks.SelectMany(b => b.Layouts).SelectMany(l => l.Offsets.Select(o => o.Path).Concat(l.Fields))
                .Concat(Constants.Select(c => c.Path))
                .Concat(Golden.Select(g => g.Path))
                .Concat(Isa.Select(i => i.Path))
                .Concat(Swizzle.SelectMany(s => new[] { s.EnumPath, s.PatternPath }))
                .Concat(ClearState.Select(c => c.Path))
                .Concat(new[] { Pm4Opcodes, Pm4Packets, SdmaPackets, Mqds }.Where(p => p != null))
                .Distinct();

        private static (int, int, int) ParseVersion(string text, Func<string, string> error)
        {
            string[] parts = text.Split('.');
            if (parts.Length != 3 || !parts.All(p => int.TryParse(p, out _)))
                throw new FormatException(error($"version '{text}' is not MAJOR.MINOR.REVISION"));
            return (int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
        }

        private static string Option(string word, string name, Func<string, string> error)
            => word.StartsWith(name + "=", StringComparison.Ordinal) ? word[(name.Length + 1)..] : throw new FormatException(error($"expected {name}="));
    }
}

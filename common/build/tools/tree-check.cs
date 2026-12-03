#!/usr/bin/env -S dotnet run --file
#:property Nullable=enable
// The repository's own rules (Restructure-Plan.md §4.1), over the files git tracks or would track:
//   structure: at most 6 subfolders per folder (dot-folders do not count); a folder with subfolders holds only index
//              files (README.md, build manifests, NuGet.config) and docs (*.md) of its own level; LICENSE files and
//              dotfiles are allowed anywhere, and the root also holds global.json and Directory.Build.rsp;
//   layers:    no project or imported build file references a layer above its own (1-boot < 2-runtime < 3-system < 4-apps), an error; a slice
//              references only its layer's common/, itself and lower layers, but the layer's root projects and its test
//              runner (common/tests) may reference any slice; sibling-slice references are warnings until the assembly
//              splits of Restructure-Plan.md stage 5 (OS-Plan.md §3.14);
//   links:     every relative link in a Markdown file names a file or folder that exists;
//   packages:  the README's prerequisites name every Fedora package, and CI's workflow every Ubuntu package, of the build
//              and test roles in common/build/prerequisites.targets;
//   host:      code that runs on the development machine is apart from code in the image (Build-Plan.md M11): a script
//              or file-based program is under a tools/ or tests/ folder or common/build, and no image project references
//              a host project but as an analyzer. Host code is what is under a tools/ folder or a tests/ folder other
//              than tests/apps/ (the image's IL fixtures), as Directory.Build.props decides OsNetHost.
//
//   common/build/tools/tree-check.cs            fail on a violation (dotnet build -t:TreeCheck)
//   common/build/tools/tree-check.cs --report   list them, exit 0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

bool report = args.Contains("--report");
string root = Git(Directory.GetCurrentDirectory(), "rev-parse", "--show-toplevel").Trim();
string[] files = Git(root, "ls-files", "--cached", "--others", "--exclude-standard", "-z")
    .Split('\0', StringSplitOptions.RemoveEmptyEntries)
    .Where(f => File.Exists(Path.Combine(root, f)) || Directory.Exists(Path.Combine(root, f)))
    .ToArray();

var structure = Structure.Violations(files);
foreach (string line in structure)
    Console.WriteLine(line);
Console.WriteLine($"check-structure: {structure.Count} violation(s)");

var (errors, warnings) = Layers.Findings(root, files);
foreach (string line in errors)
    Console.WriteLine("error: " + line);
foreach (string line in warnings)
    Console.WriteLine("warning: " + line);
Console.WriteLine($"check-layers: {errors.Count} error(s), {warnings.Count} warning(s)");

var dangling = Links.Dangling(root, files);
foreach (string line in dangling)
    Console.WriteLine(line);
Console.WriteLine($"check-links: {dangling.Count} dangling link(s)");

var unlisted = Packages.Unlisted(root);
foreach (string line in unlisted)
    Console.WriteLine(line);
Console.WriteLine($"check-packages: {unlisted.Count} unlisted package(s)");

var misplaced = Host.Violations(root, files);
foreach (string line in misplaced)
    Console.WriteLine(line);
Console.WriteLine($"check-host: {misplaced.Count} violation(s)");

return report || (structure.Count == 0 && errors.Count == 0 && dangling.Count == 0 && unlisted.Count == 0 && misplaced.Count == 0) ? 0 : 1;

static string Git(string directory, params string[] arguments)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true };
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    using var git = Process.Start(start)!;
    string output = git.StandardOutput.ReadToEnd();
    git.WaitForExit();
    if (git.ExitCode != 0)
        throw new InvalidOperationException($"git {string.Join(' ', arguments)} exited {git.ExitCode}");
    return output;
}

static class Structure
{
    const int MaxSubfolders = 6;
    static readonly HashSet<string> IndexNames = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "NuGet.config"];
    static readonly HashSet<string> IndexSuffixes = [".md", ".csproj", ".proj", ".targets", ".slnf"];
    static readonly HashSet<string> RootOnly = ["global.json", "Directory.Build.rsp"];

    public static List<string> Violations(IEnumerable<string> files)
    {
        var subfolders = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var loose = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string file in files)
        {
            string[] parts = file.Split('/');
            if (parts[..^1].Any(p => p.StartsWith('.')))
                continue;
            string parent = ".";
            for (int i = 0; i < parts.Length - 1; i++)
            {
                Get(subfolders, parent).Add(parts[i]);
                parent = string.Join('/', parts[..(i + 1)]);
            }
            Get(loose, parent).Add(parts[^1]);
        }

        var found = new List<string>();
        foreach (string folder in subfolders.Keys.Union(loose.Keys).Order(StringComparer.Ordinal))
        {
            var subs = subfolders.GetValueOrDefault(folder) ?? [];
            if (subs.Count > MaxSubfolders)
                found.Add($"{folder}: {subs.Count} subfolders (max {MaxSubfolders}): {string.Join(", ", subs)}");
            if (subs.Count == 0)
                continue;
            var stray = (loose.GetValueOrDefault(folder) ?? []).Where(n => !AllowedBesideSubfolders(folder, n))
                .Order(StringComparer.Ordinal).ToList();
            if (stray.Count > 0)
                found.Add($"{folder}: files beside subfolders: {string.Join(", ", stray.Take(8))}"
                          + (stray.Count > 8 ? $", … ({stray.Count} files)" : ""));
        }
        return found;
    }

    static bool AllowedBesideSubfolders(string folder, string name) =>
        IndexNames.Contains(name) || name == "LICENSE" || name.StartsWith('.') || IndexSuffixes.Contains(Path.GetExtension(name))
        || (folder == "." && RootOnly.Contains(name));

    static TValue Get<TValue>(Dictionary<string, TValue> map, string key) where TValue : new()
    {
        if (!map.TryGetValue(key, out var value))
            map[key] = value = new TValue();
        return value;
    }
}

static partial class Layers
{
    [GeneratedRegex(@"<(ProjectReference|Compile)\s+Include=""([^""]+)""")]
    private static partial Regex Item();

    [GeneratedRegex("^([1-4])-[a-z]+$")]
    private static partial Regex LayerFolder();

    public static (List<string> Errors, List<string> Warnings) Findings(string root, IEnumerable<string> files)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        foreach (string name in files.Where(f => Path.GetExtension(f) is ".csproj" or ".props" or ".targets"))
        {
            string project = Path.Combine(root, name);
            if (LayerAndSlice(root, project) is not { } own)
                continue;
            bool runner = name.Split('/') is [_, "common", "tests", ..];
            foreach (var (kind, item, target) in References(root, project))
            {
                if (LayerAndSlice(root, target) is not { } other)
                    continue;
                string line = $"{name}: {kind} {item}";
                if (other.Layer > own.Layer)
                    errors.Add($"{line}: layer {own.Layer} references layer {other.Layer}");
                else if (other.Layer == own.Layer && own.Slice is not null && !runner
                         && other.Slice is not null && other.Slice != "common" && other.Slice != own.Slice)
                    warnings.Add($"{line}: slice {own.Slice} references sibling slice {other.Slice}");
            }
        }
        return (errors, warnings);
    }

    /// <summary>The layer number and slice (null at the layer's root), or null outside the layers.</summary>
    static (int Layer, string? Slice)? LayerAndSlice(string root, string path)
    {
        string relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return null;
        string[] parts = relative.Split('/');
        var match = LayerFolder().Match(parts[0]);
        if (!match.Success)
            return null;
        return (match.Groups[1].Value[0] - '0', parts.Length > 2 ? parts[1] : null);
    }

    /// <summary>A build file's project and source references; UseOsNetApi references 3-system's app API (Directory.Build.targets).</summary>
    static IEnumerable<(string Kind, string Item, string Target)> References(string root, string project)
    {
        string text = File.ReadAllText(project);
        if (text.Contains("<UseOsNetApi>true</UseOsNetApi>", StringComparison.Ordinal))
            yield return ("UseOsNetApi", "true", Path.Combine(root, "3-system/common/OsNet.Runtime/OsNet.Runtime.csproj"));
        foreach (Match match in Item().Matches(text))
        {
            foreach (string raw in match.Groups[2].Value.Split(';'))
            {
                string item = raw.Trim();
                if (raw.Contains("$(", StringComparison.Ordinal) || item.Length == 0)
                    continue;
                // A glob names its directory; that is enough to place it.
                string target = item.Replace('\\', '/').Split('*')[0];
                yield return (match.Groups[1].Value, item, Path.Combine(Path.GetDirectoryName(project)!, target));
            }
        }
    }
}

static partial class Packages
{
    const string Manifest = "common/build/prerequisites.targets";
    const string Readme = "README.md";
    const string Workflow = ".github/workflows/ci.yml";

    [GeneratedRegex(@"[\s`,;()\\]+")]
    private static partial Regex Separators();

    public static List<string> Unlisted(string root)
    {
        var items = XDocument.Load(Path.Combine(root, Manifest)).Descendants()
            .Where(e => e.Name.LocalName is "HostTool" or "HostPackage" && (string?)e.Attribute("Role") is "build" or "test")
            .ToList();
        string readme = File.ReadAllText(Path.Combine(root, Readme));
        int start = readme.IndexOf("## Prerequisites", StringComparison.Ordinal);
        int end = start < 0 ? -1 : readme.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        string prerequisites = start < 0 ? "" : end < 0 ? readme[start..] : readme[start..end];
        var found = new List<string>();
        Check(items, "Fedora", Words(prerequisites), $"{Readme} (Prerequisites)", found);
        Check(items, "Ubuntu", Words(File.ReadAllText(Path.Combine(root, Workflow))), Workflow, found);
        return found;
    }

    static HashSet<string> Words(string text) => Separators().Split(text).ToHashSet(StringComparer.Ordinal);

    static void Check(List<XElement> items, string distribution, HashSet<string> words, string where, List<string> found)
    {
        foreach (XElement item in items)
        {
            string package = (string?)item.Attribute(distribution) ?? "";
            if (package.Length > 0 && !words.Contains(package))
                found.Add($"{where}: no {distribution} package {package} ({Manifest}: {item.Attribute("Include")?.Value})");
        }
    }
}

static class Host
{
    /// <summary>Under a tools/ folder, a tests/ folder other than tests/apps/, or common/build.</summary>
    public static bool IsHost(string path)
    {
        if (path.StartsWith("common/build/", StringComparison.Ordinal))
            return true;
        string[] folders = path.Split('/')[..^1];
        for (int i = 0; i < folders.Length; i++)
        {
            if (folders[i] == "tools" || (folders[i] == "tests" && (i + 1 == folders.Length || folders[i + 1] != "apps")))
                return true;
        }
        return false;
    }

    public static List<string> Violations(string root, IEnumerable<string> files)
    {
        var found = new List<string>();
        foreach (string file in files.Where(f => !IsHost(f) && IsProgram(Path.Combine(root, f))))
            found.Add($"{file}: a script or tool program outside tools/, tests/ and common/build");
        foreach (string project in files.Where(f => f.EndsWith(".csproj", StringComparison.Ordinal) && !IsHost(f)))
        {
            string full = Path.Combine(root, project);
            foreach (XElement reference in XDocument.Load(full).Descendants("ProjectReference"))
            {
                string include = (string?)reference.Attribute("Include") ?? "";
                if (include.Contains("$(", StringComparison.Ordinal) || (string?)reference.Attribute("OutputItemType") == "Analyzer")
                    continue;
                string target = Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(full)!, include))).Replace('\\', '/');
                if (IsHost(target))
                    found.Add($"{project}: image project references host project {target}");
            }
        }
        return found;
    }

    /// <summary>A shell or Python script, or a C# file-based program (a .cs file starting with #!).</summary>
    static bool IsProgram(string path)
    {
        string extension = Path.GetExtension(path);
        if (extension is ".sh" or ".py")
            return true;
        if (extension != ".cs" || !File.Exists(path))
            return false;
        using var file = File.OpenRead(path);
        return file.ReadByte() == '#' && file.ReadByte() == '!';
    }
}

static partial class Links
{
    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^\s*```")]
    private static partial Regex Fence();

    [GeneratedRegex("^[a-z][a-z0-9+.-]*:")]
    private static partial Regex Scheme();

    public static List<string> Dangling(string root, IEnumerable<string> files)
    {
        var found = new List<string>();
        foreach (string name in files.Where(f => f.EndsWith(".md", StringComparison.Ordinal)))
        {
            string doc = Path.Combine(root, name);
            if (!File.Exists(doc))
                continue;
            string folder = Path.GetDirectoryName(doc)!;
            bool inFence = false;
            int number = 0;
            foreach (string line in File.ReadLines(doc))
            {
                number++;
                if (Fence().IsMatch(line))
                    inFence = !inFence;
                if (inFence)
                    continue;
                foreach (Match link in Link().Matches(line))
                {
                    string target = link.Groups[1].Value;
                    if (Scheme().IsMatch(target) || target.StartsWith('#'))
                        continue;
                    string path = target.Split('#')[0];
                    string full = Path.Combine(folder, path);
                    if (path.Length > 0 && !File.Exists(full) && !Directory.Exists(full))
                        found.Add($"{name}:{number}: {target}");
                }
            }
        }
        return found;
    }
}

// amd-gen TOOL-DIR CACHE-DIR OUT-DIR (dotnet build -t:AmdDefinitions)
//
// Reads TOOL-DIR/upstream.txt and TOOL-DIR/selection.txt, takes each pinned file from CACHE-DIR or fetches it (its
// SHA-256 checked either way), and writes OUT-DIR/*.g.cs, deleting generated files it no longer writes.

using System;
using System.IO;
using System.Linq;
using OsNet.Tools.AmdGen;

if (args.Length != 3)
{
    Console.Error.WriteLine("usage: amd-gen TOOL-DIR CACHE-DIR OUT-DIR");
    return 2;
}
try
{
    Upstream upstream = Upstream.Parse(File.ReadAllText(Path.Combine(args[0], "upstream.txt")));
    Selection selection = Selection.Parse(File.ReadAllText(Path.Combine(args[0], "selection.txt")));
    var files = Generator.Generate(upstream, selection, Sources.Cached(args[1]));
    Directory.CreateDirectory(args[2]);
    foreach (string stale in Directory.GetFiles(args[2], "*.g.cs").Where(f => !files.ContainsKey(Path.GetFileName(f))))
        File.Delete(stale);
    foreach ((string name, string text) in files)
    {
        string path = Path.Combine(args[2], name);
        if (!File.Exists(path) || File.ReadAllText(path) != text)
            File.WriteAllText(path, text);
        Console.WriteLine($"amd-gen: {path}: {text.Count(c => c == '\n')} lines");
    }
    return 0;
}
catch (Exception e) when (e is FormatException or InvalidDataException or System.Net.Http.HttpRequestException)
{
    Console.Error.WriteLine($"amd-gen: {e.Message}");
    return 1;
}

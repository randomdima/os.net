using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;

/// <summary>
/// One driver's entry of linux-firmware's WHENCE, reduced to the files an image carries: the entry's own lines (its
/// title and licence) and the <c>File:</c> and <c>Link:</c> lines that name one of Files, after the Header lines. Fails
/// when a file is not in the entry, since the entry's licence covers only what it lists. Output is rewritten only when it
/// changes.
/// </summary>
public class OsNetWhenceExcerpt : Microsoft.Build.Utilities.Task
{
    [Required] public string Whence { get; set; }

    /// <summary>The entry's <c>Driver:</c> name (<c>amdgpu</c>).</summary>
    [Required] public string Driver { get; set; }

    /// <summary>Paths as WHENCE writes them (<c>amdgpu/gc_11_0_1_pfp.bin</c>).</summary>
    [Required] public ITaskItem[] Files { get; set; }

    public string[] Header { get; set; }

    [Required] public string Output { get; set; }

    public override bool Execute()
    {
        var wanted = new HashSet<string>(Files.Select(f => f.ItemSpec), StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>(Header ?? Array.Empty<string>());
        bool inEntry = false;
        foreach (string line in File.ReadAllLines(Whence))
        {
            if (!inEntry)
            {
                string[] words = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                inEntry = words.Length >= 2 && words[0] == "Driver:" && words[1] == Driver;
                if (inEntry)
                    lines.Add(line);
                continue;
            }
            if (line.StartsWith("----", StringComparison.Ordinal))
                break;
            string named = Named(line);
            if (named == null)
            {
                if (line.Length > 0 || lines[lines.Count - 1].Length > 0)
                    lines.Add(line);
            }
            else if (wanted.Contains(named))
            {
                lines.Add(line);
                if (!line.StartsWith("Link:", StringComparison.Ordinal))
                    found.Add(named);
            }
        }
        if (!inEntry)
        {
            Log.LogError($"{Whence}: no 'Driver: {Driver}' entry");
            return false;
        }
        string[] missing = wanted.Where(w => !found.Contains(w)).OrderBy(w => w, StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
        {
            Log.LogError($"{Whence}: the {Driver} entry does not list {string.Join(", ", missing)}");
            return false;
        }
        while (lines[lines.Count - 1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        string text = string.Join("\n", lines) + "\n";
        if (!File.Exists(Output) || File.ReadAllText(Output) != text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Output)));
            File.WriteAllText(Output, text);
        }
        return true;
    }

    /// <summary>The path a <c>File:</c>/<c>RawFile:</c> line names, or a <c>Link: LINK -> TARGET</c> line's link; null for any other line.</summary>
    private static string Named(string line)
    {
        foreach (string key in new[] { "File:", "RawFile:", "Link:" })
        {
            if (line.StartsWith(key, StringComparison.Ordinal))
            {
                string rest = line.Substring(key.Length).Trim();
                int arrow = rest.IndexOf(" -> ", StringComparison.Ordinal);
                return (arrow >= 0 ? rest.Substring(0, arrow) : rest).Trim('"');
            }
        }
        return null;
    }
}

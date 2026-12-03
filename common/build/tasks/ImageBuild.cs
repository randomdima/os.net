using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>
/// Stamps each boot entry of a staged Limine configuration with its build ID, <c>image.build=ID</c> at the front of its
/// command line (Remote-Diagnostics-Plan.md A8): 16 hexadecimal digits of a SHA-256 over the sums of the nucleus and every
/// uncompressed module the entry names, the data disk's manifest (DiskManifest, the files a compressed disk module or a
/// machine's <c>/disk</c> holds for this build), and the entry's command line. A reload image copies its entry, stamp
/// included, so the stick's own image and a reload image of the same entry, files and data disk name the same build.
/// </summary>
/// <remarks>
/// A content hash, not the commit: agents build and reload uncommitted trees, and two builds of one commit with different
/// changes must not compare equal. The commit rides beside it as <c>image.source=</c>, outside the hash, so that a running
/// image names where it came from. The stamps go first so that the entry's words keep their order after them.
/// </remarks>
public class OsNetImageBuild : Microsoft.Build.Utilities.Task
{
    public const string Word = "image.build=";

    public const string SourceWord = "image.source=";

    [Required] public string Conf { get; set; }

    [Required] public string StageDir { get; set; }

    public string DiskManifest { get; set; }

    /// <summary>The commit the image is built from, with <c>+dirty</c> for uncommitted changes; none when empty.</summary>
    public string Source { get; set; }

    private readonly Dictionary<string, string> _sums = new Dictionary<string, string>(StringComparer.Ordinal);

    public override bool Execute()
    {
        string disk = string.IsNullOrEmpty(DiskManifest) ? "" : File.ReadAllText(DiskManifest);
        List<string> lines = File.ReadAllLines(Conf).ToList();
        for (int start = 0; start < lines.Count; start++)
        {
            if (!lines[start].StartsWith("/", StringComparison.Ordinal))
                continue;
            int end = start + 1;
            while (end < lines.Count && !lines[end].StartsWith("/", StringComparison.Ordinal))
                end++;
            var files = new List<string>();
            int commandLine = -1;
            for (int i = start + 1; i < end; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("cmdline:", StringComparison.Ordinal))
                    commandLine = i;
                else if (line.StartsWith("path:", StringComparison.Ordinal) || line.StartsWith("module_path:", StringComparison.Ordinal))
                {
                    string path = line.Substring(line.IndexOf(':') + 1).Trim();
                    if (path.StartsWith("boot():/", StringComparison.Ordinal))
                        files.Add(path.Substring("boot():/".Length));
                }
            }
            if (commandLine < 0)
            {
                Log.LogError($"{Conf}: entry {lines[start]} has no cmdline line");
                return false;
            }
            string indent = lines[commandLine].Substring(0, lines[commandLine].IndexOf("cmdline:", StringComparison.Ordinal));
            string words = string.Join(" ", lines[commandLine].Trim().Substring("cmdline:".Length)
                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !w.StartsWith(Word, StringComparison.Ordinal) && !w.StartsWith(SourceWord, StringComparison.Ordinal)));
            var text = new StringBuilder();
            foreach (string file in files.OrderBy(f => f, StringComparer.Ordinal))
                text.Append(Sum(file)).Append("  ").Append(file).Append('\n');
            text.Append("disk:\n").Append(disk).Append("cmdline: ").Append(words).Append('\n');
            string id;
            using (SHA256 sha = SHA256.Create())
                id = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Substring(0, 16);
            string source = string.IsNullOrWhiteSpace(Source) ? "" : SourceWord + Source.Trim() + " ";
            lines[commandLine] = (indent + "cmdline: " + Word + id + " " + source + words).TrimEnd();
            start = end - 1;
        }
        File.WriteAllLines(Conf, lines);
        return true;
    }

    private string Sum(string relative)
    {
        if (!_sums.TryGetValue(relative, out string sum))
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(Path.Combine(StageDir, relative)))
                sum = Hex(sha.ComputeHash(stream));
            _sums[relative] = sum;
        }
        return sum;
    }

    private static string Hex(byte[] bytes)
    {
        var text = new StringBuilder(bytes.Length * 2);
        foreach (byte b in bytes)
            text.Append(b.ToString("x2"));
        return text.ToString();
    }
}

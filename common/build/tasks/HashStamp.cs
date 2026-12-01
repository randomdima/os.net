using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Build.Framework;

/// <summary>
/// A SHA-256 stamp of Files (`HASH  PATH` lines, sorted by path, as sha256sum prints them): written, or with Check
/// compared, failing with the files whose hash changed and Hint.
/// </summary>
public class OsNetHashStamp : Microsoft.Build.Utilities.Task
{
    [Required] public ITaskItem[] Files { get; set; }

    [Required] public string Stamp { get; set; }

    public bool Check { get; set; }

    public string Hint { get; set; }

    public override bool Execute()
    {
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using (SHA256 sha = SHA256.Create())
        {
            foreach (ITaskItem file in Files)
                lines[file.ItemSpec.Replace('\\', '/')] = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(file.ItemSpec))).Replace("-", "").ToLowerInvariant();
        }
        string text = string.Concat(lines.Select(l => l.Value + "  " + l.Key + "\n"));
        if (!Check)
        {
            File.WriteAllText(Stamp, text);
            return true;
        }
        var recorded = new Dictionary<string, string>();
        if (File.Exists(Stamp))
        {
            foreach (string line in File.ReadAllLines(Stamp))
                recorded[line.Substring(66)] = line.Substring(0, 64);
        }
        List<string> changed = lines.Where(l => !recorded.TryGetValue(l.Key, out string hash) || hash != l.Value).Select(l => l.Key)
            .Concat(recorded.Keys.Where(k => !lines.ContainsKey(k))).ToList();
        if (changed.Count > 0)
            Log.LogError("stale: " + string.Join(", ", changed) + (string.IsNullOrEmpty(Hint) ? "" : "; " + Hint));
        return changed.Count == 0;
    }
}

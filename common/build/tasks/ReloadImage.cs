using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>
/// A reload image (Remote-Diagnostics-Plan.md A4) from a staged ISO: the files of its default boot entry at their ISO paths,
/// a limine.conf with that entry alone, and SHA256SUMS over every file it names and the configuration. Compressed modules
/// ('$', the data disk) are left out: a reload hands the running data disk over in place. With DiskDir, the data disk's
/// files and their SHA256SUMS go to disk/, outside the image's own SHA256SUMS: osnet-remote makes a machine's /disk match
/// them before it reloads, since the image's reflection metadata describes exactly those apps (Remote-Diagnostics-Plan.md A8).
/// </summary>
public class OsNetReloadImage : Microsoft.Build.Utilities.Task
{
    [Required] public string StageDir { get; set; }

    [Required] public string Output { get; set; }

    /// <summary>The data disk's files with their SHA256SUMS (the build's data-disk folder); optional.</summary>
    public string DiskDir { get; set; }

    public override bool Execute()
    {
        string[] lines = File.ReadAllLines(Path.Combine(StageDir, "boot", "limine", "limine.conf"));
        int wanted = 1;
        foreach (string line in lines.TakeWhile(l => !l.StartsWith("/", StringComparison.Ordinal)))
        {
            if (line.StartsWith("default_entry:", StringComparison.Ordinal))
                wanted = int.Parse(line.Substring("default_entry:".Length).Trim());
        }
        var entry = new List<string>();
        int index = 0;
        foreach (string line in lines)
        {
            if (line.StartsWith("/", StringComparison.Ordinal))
                index++;
            if (index == wanted && !line.Trim().StartsWith("module_path: $", StringComparison.Ordinal))
                entry.Add(line);
        }
        if (entry.Count == 0)
        {
            Log.LogError($"{StageDir}: no boot entry {wanted}");
            return false;
        }

        if (Directory.Exists(Output))
            Directory.Delete(Output, recursive: true);
        Directory.CreateDirectory(Output);
        var conf = new StringBuilder("timeout: 0\n\n");
        foreach (string line in entry)
            conf.Append(line).Append('\n');
        File.WriteAllText(Path.Combine(Output, "limine.conf"), conf.ToString());

        var named = new List<string> { "limine.conf" };
        foreach (string line in entry)
        {
            string trimmed = line.Trim();
            int colon = trimmed.IndexOf(':');
            if (colon < 0)
                continue;
            string key = trimmed.Substring(0, colon);
            if (key != "path" && key != "module_path")
                continue;
            string relative = trimmed.Substring(colon + 1).Trim().Substring("boot():/".Length);
            string target = Path.Combine(Output, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(Path.Combine(StageDir, relative), target);
            named.Add(relative);
        }
        var sums = new StringBuilder();
        using (SHA256 sha = SHA256.Create())
        {
            foreach (string relative in named)
            {
                using (FileStream stream = File.OpenRead(Path.Combine(Output, relative)))
                    sums.Append(Hex(sha.ComputeHash(stream))).Append("  ").Append(relative).Append('\n');
            }
        }
        File.WriteAllText(Path.Combine(Output, "SHA256SUMS"), sums.ToString());
        if (!string.IsNullOrEmpty(DiskDir))
        {
            string root = Path.GetFullPath(DiskDir).TrimEnd('/') + "/";
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(Output, "disk", file.Substring(root.Length));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file, target);
            }
        }
        return true;
    }

    private static string Hex(byte[] bytes)
    {
        var text = new StringBuilder(bytes.Length * 2);
        foreach (byte b in bytes)
            text.Append(b.ToString("x2"));
        return text.ToString();
    }
}

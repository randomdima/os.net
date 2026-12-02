using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Build.Framework;

/// <summary>
/// Adds a Limine module line for each file the boot image's ramdisk carries, staged under StageDir, to each entry, and
/// one for each gzip-compressed disk image in StageDir/disks, which Limine decompresses ('$') and the nucleus serves as a
/// RAM disk (OsNetCap_RamDisk).
/// </summary>
/// <remarks>
/// Limine runs out of memory-map entries ("PANIC: Memory map exhausted") with 14 modules more than the device
/// images have (2026-12-02): data that comes as many files travels as one archive (the GPU's firmware, a .tar).
/// </remarks>
public class OsNetLimineModules : Microsoft.Build.Utilities.Task
{
    [Required] public string Conf { get; set; }

    [Required] public string StageDir { get; set; }

    public override bool Execute()
    {
        var lines = new List<string>();
        foreach (var (dir, pattern) in new[] { ("system", "*.dll"), ("system", "*.metadata"), ("system", "*.psf"),
                                               ("system", "*.kbd"), ("system", "*.pipelines"), ("system", "*.jitcache"), ("system", "*.tar"), ("apps", "*.dll") })
        {
            string[] files = Directory.GetFiles(Path.Combine(StageDir, dir), pattern);
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
                lines.Add("    module_path: boot():/" + dir + "/" + Path.GetFileName(file));
        }
        string disks = Path.Combine(StageDir, "disks");
        if (Directory.Exists(disks))
        {
            string[] images = Directory.GetFiles(disks, "*.img");
            Array.Sort(images, StringComparer.Ordinal);
            foreach (string image in images)
                lines.Add("    module_path: $boot():/disks/" + Path.GetFileName(image));
        }
        // Into every entry of a menu: an entry's module lines are its own.
        var conf = new List<string>();
        bool inEntry = false;
        foreach (string line in File.ReadAllLines(Conf))
        {
            if (line.StartsWith("/", StringComparison.Ordinal))
            {
                if (inEntry)
                    AddEntryModules(conf, lines);
                inEntry = true;
            }
            conf.Add(line);
        }
        if (inEntry)
            AddEntryModules(conf, lines);
        File.WriteAllLines(Conf, conf);
        return true;
    }

    /// <summary>After the entry's last option line, before the blank lines that separate it from the next.</summary>
    private static void AddEntryModules(List<string> conf, List<string> modules)
    {
        int end = conf.Count;
        while (end > 0 && conf[end - 1].Trim().Length == 0)
            end--;
        conf.InsertRange(end, modules);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Build.Framework;

/// <summary>Appends a Limine module line for each file the boot image's ramdisk carries, staged under StageDir.</summary>
public class OsNetLimineModules : Microsoft.Build.Utilities.Task
{
    [Required] public string Conf { get; set; }

    [Required] public string StageDir { get; set; }

    public override bool Execute()
    {
        var lines = new List<string>();
        foreach (var (dir, pattern) in new[] { ("system", "*.dll"), ("system", "*.metadata"), ("system", "*.psf"),
                                               ("system", "*.kbd"), ("system", "*.jitcache"), ("apps", "*.dll") })
        {
            string[] files = Directory.GetFiles(Path.Combine(StageDir, dir), pattern);
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
                lines.Add("    module_path: boot():/" + dir + "/" + Path.GetFileName(file));
        }
        File.AppendAllLines(Conf, lines);
        return true;
    }
}

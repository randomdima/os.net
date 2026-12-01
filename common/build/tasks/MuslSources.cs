using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

/// <summary>
/// musl's sources of the given src/ folders for x86_64, as musl's own Makefile picks them: each generic NAME.c, unless
/// the folder's x86_64/ has NAME.c, NAME.s or NAME.S (the last of these that exists).
/// </summary>
public class OsNetMuslSources : Microsoft.Build.Utilities.Task
{
    [Required] public string MuslDir { get; set; }

    [Required] public string[] Folders { get; set; }

    [Output] public ITaskItem[] Sources { get; set; }

    public override bool Execute()
    {
        var sources = new List<ITaskItem>();
        foreach (string folder in Folders)
        {
            string generic = Path.Combine(MuslDir, "src", folder);
            string[] files = Directory.GetFiles(generic, "*.c");
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
            {
                string name = Path.GetFileNameWithoutExtension(file);
                string chosen = new[] { ".c", ".s", ".S" }.Select(e => Path.Combine(generic, "x86_64", name + e)).LastOrDefault(File.Exists) ?? file;
                sources.Add(new TaskItem(chosen));
            }
        }
        Sources = sources.ToArray();
        return true;
    }
}

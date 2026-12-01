using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

/// <summary>
/// The .cpp files of upstream's source lists, read from a CMakeLists.txt (`set(NAME a.cpp b.cpp ...)`, the first such
/// set of each name), each prefixed with Prefix, in the order listed.
/// </summary>
public class OsNetCMakeSources : Microsoft.Build.Utilities.Task
{
    [Required] public string File { get; set; }

    [Required] public string[] Names { get; set; }

    [Required] public string Prefix { get; set; }

    [Output] public ITaskItem[] Sources { get; set; }

    public override bool Execute()
    {
        string text = System.IO.File.ReadAllText(File);
        var sources = new List<ITaskItem>();
        foreach (string name in Names)
        {
            Match set = Regex.Match(text, @"set\s*\(\s*" + Regex.Escape(name) + @"\s([^)]*)\)");
            if (!set.Success)
            {
                Log.LogError($"{File}: no set({name} ...)");
                continue;
            }
            foreach (string token in Regex.Split(set.Groups[1].Value, @"\s+"))
            {
                if (token.EndsWith(".cpp", StringComparison.Ordinal))
                    sources.Add(new TaskItem(Path.Combine(Prefix, token)));
            }
        }
        Sources = sources.ToArray();
        return !Log.HasLoggedErrors;
    }
}

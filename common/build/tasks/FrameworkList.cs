using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;

/// <summary>
/// The app world's framework (2-runtime/layer.targets, FrameworkList): the private libraries first, then every assembly
/// of the pack's lib folder under SmallBytes, the Microsoft.Extensions ones and the named ones, ordinally sorted. The list
/// file is rewritten only when it changes.
/// </summary>
public class OsNetFrameworkList : Microsoft.Build.Utilities.Task
{
    [Required] public string PackDir { get; set; }

    [Required] public string[] PrivateNames { get; set; }

    [Required] public string[] Names { get; set; }

    [Required] public long SmallBytes { get; set; }

    [Required] public string Output { get; set; }

    public override bool Execute()
    {
        string lib = Path.Combine(PackDir, "lib", "net11.0");
        var chosen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string file in Directory.GetFiles(lib, "*.dll"))
        {
            if (new FileInfo(file).Length <= SmallBytes || Path.GetFileName(file).StartsWith("Microsoft.Extensions.", StringComparison.Ordinal))
                chosen.Add(file);
        }
        foreach (string name in Names)
            chosen.Add(Path.Combine(lib, name + ".dll"));
        IEnumerable<string> lines = PrivateNames.Select(n => Path.Combine(PackDir, "native", n + ".dll")).Concat(chosen);
        string content = string.Join("\n", lines) + "\n";
        if (!File.Exists(Output) || File.ReadAllText(Output) != content)
            File.WriteAllText(Output, content);
        return true;
    }
}

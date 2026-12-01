using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;

/// <summary>
/// Fails naming every tool of Tools (common/build/prerequisites.targets) that is not on PATH, or, for one with Files, in
/// none of them and not given by its Env variable; each with its packages.
/// </summary>
public class OsNetFindTools : Microsoft.Build.Utilities.Task
{
    [Required] public ITaskItem[] Tools { get; set; }

    public override bool Execute()
    {
        string[] path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(new[] { ':' }, StringSplitOptions.RemoveEmptyEntries);
        var missing = new List<string>();
        foreach (ITaskItem tool in Tools)
        {
            string files = tool.GetMetadata("Files"), env = tool.GetMetadata("Env");
            bool found = files.Length > 0
                ? (env.Length > 0 && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(env))) || files.Split('|').Any(File.Exists)
                : path.Any(directory => File.Exists(Path.Combine(directory, tool.ItemSpec)));
            if (!found)
                missing.Add($"{tool.ItemSpec} (Fedora: {tool.GetMetadata("Fedora")}, Ubuntu: {tool.GetMetadata("Ubuntu")})");
        }
        if (missing.Count > 0)
            Log.LogError("missing on this machine: " + string.Join("; ", missing) + ". README.md, Prerequisites; common/build/prerequisites.targets.");
        return missing.Count == 0;
    }
}

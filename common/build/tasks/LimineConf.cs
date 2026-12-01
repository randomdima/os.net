using System;
using System.IO;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>
/// A Limine configuration from the template with a command line after its path line; rewritten only when it changes,
/// so the images that take it are not rebuilt needlessly.
/// </summary>
public class OsNetLimineConf : Microsoft.Build.Utilities.Task
{
    [Required] public string Template { get; set; }

    public string CommandLine { get; set; }

    [Required] public string Output { get; set; }

    public override bool Execute()
    {
        var text = new StringBuilder();
        foreach (string line in File.ReadAllLines(Template))
        {
            text.Append(line).Append('\n');
            if (line.TrimStart().StartsWith("path:", StringComparison.Ordinal))
                text.Append("    cmdline: ").Append(CommandLine ?? "").Append('\n');
        }
        string content = text.ToString();
        if (!File.Exists(Output) || File.ReadAllText(Output) != content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Output));
            File.WriteAllText(Output, content);
        }
        return true;
    }
}

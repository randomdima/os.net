using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>
/// A Limine configuration from the template with a command line after its path line; rewritten only when it changes,
/// so the images that take it are not rebuilt needlessly. With <see cref="Entries"/>, a menu instead: the template's
/// entry once per item, titled by its identity, with its CommandLine metadata, and the menu's Timeout and DefaultEntry.
/// </summary>
public class OsNetLimineConf : Microsoft.Build.Utilities.Task
{
    [Required] public string Template { get; set; }

    public string CommandLine { get; set; }

    public ITaskItem[] Entries { get; set; }

    /// <summary>Seconds the menu waits before booting DefaultEntry (with Entries).</summary>
    public string Timeout { get; set; }

    /// <summary>The entry booted when the menu times out, from 1 (with Entries).</summary>
    public string DefaultEntry { get; set; }

    [Required] public string Output { get; set; }

    public override bool Execute()
    {
        string[] lines = File.ReadAllLines(Template);
        int firstEntry = Array.FindIndex(lines, line => line.StartsWith("/", StringComparison.Ordinal));
        if (firstEntry < 0)
        {
            Log.LogError($"{Template}: no entry (a line starting with '/')");
            return false;
        }
        var text = new StringBuilder();
        if (Entries == null || Entries.Length == 0)
            AppendEntry(text, lines, 0, CommandLine);
        else
        {
            foreach (string line in lines.Take(firstEntry).Where(l => !l.StartsWith("timeout:", StringComparison.Ordinal)))
                text.Append(line).Append('\n');
            text.Append("timeout: ").Append(Timeout ?? "5").Append('\n');
            text.Append("default_entry: ").Append(DefaultEntry ?? "1").Append('\n');
            foreach (ITaskItem entry in Entries)
            {
                text.Append('\n').Append('/').Append(entry.ItemSpec).Append('\n');
                AppendEntry(text, lines, firstEntry + 1, entry.GetMetadata("CommandLine"));
            }
        }
        string content = text.ToString();
        if (!File.Exists(Output) || File.ReadAllText(Output) != content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Output));
            File.WriteAllText(Output, content);
        }
        return true;
    }

    private static void AppendEntry(StringBuilder text, IEnumerable<string> lines, int from, string commandLine)
    {
        foreach (string line in lines.Skip(from))
        {
            text.Append(line).Append('\n');
            if (line.TrimStart().StartsWith("path:", StringComparison.Ordinal))
                text.Append("    cmdline: ").Append(commandLine ?? "").Append('\n');
        }
    }
}

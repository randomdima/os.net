using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>
/// SHA256SUMS in sha256sum's format over every file under Directory but Output itself, by relative path in ordinal order:
/// the data disk's own manifest (Remote-Diagnostics-Plan.md A8), which <c>osnet-remote</c> compares with a machine's
/// <c>/disk/SHA256SUMS</c> to send only the files that differ. Rewritten only when its content changes.
/// </summary>
public class OsNetSums : Microsoft.Build.Utilities.Task
{
    [Required] public string Directory { get; set; }

    [Required] public string Output { get; set; }

    public override bool Execute()
    {
        string root = Path.GetFullPath(Directory).TrimEnd('/') + "/";
        string output = Path.GetFullPath(Output);
        var text = new StringBuilder();
        using (SHA256 sha = SHA256.Create())
        {
            foreach (string file in System.IO.Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetFullPath(file) != output)
                .OrderBy(file => file, StringComparer.Ordinal))
            {
                using (FileStream stream = File.OpenRead(file))
                    text.Append(Hex(sha.ComputeHash(stream))).Append("  ").Append(file.Substring(root.Length)).Append('\n');
            }
        }
        if (!File.Exists(output) || File.ReadAllText(output) != text.ToString())
            File.WriteAllText(output, text.ToString());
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

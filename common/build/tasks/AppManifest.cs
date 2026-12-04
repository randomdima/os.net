using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>
/// The apps' manifests for the desktop's home screen (Desktop-Plan.md §4.1): <c>{name}.app.json</c> in Directory for each of
/// Apps (the app's name), from its metadata Title (required), Icon (an SVG or PNG file, inlined as a data: URL), View, Web
/// and Multiple (true or not). A file is rewritten only when its content changes; Written lists them all.
/// </summary>
public class OsNetAppManifest : Microsoft.Build.Utilities.Task
{
    [Required] public ITaskItem[] Apps { get; set; }

    [Required] public string Directory { get; set; }

    [Output] public ITaskItem[] Written { get; set; }

    public override bool Execute()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var written = new List<ITaskItem>();
        foreach (ITaskItem app in Apps)
        {
            string title = app.GetMetadata("Title");
            if (string.IsNullOrWhiteSpace(title))
            {
                Log.LogError($"app manifest of {app.ItemSpec}: no Title");
                continue;
            }
            var json = new StringBuilder("{ \"title\": ").Append(Quote(title));
            string icon = app.GetMetadata("Icon");
            if (!string.IsNullOrEmpty(icon))
            {
                if (!File.Exists(icon))
                {
                    Log.LogError($"app manifest of {app.ItemSpec}: its icon {icon} does not exist");
                    continue;
                }
                string type = Path.GetExtension(icon).ToLowerInvariant() switch
                {
                    ".svg" => "image/svg+xml",
                    ".png" => "image/png",
                    _ => null,
                };
                if (type == null)
                {
                    Log.LogError($"app manifest of {app.ItemSpec}: its icon {icon} is neither SVG nor PNG");
                    continue;
                }
                json.Append(", \"icon\": ").Append(Quote($"data:{type};base64,{Convert.ToBase64String(File.ReadAllBytes(icon))}"));
            }
            foreach (string flag in new[] { "View", "Web", "Multiple" })
                json.Append(", \"").Append(flag.ToLowerInvariant()).Append("\": ").Append(IsTrue(app.GetMetadata(flag)) ? "true" : "false");
            json.Append(" }\n");
            string path = Path.Combine(Directory, app.ItemSpec + ".app.json");
            if (!File.Exists(path) || File.ReadAllText(path) != json.ToString())
                File.WriteAllText(path, json.ToString());
            written.Add(new Microsoft.Build.Utilities.TaskItem(path));
        }
        Written = written.ToArray();
        return !Log.HasLoggedErrors;
    }

    private static bool IsTrue(string value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static string Quote(string text)
    {
        var quoted = new StringBuilder("\"");
        foreach (char c in text)
        {
            if (c == '"' || c == '\\')
                quoted.Append('\\').Append(c);
            else if (c < ' ')
                quoted.Append("\\u").Append(((int)c).ToString("x4"));
            else
                quoted.Append(c);
        }
        return quoted.Append('"').ToString();
    }
}

using System.IO;
using System.IO.Compression;
using Microsoft.Build.Framework;

/// <summary>Source compressed with gzip into Destination, whose directory is created: Limine decompresses a module whose path starts with '$'.</summary>
public class OsNetGzip : Microsoft.Build.Utilities.Task
{
    [Required] public string Source { get; set; }

    [Required] public string Destination { get; set; }

    public override bool Execute()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Destination)));
        using (FileStream input = File.OpenRead(Source))
        using (FileStream output = File.Create(Destination))
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
            input.CopyTo(gzip);
        return true;
    }
}

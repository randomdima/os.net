using System.IO;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>A file of Bytes bytes: Text repeated.</summary>
public class OsNetRepeatedText : Microsoft.Build.Utilities.Task
{
    [Required] public string Text { get; set; }

    [Required] public int Bytes { get; set; }

    [Required] public string File { get; set; }

    public override bool Execute()
    {
        byte[] unit = Encoding.ASCII.GetBytes(Text);
        var data = new byte[Bytes];
        for (int i = 0; i < data.Length; i++)
            data[i] = unit[i % unit.Length];
        System.IO.File.WriteAllBytes(File, data);
        return true;
    }
}

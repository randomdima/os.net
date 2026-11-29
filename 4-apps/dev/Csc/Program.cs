using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using OsNet.Apps.CSharp;

// Usage: csc SOURCE.cs [NAME]. Compiles SOURCE.cs (a console program) against the framework in /system and
// writes /disk/apps/NAME.dll (NAME defaults to the source's file name), which `run NAME` then runs.
if (args.Length is < 1 or > 2)
{
    Console.WriteLine("usage: csc SOURCE.cs [NAME]");
    return 2;
}
string name = args.Length > 1 ? args[1] : Path.GetFileNameWithoutExtension(args[0]);
var watch = Stopwatch.StartNew();
int references = CSharpCompiler.References.Count;
long loadMilliseconds = watch.ElapsedMilliseconds;

using var image = new MemoryStream();
EmitResult result = CSharpCompiler.Compile(name, File.ReadAllText(args[0]), args[0], image);
foreach (Diagnostic diagnostic in result.Diagnostics)
{
    if (diagnostic.Severity >= DiagnosticSeverity.Warning)
        Console.WriteLine(CSharpCompiler.Describe(diagnostic));
}
if (!result.Success)
{
    Console.WriteLine($"csc: {args[0]}: compilation failed");
    return 1;
}

Directory.CreateDirectory("/disk/apps");
string output = $"/disk/apps/{name}.dll";
File.WriteAllBytes(output, image.ToArray());
Console.WriteLine($"csc: {output}, {image.Length:N0} bytes, in {watch.ElapsedMilliseconds:N0} ms ({references} references read in {loadMilliseconds:N0} ms)");
return 0;

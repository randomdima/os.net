using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

// Usage: csc SOURCE.cs [NAME]. Compiles SOURCE.cs (a console program) against the framework in /system and
// writes /disk/apps/NAME.dll (NAME defaults to the source's file name), which `run NAME` then runs.
if (args.Length is < 1 or > 2)
{
    Console.WriteLine("usage: csc SOURCE.cs [NAME]");
    return 2;
}
string name = args.Length > 1 ? args[1] : Path.GetFileNameWithoutExtension(args[0]);
var watch = Stopwatch.StartNew();

SyntaxTree tree = CSharpSyntaxTree.ParseText(File.ReadAllText(args[0]), new CSharpParseOptions(LanguageVersion.Preview), args[0]);
var references = new List<MetadataReference>();
foreach (string file in Directory.GetFiles("/system", "*.dll"))
{
    if (!Path.GetFileName(file).StartsWith("System.Private.", StringComparison.Ordinal) || file.EndsWith("System.Private.CoreLib.dll", StringComparison.Ordinal))
        references.Add(MetadataReference.CreateFromImage(File.ReadAllBytes(file)));
}
long loadMilliseconds = watch.ElapsedMilliseconds;

var compilation = CSharpCompilation.Create(name, [tree], references,
    new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release));
using var image = new MemoryStream();
EmitResult result = compilation.Emit(image);
foreach (Diagnostic diagnostic in result.Diagnostics)
{
    if (diagnostic.Severity >= DiagnosticSeverity.Warning)
        Console.WriteLine(Describe(diagnostic));
}
if (!result.Success)
{
    Console.WriteLine($"csc: {args[0]}: compilation failed");
    return 1;
}

Directory.CreateDirectory("/disk/apps");
string output = $"/disk/apps/{name}.dll";
File.WriteAllBytes(output, image.ToArray());
Console.WriteLine($"csc: {output}, {image.Length:N0} bytes, in {watch.ElapsedMilliseconds:N0} ms ({references.Count} references read in {loadMilliseconds:N0} ms)");
return 0;

// The message needs Roslyn's resources (and reflection over its types); the code and position always print.
static string Describe(Diagnostic diagnostic)
{
    FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
    string where = $"{span.Path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1})";
    string message;
    try
    {
        message = diagnostic.GetMessage();
    }
    catch (Exception e)
    {
        message = $"(message unavailable: {e.GetType().Name})";
    }
    return $"{where}: {diagnostic.Severity.ToString().ToLowerInvariant()} {diagnostic.Id}: {message}";
}

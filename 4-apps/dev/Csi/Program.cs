using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Apps.CSharp;
using OsNet.Runtime;

// Interactive C#. Each line is a program of its own: an expression is printed, statements run. Lines are compiled
// here, by Roslyn, and run from memory as assemblies submission1, submission2, ... in csi's own load context, which
// unloads with it. Exit code 1 if a line failed to compile or run.
const string Usings = "using System;\nusing System.Collections.Generic;\nusing System.IO;\nusing System.Linq;\n#line 1\n";
Console.WriteLine("C# on os.net: enter an expression or statements; 'exit' leaves.");
IAppManager apps = App.Services.GetRequiredService<IAppManager>();
int submissions = 0;
int failures = 0;
while (true)
{
    Console.Write("csi> ");
    string line = Console.ReadLine()?.Trim();
    if (line == null || line == "exit")
    {
        if (failures != 0)
            Console.WriteLine($"csi: {failures} of {submissions} lines failed");
        return failures == 0 ? 0 : 1;
    }
    if (line.Length == 0)
        continue;

    var watch = Stopwatch.StartNew();
    string name = $"submission{++submissions}";
    // As an expression to print first; a void call or a statement fails that and compiles as statements.
    byte[] image = TryCompile(name, $"Console.WriteLine({line});", report: false)
        ?? TryCompile(name, line.EndsWith(';') || line.EndsWith('}') ? line : line + ";", report: true);
    if (image == null)
    {
        failures++;
        continue;
    }
    long compileMilliseconds = watch.ElapsedMilliseconds;
    int exitCode = apps.RunImage(image);
    if (exitCode != 0)
    {
        Console.WriteLine($"(exit code {exitCode})");
        failures++;
    }
    if (compileMilliseconds > 1000)
        Console.WriteLine($"(compiled in {compileMilliseconds:N0} ms)");
}

static byte[] TryCompile(string name, string body, bool report)
{
    using var image = new MemoryStream();
    EmitResult result = CSharpCompiler.Compile(name, Usings + body, "input", image);
    if (result.Success)
        return image.ToArray();
    if (report)
    {
        foreach (Diagnostic diagnostic in result.Diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
                Console.WriteLine(CSharpCompiler.Describe(diagnostic));
        }
    }
    return null;
}

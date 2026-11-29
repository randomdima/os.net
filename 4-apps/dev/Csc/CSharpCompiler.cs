using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace OsNet.Apps.CSharp;

/// <summary>Roslyn set up for os.net: console programs compiled against the framework assemblies in /system.</summary>
internal static class CSharpCompiler
{
    private static List<MetadataReference> s_references;

    /// <summary>The framework in /system (not NativeAOT's private implementation assemblies), read once.</summary>
    public static IReadOnlyList<MetadataReference> References => s_references ??= LoadReferences();

    private static List<MetadataReference> LoadReferences()
    {
        var references = new List<MetadataReference>();
        foreach (string file in Directory.GetFiles("/system", "*.dll"))
        {
            string name = Path.GetFileName(file);
            if (!name.StartsWith("System.Private.", StringComparison.Ordinal) || name == "System.Private.CoreLib.dll")
                references.Add(MetadataReference.CreateFromImage(File.ReadAllBytes(file)));
        }
        return references;
    }

    /// <summary>Compiles <paramref name="source"/> as the console program <paramref name="name"/> into <paramref name="image"/>.</summary>
    public static EmitResult Compile(string name, string source, string path, Stream image)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), path);
        var compilation = CSharpCompilation.Create(name, [tree], References,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release));
        return compilation.Emit(image);
    }

    /// <summary>
    /// "path(line,column): severity ID: message". The message needs Roslyn's resources; if they fail, the code
    /// and position still print.
    /// </summary>
    public static string Describe(Diagnostic diagnostic)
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
}

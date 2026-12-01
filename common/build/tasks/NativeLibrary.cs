using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Build.Framework;

/// <summary>
/// A static library of native objects (Build-Plan.md M9): each source compiled by its compiler's command line, in
/// parallel, then archived with llvm-ar.
/// </summary>
/// <remarks>
/// An object is reused while it is newer than its source and every header its depfile names; every object is rebuilt
/// when any command line changes (a hash of them in ObjectDir/.flags). The archive holds exactly the current sources'
/// objects, so a removed source does not linger. Compiled by RoslynCodeTaskFactory against .NET Standard 2.0.
/// </remarks>
public class OsNetNativeLibrary : Microsoft.Build.Utilities.Task
{
    /// <summary>The sources; metadata Compiler names one of <see cref="Compilers"/>.</summary>
    [Required] public ITaskItem[] Sources { get; set; }

    /// <summary>Compiler command lines: the item is its name, metadata Command its arguments, whitespace-separated.</summary>
    [Required] public ITaskItem[] Compilers { get; set; }

    /// <summary>Prefixes cut from a source's path to name its object (/ becomes _).</summary>
    [Required] public string[] SourceRoots { get; set; }

    [Required] public string ObjectDir { get; set; }

    [Required] public string Archive { get; set; }

    public override bool Execute()
    {
        var commands = Compilers.ToDictionary(c => c.ItemSpec, c => c.GetMetadata("Command").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        string flagsFile = Path.Combine(ObjectDir, ".flags");
        string signature = Hash(string.Join("\n", Compilers.Select(c => c.ItemSpec + "\n" + string.Join("\n", commands[c.ItemSpec]))));
        if (!File.Exists(flagsFile) || File.ReadAllText(flagsFile).Trim() != signature)
        {
            if (Directory.Exists(ObjectDir))
                Directory.Delete(ObjectDir, true);
            Directory.CreateDirectory(ObjectDir);
            File.WriteAllText(flagsFile, signature + "\n");
        }

        var jobs = Sources.Select(s => (Source: s.GetMetadata("FullPath"), Compiler: s.GetMetadata("Compiler"))).ToList();
        foreach (var job in jobs.Where(j => !commands.ContainsKey(j.Compiler)))
            Log.LogError($"{job.Source}: no compiler '{job.Compiler}'");
        if (Log.HasLoggedErrors)
            return false;

        var failures = new ConcurrentQueue<string>();
        int compiled = 0;
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, job =>
        {
            string obj = ObjectOf(job.Source);
            if (UpToDate(obj, job.Source))
                return;
            var arguments = commands[job.Compiler].Skip(1).Concat(new[] { "-MMD", "-MF", obj + ".d", "-c", job.Source, "-o", obj });
            (int status, string output) = Run(commands[job.Compiler][0], arguments);
            if (status != 0)
                failures.Enqueue($"{job.Source}:\n{output}");
            else
                System.Threading.Interlocked.Increment(ref compiled);
        });
        foreach (string failure in failures)
            Log.LogError(failure);
        if (!failures.IsEmpty)
            return false;

        if (File.Exists(Archive))
            File.Delete(Archive);
        (int arStatus, string arOutput) = Run("llvm-ar", new[] { "rcs", Archive }.Concat(jobs.Select(j => ObjectOf(j.Source))));
        if (arStatus != 0)
        {
            Log.LogError($"llvm-ar {Archive}:\n{arOutput}");
            return false;
        }
        Log.LogMessage(MessageImportance.Normal, $"{Path.GetFileName(Archive)}: {compiled} of {jobs.Count} objects compiled");
        return true;
    }

    private string ObjectOf(string source)
    {
        string name = source;
        foreach (string root in SourceRoots)
        {
            string full = Path.GetFullPath(root);
            if (!full.EndsWith("/", StringComparison.Ordinal))
                full += "/";
            if (name.StartsWith(full, StringComparison.Ordinal))
            {
                name = name.Substring(full.Length);
                break;
            }
        }
        return Path.Combine(ObjectDir, name.Replace('/', '_') + ".o");
    }

    /// <summary>Newer than the source and every dependency its depfile lists (make syntax: "obj: dep dep \").</summary>
    private static bool UpToDate(string obj, string source)
    {
        if (!File.Exists(obj))
            return false;
        DateTime built = File.GetLastWriteTimeUtc(obj);
        IEnumerable<string> dependencies = new[] { source };
        string depfile = obj + ".d";
        if (File.Exists(depfile))
        {
            string text = File.ReadAllText(depfile);
            int colon = text.IndexOf(": ", StringComparison.Ordinal);
            dependencies = dependencies.Concat(text.Substring(colon + 1).Split(new[] { ' ', '\t', '\r', '\n', '\\' }, StringSplitOptions.RemoveEmptyEntries));
        }
        return dependencies.All(d => File.Exists(d) && File.GetLastWriteTimeUtc(d) < built);
    }

    private static (int Status, string Output) Run(string program, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(program, string.Join(" ", arguments.Select(Quote)))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using (Process process = Process.Start(start))
        {
            System.Threading.Tasks.Task<string> stderr = process.StandardError.ReadToEndAsync();
            string stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, stdout + stderr.Result);
        }
    }

    /// <summary>For ProcessStartInfo.Arguments, which .NET splits by the Windows command-line rules on every OS.</summary>
    private static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"', '\\' }) < 0)
            return argument;
        var quoted = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private static string Hash(string text)
    {
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
    }
}

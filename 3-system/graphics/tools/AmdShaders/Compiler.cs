using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// <c>compile</c>: learns RADV's binary layout from the pinned Mesa build (radv-layout.c), runs the <see cref="Capture"/>
/// worker under the drm-shim, and converts what it left (binaries, statistics, set layouts, the dumped command streams)
/// into a <see cref="PipelineBundle"/>.
/// </summary>
internal static class Compiler
{
    /// <summary>The GPU: the drm-shim's name for it, RADV's, and LLVM's.</summary>
    public const string ShimGpu = "phoenix", RadvGpu = "PHOENIX", Target = "gfx1103";

    public static int Run(string mesaBuild, string manifest, string output, string work, string listing, IReadOnlyList<string> assemblies)
    {
        mesaBuild = Path.GetFullPath(mesaBuild);
        work = Path.GetFullPath(work ?? Path.Combine(Path.GetTempPath(), "amd-shaders"));
        if (Directory.Exists(work))
            Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);

        RadvLayout layout = ProbeLayout(mesaBuild, work);
        string mesa = "Mesa " + layout.MesaVersion;
        string dump = Path.Combine(work, "ibs.txt");
        RunWorker(mesaBuild, "capture", ["--manifest=" + Path.GetFullPath(manifest), "--out=" + Path.Combine(work, "capture"), "--driver=" + mesa, "--device=" + RadvGpu],
            assemblies, dump);

        List<ManifestPipeline> pipelines = Manifest.Read(manifest, new SpirvSource(assemblies));
        var submissions = IbDump.Read(dump).GroupBy(s => s.Index).ToDictionary(g => g.Key, g => g.OrderBy(s => s.Variant).ToArray());
        var converter = new Converter(layout);
        for (int i = 0; i < pipelines.Count; i++)
        {
            CaptureRecord record = JsonSerializer.Deserialize<CaptureRecord>(File.ReadAllText(Capture.RecordPath(Path.Combine(work, "capture"), i)), Capture.Json);
            byte[][] blobs = Enumerable.Range(0, record.Blobs).Select(b => File.ReadAllBytes(Capture.BlobPath(Path.Combine(work, "capture"), i, b))).ToArray();
            if (!submissions.TryGetValue(i, out Submission[] captures) || captures.Length != 2)
                throw new FormatException($"{pipelines[i].Name}: the dump has not its two captures");
            converter.Add(pipelines[i], record, blobs, captures);
        }
        PipelineBundle bundle = converter.Bundle(Target, $"RADV ({mesa}) on the amdgpu drm-shim's {ShimGpu}, by amd-shaders");
        byte[] bytes = bundle.Write();
        PipelineBundle.Read(bytes);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
        File.WriteAllBytes(output, bytes);
        foreach (string note in converter.Notes)
            Console.WriteLine("amd-shaders: " + note);
        if (listing != null)
            File.WriteAllText(listing, Listing.Of(bundle) + string.Concat(converter.Notes.Select(n => "\nnote: " + n)) + "\n");
        Console.WriteLine($"amd-shaders: {bundle.Pipelines.Count} pipelines, {bundle.Pipelines.Sum(p => p.Shaders.Count)} shaders, " +
            $"{bundle.Pipelines.Sum(p => p.Shaders.Sum(s => s.Code.Length))} bytes of code; {bytes.Length} bytes in {output}");
        return 0;
    }

    /// <summary>radv-layout.c compiled as Mesa's build compiled radv_pipeline_cache.c (the same headers and flags), and run.</summary>
    /// <summary>The Mesa version a RADV build is (its <c>radv-layout.c</c> probe's), compiled in a scratch folder of <paramref name="work"/>.</summary>
    internal static string MesaVersionOf(string mesaBuild, string work)
    {
        string probe = Path.Combine(work, "layout");
        Directory.CreateDirectory(probe);
        return ProbeLayout(mesaBuild, probe).MesaVersion;
    }

    private static RadvLayout ProbeLayout(string mesaBuild, string work)
    {
        using JsonDocument commands = JsonDocument.Parse(File.ReadAllText(Path.Combine(mesaBuild, "compile_commands.json")));
        JsonElement entry = commands.RootElement.EnumerateArray().SingleOrDefault(e => e.GetProperty("file").GetString().EndsWith("/radv_pipeline_cache.c", StringComparison.Ordinal));
        if (entry.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{mesaBuild}/compile_commands.json has no radv_pipeline_cache.c: is it a RADV build?");
        List<string> words = ShellWords(entry.GetProperty("command").GetString());
        var arguments = new List<string>();
        for (int i = 1; i < words.Count; i++)
        {
            string word = words[i];
            if (word is "-o" or "-MF" or "-MQ")
                i++;
            else if (word is not ("-c" or "-MD") && !word.EndsWith("radv_pipeline_cache.c", StringComparison.Ordinal))
                arguments.Add(word);
        }
        string probe = Path.Combine(work, "radv-layout");
        arguments.Add(Path.Combine(AppContext.BaseDirectory, "radv-layout.c"));
        arguments.Add("-o");
        arguments.Add(probe);
        Run(words[0], arguments, entry.GetProperty("directory").GetString(), null, null);
        var lines = new List<string>();
        Run(probe, [], work, null, lines);
        File.WriteAllLines(Path.Combine(work, "radv-layout.txt"), lines);
        return new RadvLayout(lines);
    }

    /// <summary>The worker (this tool's <c>capture</c>) with the drm-shim preloaded, its standard error, RADV's dump, into <paramref name="dump"/>.</summary>
    /// <summary>
    /// This program again as a worker running <paramref name="command"/> with RADV on the drm-shim preloaded and
    /// <c>RADV_DEBUG</c> set to <paramref name="radvDebug"/>; its standard error (RADV's IB dumps) goes to <paramref name="dump"/>.
    /// </summary>
    internal static void RunWorker(string mesaBuild, string command, IEnumerable<string> options, IReadOnlyList<string> assemblies, string dump,
        string radvDebug = "dumpibs,allbos,nocache")
    {
        string shim = Path.Combine(mesaBuild, "src/amd/drm-shim/libamdgpu_noop_drm_shim.so");
        string icd = Environment.GetEnvironmentVariable("AMD_SHADERS_ICD") ?? Path.Combine(mesaBuild, "src/amd/vulkan/radeon_devenv_icd.x86_64.json");
        foreach (string file in new[] { shim, icd })
        {
            if (!File.Exists(file))
                throw new InvalidOperationException($"{file} is missing: build Mesa with the drm-shim tool (dotnet build -t:AmdPipelines does)");
        }
        string self = Environment.ProcessPath;
        var arguments = new List<string>();
        if (Path.GetFileNameWithoutExtension(self) == "dotnet")
            arguments.Add(typeof(Compiler).Assembly.Location);
        arguments.Add(command);
        arguments.AddRange(options);
        arguments.AddRange(assemblies.Select(Path.GetFullPath));
        var environment = new Dictionary<string, string>
        {
            ["LD_PRELOAD"] = shim,
            ["AMDGPU_GPU_ID"] = ShimGpu,
            ["VK_DRIVER_FILES"] = icd,
            // The host's own layers (validation, device select) stay out of the capture.
            ["VK_LOADER_LAYERS_DISABLE"] = "~all~",
            // dumpibs prints each submission; allbos lets it follow the preamble's IB into RADV's own buffer.
            ["RADV_DEBUG"] = radvDebug,
            ["MESA_SHADER_CACHE_DISABLE"] = "true",
            ["VK_ICD_FILENAMES"] = null,
            ["VK_ADD_DRIVER_FILES"] = null,
            ["VK_INSTANCE_LAYERS"] = null,
            ["RADV_PERFTEST"] = null,
            ["AMD_DEBUG"] = null,
        };
        Run(self, arguments, Directory.GetCurrentDirectory(), environment, null, dump);
    }

    internal static void Run(string program, IReadOnlyList<string> arguments, string directory, Dictionary<string, string> environment, List<string> output,
        string errorFile = null)
    {
        var start = new ProcessStartInfo(program) { WorkingDirectory = directory, RedirectStandardOutput = output != null, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        if (environment != null)
        {
            foreach (var (name, value) in environment)
            {
                if (value == null)
                    start.Environment.Remove(name);
                else
                    start.Environment[name] = value;
            }
        }
        using Process process = Process.Start(start);
        using StreamWriter errors = errorFile != null ? new StreamWriter(errorFile, false, new UTF8Encoding(false)) : null;
        var errorText = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null)
                return;
            if (errors != null)
                errors.WriteLine(e.Data);
            else
                errorText.AppendLine(e.Data);
        };
        process.BeginErrorReadLine();
        if (output != null)
        {
            string line;
            while ((line = process.StandardOutput.ReadLine()) != null)
                output.Add(line);
        }
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            string tail = errorFile != null ? string.Join('\n', File.ReadLines(errorFile).Where(l => l.StartsWith("amd-shaders:", StringComparison.Ordinal) || l.Contains("rror", StringComparison.Ordinal)).TakeLast(5)) : errorText.ToString();
            throw new InvalidOperationException($"{Path.GetFileName(program)} exited with {process.ExitCode}: {tail.Trim()}");
        }
    }

    /// <summary>A command line split as a POSIX shell splits it (meson quotes with ' and ").</summary>
    internal static List<string> ShellWords(string command)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool inWord = false;
        char quote = '\0';
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote == '\'')
            {
                if (c == '\'')
                    quote = '\0';
                else
                    word.Append(c);
            }
            else if (quote == '"')
            {
                if (c == '"')
                    quote = '\0';
                else if (c == '\\' && i + 1 < command.Length && command[i + 1] is '"' or '\\' or '$' or '`')
                    word.Append(command[++i]);
                else
                    word.Append(c);
            }
            else if (c is '\'' or '"')
            {
                quote = c;
                inWord = true;
            }
            else if (c == '\\' && i + 1 < command.Length)
            {
                word.Append(command[++i]);
                inWord = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inWord)
                    words.Add(word.ToString());
                word.Clear();
                inWord = false;
            }
            else
            {
                word.Append(c);
                inWord = true;
            }
        }
        if (quote != '\0')
            throw new FormatException("an unclosed quote in a compile command");
        if (inWord)
            words.Add(word.ToString());
        return words;
    }
}

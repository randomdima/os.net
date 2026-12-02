using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// <c>check</c>: the bundle in the tree against pipelines.txt and the SPIR-V the image's assemblies carry now. A shader
/// edited, a pipeline added or its state changed without running <c>dotnet build -t:AmdPipelines</c> changes a key,
/// and the bundle is stale.
/// </summary>
internal static class Checker
{
    public static int Run(string manifest, string bundlePath, IReadOnlyList<string> assemblies)
    {
        List<ManifestPipeline> pipelines = Manifest.Read(manifest, new SpirvSource(assemblies));
        PipelineBundle bundle = PipelineBundle.Read(File.ReadAllBytes(bundlePath));
        var problems = new List<string>();
        foreach (ManifestPipeline pipeline in pipelines)
        {
            AmdPipeline compiled = bundle.Find(pipeline.Description.Key);
            if (compiled == null)
                problems.Add($"{pipeline.Name} is not in the bundle as it is now");
            else if (compiled.Name != pipeline.Name)
                problems.Add($"{pipeline.Name} is in the bundle as {compiled.Name}");
        }
        var keys = pipelines.Select(p => p.Description.Key).ToHashSet();
        problems.AddRange(bundle.Pipelines.Where(p => !keys.Contains(p.Key)).Select(p => $"the bundle's {p.Name} is not a pipeline of {Path.GetFileName(manifest)} as it is now"));
        if (problems.Count == 0)
        {
            Console.WriteLine($"amd-shaders: {bundlePath}: {bundle.Pipelines.Count} pipelines, current");
            return 0;
        }
        foreach (string problem in problems)
            Console.Error.WriteLine($"amd-shaders: stale: {problem}");
        Console.Error.WriteLine("amd-shaders: regenerate with dotnet build -t:AmdPipelines");
        return 1;
    }
}

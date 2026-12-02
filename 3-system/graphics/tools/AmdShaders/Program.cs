using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OsNet.Tools.AmdShaders;

internal static class Program
{
    private const string Usage = """
        usage:
          amd-shaders compile --mesa=BUILD --manifest=FILE --out=BUNDLE [--work=DIR] [--listing=FILE] ASSEMBLY...
              compile every pipeline of FILE with the pinned Mesa's RADV on its drm-shim (BUILD is Mesa's meson build
              directory) and write os.net's pipeline bundle
          amd-shaders check --manifest=FILE --bundle=BUNDLE ASSEMBLY...
              fail unless BUNDLE holds exactly FILE's pipelines, compiled from the SPIR-V the assemblies carry now
          amd-shaders dump BUNDLE
              list a bundle
          amd-shaders capture --manifest=FILE --out=DIR --driver=INFO --device=NAME ASSEMBLY...
              (the worker compile starts under the drm-shim)
          amd-shaders draws --mesa=BUILD --manifest=FILE --out=FILE [--work=DIR] ASSEMBLY...
              record the samples' frames with RADV on the drm-shim and write each draw's register state (the reference
              table 3-system/graphics/tests/unit/AmdDraws.txt; its header has the recipe)
          amd-shaders frames --manifest=FILE --driver=INFO --device=NAME ASSEMBLY...
              (the worker draws starts under the drm-shim)
          amd-shaders descriptors --driver=INFO --device=NAME
              print RADV's descriptors of storage buffers, images, samplers and combined image samplers, under the
              drm-shim (the reference table 3-system/graphics/tests/unit/AmdDescriptors.txt; its header has the recipe)
          amd-shaders addrlib --mesa=BUILD [--out=FILE] [--work=DIR]
              print the pinned Mesa's addrlib's GFX11 surface layouts and addresses (the reference table
              3-system/graphics/tests/unit/AmdAddrlib.txt; its header has the recipe)
        """;

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.Write(Usage);
            return 2;
        }
        var options = new Dictionary<string, string>();
        var assemblies = new List<string>();
        foreach (string arg in args.Skip(1))
        {
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                string[] pair = arg[2..].Split('=', 2);
                options[pair[0]] = pair.Length == 2 ? pair[1] : "";
            }
            else
            {
                assemblies.Add(arg);
            }
        }
        string Option(string name) => options.TryGetValue(name, out string value) ? value : throw new UsageException($"--{name}= is missing");
        try
        {
            switch (args[0])
            {
                case "compile":
                    return Compiler.Run(Option("mesa"), Option("manifest"), Option("out"), options.GetValueOrDefault("work"),
                        options.GetValueOrDefault("listing"), assemblies);
                case "check":
                    return Checker.Run(Option("manifest"), Option("bundle"), assemblies);
                case "dump":
                    Console.Write(Listing.Of(OsNet.Drivers.Amd.Shaders.PipelineBundle.Read(File.ReadAllBytes(assemblies.Single()))));
                    return 0;
                case "capture":
                    return Capture.Run(Option("manifest"), Option("out"), Option("driver"), Option("device"), assemblies);
                case "draws":
                    return DrawOracle.Run(Option("mesa"), Option("manifest"), Option("out"), options.GetValueOrDefault("work"), assemblies);
                case "frames":
                    return DrawOracle.Frames(Option("manifest"), Option("driver"), Option("device"), assemblies);
                case "descriptors":
                    return Capture.Descriptors(Option("driver"), Option("device"));
                case "addrlib":
                    return AddrlibOracle.Run(Option("mesa"), options.GetValueOrDefault("out"), options.GetValueOrDefault("work"));
                default:
                    throw new UsageException($"no command {args[0]}");
            }
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine("amd-shaders: " + e.Message);
            Console.Error.Write(Usage);
            return 2;
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine("amd-shaders: " + e.Message);
            return 1;
        }
    }
}

internal sealed class UsageException(string message) : Exception(message);

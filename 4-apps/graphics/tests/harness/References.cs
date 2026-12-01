using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace OsNet.GpuHarness
{
    /// <summary>Reference rendering on the host.</summary>
    public static class References
    {
        /// <summary>Renders each scene with its app on stock .NET and the host's Vulkan driver, and writes the PNGs and their manifest.</summary>
        public static int Render(IReadOnlyList<string> names)
        {
            JsonObject device = Host.VulkanDevice();
            if (device == null)
            {
                Console.WriteLine("gpu-harness: no discrete Vulkan GPU on the host (vulkaninfo): references are rendered by the host's own driver");
                return 1;
            }
            string manifestPath = Path.Combine(Paths.ReferenceDir, "references.json");
            JsonObject manifest = File.Exists(manifestPath)
                ? JsonFiles.Read(manifestPath).AsObject()
                : new JsonObject { ["scenes"] = new JsonObject() };
            string work = Path.Combine(Paths.Root, "build/gpu-reference");
            Directory.CreateDirectory(Paths.ReferenceDir);
            int failures = 0;
            foreach (string name in names)
            {
                Scene scene = Scenes.All[name];
                string build = scene.Page != null
                    ? Path.Combine(Scenes.BlazorNativeSamples, "apps", Scenes.AppDirs[scene.App])
                    : Path.Combine(Paths.Root, "build/bin", Scenes.AppDirs[scene.App], "Release", "net11.0");
                if (!File.Exists(Path.Combine(build, scene.App + ".dll")))
                {
                    Console.WriteLine($"gpu-harness: {name}: {scene.App}.dll is not built; run `dotnet build` first");
                    return 1;
                }
                // The app's own build, run on stock .NET: its framework references (not copied, the guest has them) beside it,
                // and no deps.json, so the host loads whatever is in the directory.
                string appDir = Path.Combine(work, name);
                if (Directory.Exists(appDir))
                {
                    try
                    {
                        Directory.Delete(appDir, recursive: true);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                    }
                }
                CopyTree(build, appDir);
                foreach (string framework in new[] { "OsNet.Runtime", "OsNet.Abstractions" })
                {
                    File.Copy(Path.Combine(Paths.Root, "build/bin", framework, "Release", "net11.0", framework + ".dll"),
                              Path.Combine(appDir, framework + ".dll"), overwrite: true);
                }
                File.Delete(EnsureExists(Path.Combine(appDir, scene.App + ".deps.json")));
                string dump = Path.Combine(work, name + ".ppm");
                string arguments = $"1 --offscreen {Scenes.Arguments(name)} --size {Scenes.Width}x{Scenes.Height} --dump {dump}";
                var command = new List<string> { "dotnet", scene.App + ".dll" };
                command.AddRange(arguments.Replace(Scenes.GuestPages, Scenes.HostPages, StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries));
                ProcessResult run = Subprocess.Run(command, 300, appDir);
                string output = run.Stdout + run.Stderr;
                if (run.ExitCode != 0 || !File.Exists(dump))
                {
                    Console.WriteLine($"gpu-harness: {name}: {scene.App} exited with {run.ExitCode}:\n{output}");
                    failures++;
                    continue;
                }
                Image image = Images.ReadPpm(dump);
                Images.WritePng(Scenes.ReferencePath(name), image);
                manifest["scenes"][name] = new JsonObject
                {
                    ["command"] = $"{scene.App} {arguments.Replace(dump, "FILE", StringComparison.Ordinal)}",
                    ["size"] = new JsonArray(image.Width, image.Height),
                    ["sha256"] = Images.PixelsDigest(image.Pixels),
                    ["renderer"] = device.DeepClone(),
                };
                Console.WriteLine($"gpu-harness: {name}: {Paths.Relative(Scenes.ReferencePath(name))} ({new FileInfo(Scenes.ReferencePath(name)).Length / 1024} KiB) "
                                  + $"by {device["device"]}, {device["driver"]}");
            }
            manifest["size"] = new JsonArray(Scenes.Width, Scenes.Height);
            JsonFiles.Write(manifestPath, manifest);
            return failures > 0 ? 1 : 0;
        }

        /// <summary>A missing deps.json means the app's build is not what the harness expects: an error, not a no-op.</summary>
        private static string EnsureExists(string path) =>
            File.Exists(path) ? path : throw new FileNotFoundException($"Could not find file '{path}'.", path);

        /// <summary>Copies a folder tree to <paramref name="target"/>, which must not exist.</summary>
        private static void CopyTree(string source, string target)
        {
            if (Directory.Exists(target))
                throw new IOException($"{target} exists");
            Directory.CreateDirectory(target);
            foreach (string file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            foreach (string folder in Directory.EnumerateDirectories(source))
                CopyTree(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Tools.AmdShaders;

/// <summary>What the worker found out about one pipeline, beside its blobs (<see cref="Capture.BlobPath"/>).</summary>
internal sealed record CaptureRecord(string Name, int Blobs, IReadOnlyList<RadvExecutable> Executables, IReadOnlyList<DescriptorSetLayout> SetLayouts);

/// <summary>
/// The worker: runs with the drm-shim preloaded and RADV_DEBUG=dumpibs (Compiler starts it), compiles each pipeline and
/// writes its binaries, statistics and set layouts to the work folder, while RADV prints each submission's command
/// stream to standard error after a <see cref="Marker"/> line naming the pipeline and the capture.
/// </summary>
internal static class Capture
{
    public const string Marker = "amd-shaders: capture ";
    public static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

    public static string BlobPath(string dir, int pipeline, int blob) => Path.Combine(dir, $"{pipeline:D3}.{blob}.radv");
    public static string RecordPath(string dir, int pipeline) => Path.Combine(dir, $"{pipeline:D3}.json");

    public static int Run(string manifest, string dir, string driver, string device, IReadOnlyList<string> assemblies)
    {
        List<ManifestPipeline> pipelines = Manifest.Read(manifest, new SpirvSource(assemblies));
        Directory.CreateDirectory(dir);
        using var session = new RadvSession(driver, device);
        using RadvLayouts layouts = session.Layouts();
        for (int i = 0; i < pipelines.Count; i++)
        {
            int index = i;
            RadvPipeline compiled = session.Compile(pipelines[i], variant =>
            {
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Marker}{index} {variant} {pipelines[index].Name}"));
                Console.Error.Flush();
            });
            for (int b = 0; b < compiled.Blobs.Count; b++)
                File.WriteAllBytes(BlobPath(dir, i, b), compiled.Blobs[b].Data);
            var record = new CaptureRecord(pipelines[i].Name, compiled.Blobs.Count, compiled.Executables,
                pipelines[i].Description.SetLayouts.Select(layouts.Layout).ToArray());
            File.WriteAllText(RecordPath(dir, i), JsonSerializer.Serialize(record, Json));
        }
        Console.Error.WriteLine(Marker + "end");
        return 0;
    }

    /// <summary>
    /// RADV's storage-buffer descriptors (GPU-Device-Plan.md R9's oracle for the backend's V#): addresses in the engines'
    /// range, the 32-bit window and the carve-out, ranges that are and are not multiples of 4, one line each; then its
    /// image and sampler descriptors (R10's, <see cref="DescriptorOracle"/>).
    /// </summary>
    public static int Descriptors(string driver, string device)
    {
        using var session = new RadvSession(driver, device);
        using RadvLayouts layouts = session.Layouts();
        foreach ((ulong address, ulong range) in ((ulong, ulong)[])[
                     (0x7FFF_E000_1000, 4), (0x7FFF_E010_0040, 4096), (0xFFFF_8000_0000_0100, 48), (0x80_0000_0000, 1UL << 20),
                     (0x80_1234_5678, 6), (0x7FFF_FFFF_F000, 0x1001), (0x0000_0001_0000_0000, 0xFFFF_FFF0)])
        {
            uint[] words = layouts.StorageBuffer(address, range);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"storage 0x{address:x16} {range}: {string.Join(' ', words.Select(w => w.ToString("x8", CultureInfo.InvariantCulture)))}"));
        }
        DescriptorOracle.Print(layouts);
        return 0;
    }
}

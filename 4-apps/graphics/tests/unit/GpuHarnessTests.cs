using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace OsNet.GpuHarness
{
    /// <summary>The comparison, the PNG codec and the baseline rules on synthetic images and numbers (part of `dotnet build -t:Unit`).</summary>
    public static class SelfTest
    {
        private const int Width = 64, Height = 40;

        private static Image MakeImage(int edge, bool line = true, int noise = 0)
        {
            var pixels = new List<byte>();
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    (int, int, int) colour = x < edge ? (200, 40, 40) : (16, 18, 28);
                    if (line && x == 50)
                        colour = (250, 250, 250);                    // a 1-pixel feature
                    pixels.Add((byte)Math.Min(255, colour.Item1 + noise));
                    pixels.Add((byte)Math.Min(255, colour.Item2 + noise));
                    pixels.Add((byte)Math.Min(255, colour.Item3 + noise));
                }
            }
            return new Image(Width, Height, pixels.ToArray());
        }

        private static bool Passes(Image actual, Image reference, Tolerance tolerance) =>
            ImageComparison.Compare(actual, reference, tolerance, out _).Passed;

        public static int Run()
        {
            Image reference = MakeImage(20);
            var checks = new List<(string Name, bool Ok)>
            {
                ("identical images match exactly", Passes(reference, reference, Scenes.Exact)),
                ("a rounding difference passes RASTER, not EXACT", Passes(MakeImage(20, noise: 1), reference, Scenes.Raster)
                                                                    && !Passes(MakeImage(20, noise: 1), reference, Scenes.Exact)),
                ("an edge moved by a pixel is excused", Passes(MakeImage(21), reference, Scenes.Raster)),
                ("an edge moved by three pixels is not", !Passes(MakeImage(23), reference, Scenes.Raster)),
                ("a missing 1-pixel line is not excused", !Passes(MakeImage(20, line: false), reference, Scenes.Raster)),
                ("a size mismatch fails", !Passes(new Image(Width - 1, Height, reference.Pixels[..((Width - 1) * Height * 3)]), reference, Scenes.Raster)),
            };
            DirectoryInfo work = Directory.CreateTempSubdirectory();
            try
            {
                string path = Path.Combine(work.FullName, "round-trip.png");
                Images.WritePng(path, MakeImage(20, noise: 7));
                checks.Add(("PNG round trip", Images.ReadPng(path).SameAs(MakeImage(20, noise: 7))));
            }
            finally
            {
                work.Delete(recursive: true);
            }

            var metric = new Metric("m", "s", @"m ([\d.]+)", "ms", "lower", 1.5, 0.03, "gpu");
            var rate = new Metric("r", "s", @"r ([\d.]+)", "GiB/s", "higher", 1.5, 0, "cpu");
            Metric[] metrics = [metric, rate];
            JsonObject Environment() => new(Host.MatchingEnvironment.Select(k => KeyValuePair.Create(k, (JsonNode)"x")));
            var baseline = new JsonObject
            {
                ["environment"] = Environment(),
                ["metrics"] = new JsonObject { ["m"] = new JsonObject { ["value"] = 0.1 }, ["r"] = new JsonObject { ["value"] = 30.0 } },
            };

            JsonObject RunOf(double m, double r, double gpuBusy, JsonObject environment = null)
            {
                JsonObject Load() => new() { ["gpu_busy_percent"] = gpuBusy, ["cpu_percent"] = 5.0 };
                return new JsonObject
                {
                    ["environment"] = environment ?? Environment(),
                    ["metrics"] = new JsonObject
                    {
                        ["m"] = new JsonObject { ["value"] = m, ["host_load"] = Load() },
                        ["r"] = new JsonObject { ["value"] = r, ["host_load"] = Load() },
                    },
                };
            }

            int Failures(JsonObject run) => Baselines.JudgeRun(run, baseline, metrics).Failures.Count;
            JsonObject otherDriver = Environment();
            otherDriver["driver"] = "y";
            checks.Add(("measure reads the last match", Baselines.Measure(metric, "m 0.2\nm 0.12\n") == 0.12));
            checks.Add(("a quiet run within bounds passes", Failures(RunOf(0.17, 21.0, 3)) == 0));
            checks.Add(("a quiet regression fails", Failures(RunOf(0.2, 19.0, 3)) == 2));
            checks.Add(("a busy GPU excuses only what depends on it", Failures(RunOf(5.0, 1.0, 90)) == 1));
            checks.Add(("another driver is not judged", Failures(RunOf(5.0, 1.0, 3, otherDriver)) == 0));

            List<string> failed = checks.Where(c => !c.Ok).Select(c => c.Name).ToList();
            Console.WriteLine($"gpu-harness: self-test: {checks.Count - failed.Count} of {checks.Count} checks pass"
                              + (failed.Count > 0 ? $"; FAILED: {string.Join("; ", failed)}" : ""));
            return failed.Count > 0 ? 1 : 0;
        }
    }
}

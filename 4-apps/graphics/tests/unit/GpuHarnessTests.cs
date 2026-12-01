using System.Text.Json.Nodes;
using OsNet.GpuHarness;

namespace OsNet.Kernel.HostTests;

/// <summary>The GPU harness's comparison, PNG codec and baseline rules on synthetic images and numbers (GPU-Plan.md V5).</summary>
public sealed class GpuHarnessTests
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

    private static readonly Image Reference = MakeImage(20);

    private static bool Passes(Image actual, Tolerance tolerance) =>
        ImageComparison.Compare(actual, Reference, tolerance, out _).Passed;

    [Fact]
    public void IdenticalImagesMatchExactly() => Assert.True(Passes(Reference, Scenes.Exact));

    [Fact]
    public void RoundingDifferencePassesRasterNotExact()
    {
        Assert.True(Passes(MakeImage(20, noise: 1), Scenes.Raster));
        Assert.False(Passes(MakeImage(20, noise: 1), Scenes.Exact));
    }

    [Fact]
    public void EdgeMovedByAPixelIsExcused() => Assert.True(Passes(MakeImage(21), Scenes.Raster));

    [Fact]
    public void EdgeMovedByThreePixelsIsNot() => Assert.False(Passes(MakeImage(23), Scenes.Raster));

    [Fact]
    public void MissingOnePixelLineIsNotExcused() => Assert.False(Passes(MakeImage(20, line: false), Scenes.Raster));

    [Fact]
    public void SizeMismatchFails() =>
        Assert.False(Passes(new Image(Width - 1, Height, Reference.Pixels[..((Width - 1) * Height * 3)]), Scenes.Raster));

    [Fact]
    public void PngRoundTrip()
    {
        DirectoryInfo work = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(work.FullName, "round-trip.png");
            Images.WritePng(path, MakeImage(20, noise: 7));
            Assert.True(Images.ReadPng(path).SameAs(MakeImage(20, noise: 7)));
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static readonly Metric Latency = new("m", "s", @"m ([\d.]+)", "ms", "lower", 1.5, 0.03, "gpu");
    private static readonly Metric Rate = new("r", "s", @"r ([\d.]+)", "GiB/s", "higher", 1.5, 0, "cpu");

    private static JsonObject Environment() =>
        new(Host.MatchingEnvironment.Select(k => KeyValuePair.Create(k, (JsonNode)"x")));

    private static int Failures(double m, double r, double gpuBusy, JsonObject environment = null)
    {
        var baseline = new JsonObject
        {
            ["environment"] = Environment(),
            ["metrics"] = new JsonObject { ["m"] = new JsonObject { ["value"] = 0.1 }, ["r"] = new JsonObject { ["value"] = 30.0 } },
        };
        JsonObject Load() => new() { ["gpu_busy_percent"] = gpuBusy, ["cpu_percent"] = 5.0 };
        var run = new JsonObject
        {
            ["environment"] = environment ?? Environment(),
            ["metrics"] = new JsonObject
            {
                ["m"] = new JsonObject { ["value"] = m, ["host_load"] = Load() },
                ["r"] = new JsonObject { ["value"] = r, ["host_load"] = Load() },
            },
        };
        return Baselines.JudgeRun(run, baseline, [Latency, Rate]).Failures.Count;
    }

    [Fact]
    public void MeasureReadsTheLastMatch() => Assert.Equal(0.12, Baselines.Measure(Latency, "m 0.2\nm 0.12\n"));

    [Fact]
    public void QuietRunWithinBoundsPasses() => Assert.Equal(0, Failures(0.17, 21.0, 3));

    [Fact]
    public void QuietRegressionFails() => Assert.Equal(2, Failures(0.2, 19.0, 3));

    [Fact]
    public void BusyGpuExcusesOnlyWhatDependsOnIt() => Assert.Equal(1, Failures(5.0, 1.0, 90));

    [Fact]
    public void AnotherDriverIsNotJudged()
    {
        JsonObject otherDriver = Environment();
        otherDriver["driver"] = "y";
        Assert.Equal(0, Failures(5.0, 1.0, 3, otherDriver));
    }
}

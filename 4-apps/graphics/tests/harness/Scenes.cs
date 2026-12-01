using System;
using System.Collections.Generic;
using System.IO;

namespace OsNet.GpuHarness
{
    /// <summary>The repository's paths the harness reads and writes.</summary>
    public static class Paths
    {
        /// <summary>The repository: the first folder above this program's that holds global.json.</summary>
        public static readonly string Root = FindRoot();

        public static readonly string ReferenceDir = Path.Combine(Root, "4-apps/graphics/tests/reference");
        public static readonly string BaselineFile = Path.Combine(Root, "4-apps/graphics/tests/harness/gpu-baseline.json");
        public static readonly string OutputDir = Path.Combine(Root, "build/gpu-harness");

        /// <summary><paramref name="path"/> relative to the repository.</summary>
        public static string Relative(string path) => Path.GetRelativePath(Root, path);

        /// <summary>An image project's output folder (build/bin/PROJECT/CONFIGURATION/TFM), of the configuration this program was built in.</summary>
        /// <remarks>Directory.Build.props gives host and image projects the same layout under build/host and build/bin, so this
        /// program's own folder names the configuration and the framework.</remarks>
        public static string GuestOutput(string project)
        {
            var own = new DirectoryInfo(AppContext.BaseDirectory);
            return Path.Combine(Root, "build/bin", project, own.Parent.Name, own.Name);
        }

        private static string FindRoot()
        {
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            {
                if (File.Exists(Path.Combine(folder.FullName, "global.json")))
                    return folder.FullName;
            }
            throw new InvalidOperationException($"no global.json above {AppContext.BaseDirectory}");
        }
    }

    /// <summary>
    /// How far an image may be from its reference. A pixel differs when a channel is more than <paramref name="Threshold"/>
    /// away. A differing pixel is excused when, within <paramref name="Radius"/> pixels, the reference has a pixel within
    /// the threshold of it and the image has one within the threshold of the reference's: an edge moved by up to the radius,
    /// as rasterisation rules, interpolation precision or a different GPU move it, without a thin feature appearing or
    /// vanishing. At most <paramref name="Budget"/> (a fraction of all pixels) may differ unexcused.
    /// </summary>
    public sealed record Tolerance(int Threshold, int Radius, double Budget);

    /// <summary>An app's still frame (--frame), or Blazor Native's viewer (htmlview) with one of its reference pages (from its samples package).</summary>
    public sealed record Scene(string App, int? Frame, Tolerance Tolerance, string Page = null);

    public static class Scenes
    {
        public static readonly Tolerance Exact = new(0, 0, 0.0);
        public static readonly Tolerance Raster = new(2, 1, 0.0005);

        /// <summary>The screen size the harness sets before showing a scene, and the size of every reference.</summary>
        public const int Width = 640, Height = 400;

        /// <summary>Each scene's still frame (--frame) and how closely the guest must match its reference, in the order they run.</summary>
        public static readonly OrderedDictionary<string, Scene> All = new()
        {
            ["triangle"] = new("triangle", 40, Raster),
            ["cubes"] = new("cubes", 50, Raster),
            // Q4.28 fixed point with exact products: every pixel is reproducible.
            ["mandelbrot"] = new("mandelbrot", 240, Exact),
            ["text3d"] = new("text3d", 90, Raster),
            // Linear filtering of a magnified texture: a GPU's sub-texel precision moves values, not edges.
            ["textures"] = new("textures", 60, Raster),
            // The UI engine (UI-Engine-Plan.md U1.9): reference pages laid out at the harness's size, glyphs from the atlas.
            ["page-text"] = new("htmlview", null, Raster, "02-text"),
            ["page-flex"] = new("htmlview", null, Raster, "03-flex"),
            ["page-panel"] = new("htmlview", null, Raster, "04-panel"),
            // PNGs decoded through the guest's own inflate (the System.IO.Compression shim), sampled at and off their sizes.
            ["page-images"] = new("htmlview", null, Raster, "07-images"),
        };

        /// <summary>Each app's project directory under build/bin.</summary>
        public static readonly Dictionary<string, string> AppDirs = new()
        {
            ["triangle"] = "Triangle", ["cubes"] = "Cubes", ["mandelbrot"] = "Mandelbrot", ["text3d"] = "Text3D",
            ["textures"] = "Textures", ["htmlview"] = "HtmlView",
        };

        /// <summary>Where the guest's data disk keeps the reference pages (the build's disk image, common/build/image.targets; the fonts are beside the apps).</summary>
        public const string GuestPages = "/disk/pages/";

        /// <summary>Blazor Native's samples, as 4-apps/ui/samples unpacks them: htmlview with its fonts beside it, and the pages.</summary>
        public static readonly string BlazorNativeSamples = Paths.GuestOutput("Samples");

        public static readonly string HostPages = Path.Combine(BlazorNativeSamples, "pages") + Path.DirectorySeparatorChar;

        /// <summary>
        /// The arguments every rendering of a scene shares: its still frame, or its page on the guest's disk (the size is
        /// the screen's, or --size off screen).
        /// </summary>
        public static string Arguments(string name)
        {
            Scene scene = All[name];
            return scene.Page != null ? $"{GuestPages}{scene.Page}.html" : $"--frame {scene.Frame}";
        }

        public static string ReferencePath(string scene) => Path.Combine(Paths.ReferenceDir, scene + ".png");
    }
}

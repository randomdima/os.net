using System;
using System.Collections.Generic;
using System.IO;

namespace OsNet.GpuHarness
{
    public sealed record Comparison(bool Passed, string Summary, int Differing, int Unexcused, int MaxDifference, double MeanDifference);

    public static class ImageComparison
    {
        /// <summary>Compares two images within <paramref name="tolerance"/>; <paramref name="verdict"/> is per pixel 0 same, 1 differs but excused, 2 differs (null on a size mismatch).</summary>
        public static Comparison Compare(Image actual, Image reference, Tolerance tolerance, out byte[] verdict)
        {
            int width = actual.Width, height = actual.Height;
            if (width != reference.Width || height != reference.Height)
            {
                verdict = null;
                return new Comparison(false, $"size {width}x{height}, reference {reference.Width}x{reference.Height}", 0, 0, 0, 0.0);
            }
            byte[] a = actual.Pixels, r = reference.Pixels;
            int t = tolerance.Threshold, radius = tolerance.Radius;
            int stride = width * 3;
            verdict = new byte[width * height];
            int differing = 0, unexcused = 0, maxDifference = 0;
            long total = 0;

            bool Close(int x, int y, byte[] image, ReadOnlySpan<byte> pixel)
            {
                int at = (y * width + x) * 3;
                return Math.Abs(image[at] - pixel[0]) <= t && Math.Abs(image[at + 1] - pixel[1]) <= t && Math.Abs(image[at + 2] - pixel[2]) <= t;
            }

            bool Near(int x, int y, byte[] image, ReadOnlySpan<byte> pixel)
            {
                for (int ny = Math.Max(0, y - radius); ny < Math.Min(height, y + radius + 1); ny++)
                {
                    for (int nx = Math.Max(0, x - radius); nx < Math.Min(width, x + radius + 1); nx++)
                    {
                        if (Close(nx, ny, image, pixel))
                            return true;
                    }
                }
                return false;
            }

            for (int y = 0; y < height; y++)
            {
                if (a.AsSpan(y * stride, stride).SequenceEqual(r.AsSpan(y * stride, stride)))
                    continue;
                for (int x = 0; x < width; x++)
                {
                    int at = (y * width + x) * 3;
                    ReadOnlySpan<byte> pa = a.AsSpan(at, 3), pr = r.AsSpan(at, 3);
                    if (pa.SequenceEqual(pr))
                        continue;
                    int difference = 0;
                    for (int c = 0; c < 3; c++)
                    {
                        difference = Math.Max(difference, Math.Abs(pa[c] - pr[c]));
                        total += Math.Abs(pa[c] - pr[c]);
                    }
                    maxDifference = Math.Max(maxDifference, difference);
                    if (difference <= t)
                        continue;
                    differing++;
                    if (radius != 0 && Near(x, y, r, pa) && Near(x, y, a, pr))
                        verdict[y * width + x] = 1;
                    else
                    {
                        verdict[y * width + x] = 2;
                        unexcused++;
                    }
                }
            }
            int pixels = width * height;
            bool passed = unexcused <= tolerance.Budget * pixels;
            double mean = total / (double)(pixels * 3);
            string summary = $"{differing} pixels differ by more than {t} ({Py.Fixed(differing * 100 / (double)pixels, 3)}%), {unexcused} not excused by a"
                             + $" {radius}-pixel shift (budget {(int)(tolerance.Budget * pixels)}); max difference {maxDifference},"
                             + $" mean {Py.Fixed(mean, 4)}";
            return new Comparison(passed, summary, differing, unexcused, maxDifference, mean);
        }

        /// <summary>The reference at a quarter of its brightness, differing pixels yellow where excused and red where not.</summary>
        public static void WriteDifference(string path, Image reference, byte[] verdict)
        {
            byte[] r = reference.Pixels;
            var output = new byte[r.Length];
            for (int i = 0; i < reference.Width * reference.Height; i++)
            {
                int v = verdict is { Length: > 0 } ? verdict[i] : 2;
                (output[i * 3], output[i * 3 + 1], output[i * 3 + 2]) = v switch
                {
                    2 => ((byte)255, (byte)0, (byte)0),
                    1 => ((byte)255, (byte)255, (byte)0),
                    _ => ((byte)(r[i * 3] / 4), (byte)(r[i * 3 + 1] / 4), (byte)(r[i * 3 + 2] / 4)),
                };
            }
            Images.WritePng(path, reference.Width, reference.Height, output);
        }

        /// <summary>
        /// Compares a captured image with its scene's reference. Returns the failures (none when it matches); on a
        /// mismatch, the image, the reference and a difference map go to <paramref name="outputDir"/> as
        /// &lt;capture&gt;.{actual,reference,diff}.png.
        /// </summary>
        public static List<string> CheckCapture(string capture, string scene, string actualPath, string outputDir = null)
        {
            outputDir ??= Paths.OutputDir;
            Image actual, reference;
            try
            {
                actual = Images.Read(actualPath);
                reference = Images.ReadPng(Scenes.ReferencePath(scene));
            }
            catch (Exception e) when (Py.IsOSError(e) || Py.IsValueError(e))
            {
                return [$"{capture}: {Py.Describe(e)}"];
            }
            Comparison result = Compare(actual, reference, Scenes.All[scene].Tolerance, out byte[] verdict);
            Console.WriteLine($"gpu-harness: {capture} against {Paths.Relative(Scenes.ReferencePath(scene))}: {result.Summary}: "
                              + (result.Passed ? "matches" : "DIFFERS"));
            if (result.Passed)
                return [];
            Directory.CreateDirectory(outputDir);
            string stem = Path.Combine(outputDir, capture);
            Images.WritePng(stem + ".actual.png", actual);
            File.Copy(Scenes.ReferencePath(scene), stem + ".reference.png", overwrite: true);
            WriteDifference(stem + ".diff.png", reference, verdict);
            Console.WriteLine($"gpu-harness: wrote {Paths.Relative(stem)}.actual.png, .reference.png and .diff.png");
            return [$"{capture} differs from its reference: {result.Summary}"];
        }
    }
}

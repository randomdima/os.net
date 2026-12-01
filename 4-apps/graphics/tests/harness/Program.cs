using System;
using System.IO;
using System.Linq;

namespace OsNet.GpuHarness
{
    /// <summary>
    /// The GPU harness's host side (GPU-Plan.md V5): reference images, their comparison, and performance baselines.
    /// The system test (common/tests/system, --venus) uses it: it captures each scene off screen, from the swapchain and
    /// from the scanout, compares them as they arrive, and judges the run's measurements against
    /// 4-apps/graphics/tests/harness/gpu-baseline.json.
    /// </summary>
    /// <remarks>
    /// References are rendered by the same app assemblies the guest runs, on stock .NET with the host's Vulkan driver
    /// (RADV on the GPU Venus forwards to), from the same SPIR-V, off screen with --frame and --size: the guest's images
    /// must then match a renderer that shares none of the front end, the encoder or virglrenderer. They are regenerated
    /// only on purpose.
    /// </remarks>
    public static class Program
    {
        public const int Skip = 77;

        private const string Usage = """
            The GPU harness's host side (GPU-Plan.md V5): reference images, their comparison, and performance baselines.

                gpu-harness preflight                 exit 0 when Venus can run here, 77 (skip) with the reason otherwise
                gpu-harness references [SCENE...]     renders reference images on the host's own Vulkan driver (4-apps/graphics/tests/reference)
                gpu-harness compare ACTUAL SCENE      compares an image (PPM or PNG) with a scene's reference
                gpu-harness baseline record [FILE]    makes a run's measurements (build/gpu-harness/measured.json) the baseline
                gpu-harness self-test                 checks the comparison, the PNG codec and the baseline rules (dotnet build -t:Unit)

            The system test (system-test --venus) uses it: it captures each scene off screen, from the swapchain and from the scanout,
            compares them as they arrive, and judges the run's measurements against 4-apps/graphics/tests/harness/gpu-baseline.json.

            References are rendered by the same app assemblies the guest runs, on stock .NET with the host's Vulkan driver (RADV on
            the GPU Venus forwards to), from the same SPIR-V, off screen with --frame and --size: the guest's images must then match
            a renderer that shares none of the front end, the encoder or virglrenderer. They are regenerated only on purpose.

            """;

        public static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                Console.WriteLine(Usage);
                return 2;
            }
            switch (args[0])
            {
                case "preflight":
                    string reason = Host.Preflight();
                    if (reason != null)
                    {
                        Console.WriteLine($"venus-test: SKIPPED: {reason}. The Venus tests need KVM, a host GPU's render node and QEMU with Venus (GPU-Plan.md §5.1).");
                        return Skip;
                    }
                    return 0;
                case "references":
                    string[] names = args.Length > 1 ? args[1..] : Scenes.All.Keys.ToArray();
                    string[] unknown = names.Where(n => !Scenes.All.ContainsKey(n)).ToArray();
                    if (unknown.Length > 0)
                    {
                        Console.WriteLine($"gpu-harness: no scene {string.Join(", ", unknown)}; scenes: {string.Join(", ", Scenes.All.Keys)}");
                        return 2;
                    }
                    return References.Render(names);
                case "self-test":
                    return SelfTest.Run();
                case "compare" when args.Length == 3:
                    return ImageComparison.CheckCapture(Path.GetFileName(args[1]).Split('.')[0], args[2], args[1]).Count > 0 ? 1 : 0;
                case "baseline" when args.Length is 2 or 3 && args[1] == "record":
                    return Baselines.Record(args.Length == 3 ? args[2] : Path.Combine(Paths.OutputDir, "measured.json"));
                default:
                    Console.WriteLine(Usage);
                    return 2;
            }
        }
    }
}

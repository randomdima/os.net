using OsNet.Samples.Vulkan;
using Vortice.Vulkan;

// mandelbrot [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]: zooms into the Mandelbrot
// set, each frame computed by a Vulkan compute shader and presented through a VK_KHR_display swapchain on the screen the
// host lends (off screen when there is none, or with --offscreen). --check compares the first frame with the CPU's,
// pixel for pixel (SampleRun.cs has the other options).
return SampleRun.Run("mandelbrot", args, (gpu, format) => new Zoom(gpu));

/// <summary>The zoom into the seahorse valley: frame n is 0.985ⁿ of the first frame's span, with more iterations as it narrows.</summary>
internal sealed class Zoom(Gpu gpu) : ComputeScene<MandelbrotView>(gpu, Shaders.Mandelbrot)
{
    /// <summary>The seahorse valley: detail at every scale down to Q4.28's resolution.</summary>
    private const double TargetX = -0.743643887037151, TargetY = 0.131825904205330;
    private const double StartSpan = 3.2, ZoomPerFrame = 0.985;

    /// <summary>The smallest step between pixels the zoom goes down to before it starts over, in Q4.28 units.</summary>
    private const double MinimumStep = 8.5;

    private long _frame;
    private MandelbrotView _view, _checked;

    public override string Checked => $"the first frame matches the CPU ({_checked.Width}x{_checked.Height}, {_checked.MaxIterations} iterations)";

    public override void Advance(long frame, double seconds) => _frame = frame;

    protected override MandelbrotView Constants(VkExtent2D extent)
    {
        double minimumSpan = MinimumStep * extent.width / (1 << MandelbrotView.FractionBits);
        long cycle = Math.Max(1, (long)(Math.Log(minimumSpan / StartSpan) / Math.Log(ZoomPerFrame)));
        long n = _frame % cycle;
        _view = MandelbrotView.Of(TargetX, TargetY, StartSpan * Math.Pow(ZoomPerFrame, n), extent.width, extent.height, (uint)Math.Min(96 + n / 2, 1500));
        return _view;
    }

    public override int Check(ReadOnlySpan<uint> pixels, int width, int height)
    {
        _checked = _view;
        var reference = new uint[width * height];
        MandelbrotMath.Render(_view, reference);
        int wrong = 0;
        for (int i = 0; i < reference.Length; i++)
            wrong += pixels[i] != reference[i] ? 1 : 0;
        if (wrong != 0)
            Console.WriteLine($"mandelbrot: {wrong} pixels differ from the CPU");
        return wrong == 0 ? 0 : 1;
    }
}

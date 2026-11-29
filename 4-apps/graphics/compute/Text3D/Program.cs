using OsNet.Samples.Vulkan;
using Vortice.Vulkan;

// text3d [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]: the word "OS.Net" in 3D,
// swaying over a reflective floor, each frame ray marched by a Vulkan compute shader and presented through a
// VK_KHR_display swapchain on the screen the host lends (off screen when there is none, or with --offscreen). --check
// looks at the first frame: the "O"'s ring is text, its hole and the sky are not (SampleRun.cs has the other options).
return SampleRun.Run("text3d", args, (gpu, format) => new Scene(gpu));

internal sealed class Scene(Gpu gpu) : ComputeScene<TextFrame>(gpu, Shaders.Text3d)
{
    private const float SwayRadians = 0.55f, SwayPerSecond = 0.5f, BobUnits = 0.04f, BobPerSecond = 1.3f;

    private TextFrame _frame = new TextFrame { Camera = new(0, 1.25f, 5.6f), Target = new(0, 0.42f, 0), Focal = 2.4f };

    public override string Checked => "the first frame shows the word where it belongs";

    public override void Advance(long frame, double seconds)
    {
        float time = (float)seconds;
        _frame.YawRadians = SwayRadians * MathF.Sin(SwayPerSecond * time);
        _frame.BobUnits = BobUnits * MathF.Sin(BobPerSecond * time);
    }

    protected override TextFrame Constants(VkExtent2D extent)
    {
        _frame.Width = extent.width;
        _frame.Height = extent.height;
        return _frame;
    }

    /// <summary>The unturned word's "O": its ring's left stroke is text, its hole and the top-left corner (sky) are not.</summary>
    public override int Check(ReadOnlySpan<uint> pixels, int width, int height)
    {
        int failures = 0;
        failures += Expect("the O's ring", pixels, _frame.Project(TextLayout.Front(TextLayout.RingCentreX - TextLayout.RingRadius, TextLayout.RingCentreY)), text: true);
        failures += Expect("the O's hole", pixels, _frame.Project(TextLayout.Front(TextLayout.RingCentreX, TextLayout.RingCentreY)), text: false);
        failures += Expect("the sky", pixels, (0, 0), text: false);
        int shown = 0;
        foreach (uint pixel in pixels)
            shown += pixel >> 24 == TextLayout.TextMask ? 1 : 0;
        Console.WriteLine($"text3d: the word covers {shown * 100.0 / pixels.Length:F1}% of the first frame");
        return failures + (shown * 100 >= pixels.Length ? 0 : 1);
    }

    private int Expect(string what, ReadOnlySpan<uint> pixels, (int X, int Y) at, bool text)
    {
        bool inside = at.X >= 0 && at.Y >= 0 && at.X < _frame.Width && at.Y < _frame.Height;
        bool isText = inside && pixels[at.Y * (int)_frame.Width + at.X] >> 24 == TextLayout.TextMask;
        if (isText == text)
            return 0;
        Console.WriteLine($"text3d: {what} at ({at.X}, {at.Y}) is {(isText ? "text" : "not text")}");
        return 1;
    }
}

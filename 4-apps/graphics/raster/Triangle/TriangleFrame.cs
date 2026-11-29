using System.Runtime.InteropServices;

namespace OsNet.Samples.Vulkan;

/// <summary>The vertex shader's push constants (shaders/triangle.vert keeps the same layout).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct TriangleFrame
{
    public float Angle;
    public float Aspect;
    public float Scale;

    /// <summary>Where a model-space point lands on a <paramref name="width"/>×<paramref name="height"/> image, as the vertex shader puts it.</summary>
    public readonly (int X, int Y) Project(float x, float y, int width, int height)
    {
        float c = MathF.Cos(Angle), s = MathF.Sin(Angle);
        float turnedX = (c * x + s * y) * Scale / Aspect, turnedY = (-s * x + c * y) * Scale;
        return ((int)((turnedX + 1) * 0.5f * width), (int)((turnedY + 1) * 0.5f * height));
    }
}

/// <summary>The triangle: a red, a green and a blue corner, in Vulkan's clip space (y points down).</summary>
internal static class TriangleModel
{
    public const int Floats = 5;
    public const int VertexBytes = Floats * sizeof(float);

    /// <summary>x, y, then red, green, blue per vertex.</summary>
    public static readonly float[] Vertices =
    [
        0.0f, -0.8f, 1, 0, 0,
        0.7f, 0.6f, 0, 1, 0,
        -0.7f, 0.6f, 0, 0, 1,
    ];

    /// <summary>The background, as the clear colour's B8G8R8A8 pixel and as the floats the clear takes.</summary>
    public const uint Background = 0xFF0D0D1A;
    public static readonly float[] BackgroundColour = [0x0D / 255f, 0x0D / 255f, 0x1A / 255f, 1];

    public static (float X, float Y) Vertex(int i) => (Vertices[i * Floats], Vertices[i * Floats + 1]);

    /// <summary>
    /// Checks a frame drawn with <paramref name="frame"/> without comparing it exactly: the corners and a point beyond an
    /// edge are background; the centroid is the corners' mix; near each corner its own colour dominates. Returns the
    /// failures, each described on the console.
    /// </summary>
    public static int Check(in TriangleFrame frame, ReadOnlySpan<uint> pixels, int width, int height, int stride, string app)
    {
        int failures = 0;
        foreach ((int X, int Y) corner in new[] { (0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1) })
        {
            if (!Near(pixels[corner.Y * stride + corner.X], Background))
                failures += Fail(app, "a corner of the frame is not background", corner, pixels[corner.Y * stride + corner.X]);
        }
        float centreX = 0, centreY = 0;
        for (int i = 0; i < 3; i++)
        {
            centreX += Vertex(i).X / 3;
            centreY += Vertex(i).Y / 3;
        }
        (int X, int Y) centre = frame.Project(centreX, centreY, width, height);
        uint mixed = pixels[centre.Y * stride + centre.X];
        if (Red(mixed) < 50 || Green(mixed) < 50 || Blue(mixed) < 50)
            failures += Fail(app, "the centre is not the corners' mix", centre, mixed);
        (int X, int Y) outside = frame.Project(0, 0.75f, width, height);       // below the bottom edge
        if (!Near(pixels[outside.Y * stride + outside.X], Background))
            failures += Fail(app, "beyond the bottom edge is not background", outside, pixels[outside.Y * stride + outside.X]);
        for (int i = 0; i < 3; i++)
        {
            (float x, float y) = Vertex(i);
            (int X, int Y) at = frame.Project(centreX + 0.8f * (x - centreX), centreY + 0.8f * (y - centreY), width, height);
            uint pixel = pixels[at.Y * stride + at.X];
            int[] channels = [Red(pixel), Green(pixel), Blue(pixel)];
            if (channels[i] < 150 || channels[(i + 1) % 3] > 100 || channels[(i + 2) % 3] > 100)
                failures += Fail(app, $"near the {(i == 0 ? "red" : i == 1 ? "green" : "blue")} corner its colour does not dominate", at, pixel);
        }
        return failures;
    }

    private static int Red(uint pixel) => (int)(pixel >> 16) & 0xFF;
    private static int Green(uint pixel) => (int)(pixel >> 8) & 0xFF;
    private static int Blue(uint pixel) => (int)pixel & 0xFF;

    private static bool Near(uint a, uint b) => Math.Abs(Red(a) - Red(b)) <= 2 && Math.Abs(Green(a) - Green(b)) <= 2 && Math.Abs(Blue(a) - Blue(b)) <= 2;

    private static int Fail(string app, string what, (int X, int Y) at, uint pixel)
    {
        Console.WriteLine($"{app}: {what} at ({at.X}, {at.Y}): #{pixel & 0xFFFFFF:x6}");
        return 1;
    }
}

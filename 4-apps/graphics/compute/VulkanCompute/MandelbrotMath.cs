using System.Runtime.InteropServices;

namespace OsNet.Samples.Vulkan;

/// <summary>The view mandelbrot.comp renders, as its push constants (Q4.28 fixed point).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MandelbrotView
{
    public const int FractionBits = 28;

    public int CenterX;
    public int CenterY;
    public int Step;
    public uint Width;
    public uint Height;
    public uint MaxIterations;

    public static int Fixed(double value) => (int)Math.Round(value * (1 << FractionBits));

    /// <summary>The whole set, <paramref name="span"/> wide, centred on (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static MandelbrotView Of(double x, double y, double span, uint width, uint height, uint maxIterations) => new MandelbrotView
    {
        CenterX = Fixed(x),
        CenterY = Fixed(y),
        Step = Math.Max(1, Fixed(span / width)),
        Width = width,
        Height = height,
        MaxIterations = maxIterations,
    };
}

/// <summary>mandelbrot.comp on the CPU, operation for operation: the GPU's image must match it bit for bit.</summary>
internal static class MandelbrotMath
{
    private const int Two = 2 << MandelbrotView.FractionBits;
    private const uint Four = 4u << MandelbrotView.FractionBits;

    private static int Mul(int a, int b) => (int)(((long)a * b) >> MandelbrotView.FractionBits);

    private static uint Tri(uint v) => v < 128 ? v * 2 : (255 - v) * 2;

    public static uint Color(uint n, uint maxIterations)
    {
        if (n >= maxIterations)
            return 0;
        uint t = (n * 4) & 255;
        return (Tri(t) << 16) | (Tri((t + 85) & 255) << 8) | Tri((t + 170) & 255);
    }

    public static uint Pixel(in MandelbrotView view, uint px, uint py)
    {
        int cx = view.CenterX + ((int)px - (int)(view.Width / 2)) * view.Step;
        int cy = view.CenterY + ((int)py - (int)(view.Height / 2)) * view.Step;
        int x = 0, y = 0;
        uint n = 0;
        while (n < view.MaxIterations)
        {
            if (Math.Abs(x) > Two || Math.Abs(y) > Two)
                break;
            int xx = Mul(x, x);
            int yy = Mul(y, y);
            if ((uint)xx + (uint)yy > Four)
                break;
            int xy = Mul(x, y);
            y = 2 * xy + cy;
            x = xx - yy + cx;
            n++;
        }
        return Color(n, view.MaxIterations);
    }

    public static void Render(in MandelbrotView view, Span<uint> pixels)
    {
        for (uint y = 0; y < view.Height; y++)
        {
            for (uint x = 0; x < view.Width; x++)
                pixels[(int)(y * view.Width + x)] = Pixel(view, x, y);
        }
    }
}
